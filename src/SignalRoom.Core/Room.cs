using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Threading.RateLimiting;

namespace SignalRoom.Core;

public sealed record Channel(string Id, string Name, string Note);
public sealed record Member(string Id, string Name, int Tone, string Avatar = "");
public sealed record Attachment(string Id, string Name, long Size, string Mime);
public sealed record Message(long Id, string Channel, Member Sender, string Text, DateTimeOffset Time, Attachment? File = null, bool Recalled = false, long? ReplyTo = null, string? ReplyQuote = null);
public sealed record Announcement(string Text, string Author, DateTimeOffset Time);
public sealed record SharedFile(string Id, string Name, long Size, string Mime, string Channel, Member Sender, DateTimeOffset Time, long MessageId);
public sealed record Snapshot(long Revision, Member[] Members, Message[] Messages, Announcement? Notice = null, SharedFile[]? Files = null, string[]? Typing = null);
public sealed record Joined(string Token, Member Me);
public sealed record JoinRequest(string Code, string Name, string? Avatar = null, int? Tone = null);
public sealed record SendRequest(string Channel, string Text, long? ReplyTo = null);
public sealed record UploadRequest(string Channel, string Name, string Mime, string Data, string? Caption = null);
public sealed record RecallRequest(long MessageId);
public sealed record AnnouncementRequest(string? Text);
public sealed record NoticeState(Announcement? Notice, long Revision);
public sealed record ProfileRequest(string? Avatar, int Tone);
public sealed record ApiError(string Error);
public sealed record Invite(Uri Address, string Code)
{
    static readonly Regex CodePattern = new("^[A-HJ-NP-Z2-9]{6}$", RegexOptions.CultureInvariant);
    public override string ToString() => $"signal://{Address.Authority}/{Code}";

    public static Invite Parse(string value)
    {
        value = value.Trim();
        if (!value.StartsWith("signal://", StringComparison.OrdinalIgnoreCase) ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "signal" ||
            uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0 ||
            !IPAddress.TryParse(uri.Host, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
            !IsLocal(ip) || uri.Port is < 1 or > 65535 || !CodePattern.IsMatch(uri.AbsolutePath.TrimStart('/')) ||
            uri.AbsolutePath.Length != 7)
            throw new RoomException("请输入完整邀请地址，例如 signal://192.168.1.10:42816/ABC234。");
        return new(new UriBuilder("http", ip.ToString(), uri.Port).Uri, uri.AbsolutePath[1..]);
    }

    public static bool IsLocal(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        return b[0] is 10 or 127 || b[0] == 192 && b[1] == 168 || b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 169 && b[1] == 254;
    }
}

public sealed class RoomException(string message) : Exception(message);

public sealed class RoomHost : IAsyncDisposable
{
    public const int DefaultPort = 42816;
    public const int MaxFileBytes = 1_200_000;
    public const int MaxFiles = 24;
    public const long MaxFileTotal = 12_000_000;
    public static readonly TimeSpan RecallWindow = TimeSpan.FromMinutes(10);
    public static IReadOnlyList<Channel> Channels { get; } = Array.AsReadOnly(new Channel[] {
        new("general", "公共频道", "打声招呼，也欢迎分享今天正在做的事。"),
        new("project", "项目协作", "同步进度、交换想法，把事情一起向前推。"),
        new("random", "随便聊聊", "留给工作之外的小事。")
    });
    const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    readonly object _gate = new();
    readonly Dictionary<string, Participant> _people = new(StringComparer.Ordinal);
    readonly List<Message> _messages = [];
    readonly List<SharedFile> _shared = [];
    readonly Dictionary<string, byte[]> _fileData = new(StringComparer.Ordinal);
    readonly Dictionary<string, DateTimeOffset> _typing = new(StringComparer.Ordinal);
    readonly WebApplication _app;
    long _revision, _sequence, _fileSequence;
    int _nextTone;
    string _ownerId = "";
    Announcement? _notice;
    sealed class Participant(Member member)
    {
        public Member Member { get; set; } = member;
        public DateTimeOffset LastSeen { get; set; } = DateTimeOffset.UtcNow;
        public DateTimeOffset LastSent { get; set; } = DateTimeOffset.MinValue;
    }

    RoomHost(WebApplication app)
    {
        _app = app;
        Code = string.Concat(Enumerable.Range(0, 6).Select(_ => Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)]));
        app.Use(async (context, next) =>
        {
            if (context.Connection.RemoteIpAddress is not { } ip || !Invite.IsLocal(ip))
            {
                context.Response.StatusCode = 403;
                return;
            }
            context.Response.Headers.CacheControl = "no-store";
            await next();
        });
        app.UseRateLimiter();
        app.MapPost("/v1/join", (JoinRequest request) => Join(request)).RequireRateLimiting("join");
        app.MapGet("/v1/snapshot", (HttpRequest request, long? after) => Read(request.Headers.Authorization.ToString(), after));
        app.MapPost("/v1/message", (HttpRequest request, SendRequest message) => Send(request.Headers.Authorization.ToString(), message));
        app.MapPost("/v1/upload", (HttpRequest request, UploadRequest upload) => Upload(request.Headers.Authorization.ToString(), upload));
        app.MapGet("/v1/file/{id}", (HttpRequest request, string id) => Download(request.Headers.Authorization.ToString(), id));
        app.MapPost("/v1/recall", (HttpRequest request, RecallRequest recall) => Recall(request.Headers.Authorization.ToString(), recall));
        app.MapPost("/v1/announcement", (HttpRequest request, AnnouncementRequest notice) => Announce(request.Headers.Authorization.ToString(), notice));
        app.MapPost("/v1/profile", (HttpRequest request, ProfileRequest profile) => Profile(request.Headers.Authorization.ToString(), profile));
        app.MapPost("/v1/typing", (HttpRequest request) => Typing(request.Headers.Authorization.ToString()));
        app.MapPost("/v1/leave", (HttpRequest request) => Leave(request.Headers.Authorization.ToString()));
    }

    public string Code { get; }
    public int Port { get; private set; }
    public string OwnerId { get { lock (_gate) return _ownerId; } }
    public Invite LocalInvite => new(new Uri($"http://127.0.0.1:{Port}"), Code);
    public Invite[] LanInvites() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
        .Where(n => !n.Description.Contains("Virtual", StringComparison.OrdinalIgnoreCase) && !n.Description.Contains("VPN", StringComparison.OrdinalIgnoreCase))
        .OrderByDescending(n => n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)))
        .SelectMany(n => n.GetIPProperties().UnicastAddresses)
        .Select(u => u.Address).Where(ip => Invite.IsLocal(ip) && !IPAddress.IsLoopback(ip)).Distinct()
        .Select(ip => new Invite(new UriBuilder("http", ip.ToString(), Port).Uri, Code)).ToArray();

    public static async Task<RoomHost> StartAsync(int port = DefaultPort, bool loopbackOnly = false, CancellationToken cancellation = default)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ApplicationName = typeof(RoomHost).Assembly.FullName });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Listen(loopbackOnly ? IPAddress.Loopback : IPAddress.Any, port);
            options.Limits.MaxRequestBodySize = 2_400_000;
            options.Limits.MaxConcurrentConnections = 128;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(8);
        });
        builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.TypeInfoResolverChain.Insert(0, RoomJson.Default));
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = 429;
            options.AddPolicy("join", context => RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions
                { PermitLimit = 12, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
        });
        var app = builder.Build();
        var host = new RoomHost(app);
        try
        {
            await app.StartAsync(cancellation).ConfigureAwait(false);
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            host.Port = new Uri(address).Port;
            return host;
        }
        catch { await app.DisposeAsync().ConfigureAwait(false); throw; }
    }

    static string CleanAvatar(string? avatar) => (avatar ?? "").Trim();

    static bool ValidAvatar(string? avatar)
    {
        var value = (avatar ?? "").Trim();
        return value.Length <= 8 && !value.Any(char.IsControl);
    }

    IResult Join(JoinRequest request)
    {
        if (request.Code is not { Length: 6 } || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(request.Code), Encoding.UTF8.GetBytes(Code)))
            return Error("邀请码不正确，或房间已经重开。", 403);
        var name = request.Name?.Trim() ?? "";
        if (name.Length is < 1 or > 20 || name.Any(char.IsControl)) return Error("昵称需要 1–20 个字符，且不能换行。", 400);
        if (!ValidAvatar(request.Avatar)) return Error("头像需要是 1 个表情或留空。", 400);
        lock (_gate)
        {
            Prune();
            if (_people.Count >= 24) return Error("房间已满（最多 24 人）。", 409);
            if (_people.Values.Any(x => string.Equals(x.Member.Name, name, StringComparison.OrdinalIgnoreCase)))
                return Error("昵称已被使用，请换一个。", 409);
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var tone = request.Tone is >= 0 and <= 4 ? request.Tone.Value : _nextTone++ % 5;
            var member = new Member(Guid.NewGuid().ToString("N"), name, tone, CleanAvatar(request.Avatar));
            if (_people.Count == 0) _ownerId = member.Id;
            _people.Add(token, new(member));
            _revision++;
            return Results.Ok(new Joined(token, member));
        }
    }

    IResult Read(string authorization, long? after)
    {
        lock (_gate)
        {
            Prune();
            if (!TryParticipant(authorization, out var person)) return Error("会话已过期，请重新加入。", 401);
            person.LastSeen = DateTimeOffset.UtcNow;
            if (after == _revision) return Results.NoContent();
            var typing = _typing.Keys
                .Select(id => _people.Values.FirstOrDefault(p => p.Member.Id == id)?.Member.Name)
                .Where(name => name is not null && name != person.Member.Name)
                .Select(name => name!)
                .ToArray();
            return Results.Ok(new Snapshot(_revision, _people.Values.Select(p => p.Member).ToArray(), _messages.ToArray(), _notice, _shared.ToArray(), typing));
        }
    }

    static bool ValidText(string text, bool allowEmpty) =>
        (allowEmpty || text.Length > 0) && text.Length <= 1000 && !text.Any(c => char.IsControl(c) && c is not ('\n' or '\t' or '\r'));

    IResult Send(string authorization, SendRequest request)
    {
        var text = request.Text?.Trim() ?? "";
        if (!Channels.Any(c => c.Id == request.Channel)) return Error("这个频道不存在。", 400);
        if (text.Length is < 1 or > 1000 || text.Any(c => char.IsControl(c) && c is not ('\n' or '\t' or '\r')))
            return Error("消息需要 1–1000 个字符。", 400);
        lock (_gate)
        {
            Prune();
            if (!TryParticipant(authorization, out var person)) return Error("会话已过期，请重新加入。", 401);
            var now = DateTimeOffset.UtcNow;
            if (now - person.LastSent < TimeSpan.FromMilliseconds(220)) return Error("发得太快啦，稍等一下。", 429);
            person.LastSeen = person.LastSent = now;
            string? quote = null;
            if (request.ReplyTo is { } targetId)
            {
                var target = _messages.FirstOrDefault(m => m.Id == targetId && m.Channel == request.Channel && !m.Recalled);
                if (target is not null)
                {
                    var summary = (target.Text.Length > 0 ? target.Text.Replace("**", "").Replace("*", "").Replace("`", "") : target.File is { } att ? "[文件] " + att.Name : "")
                        .Replace("\n", " ").Trim();
                    if (summary.Length > 70) summary = summary[..70] + "…";
                    quote = target.Sender.Name + "：" + summary;
                }
            }
            var message = new Message(++_sequence, request.Channel, person.Member, text, now, null, false, request.ReplyTo, quote);
            _messages.Add(message);
            TrimChannel(request.Channel);
            _revision++;
            return Results.Ok(message);
        }
    }

    IResult Upload(string authorization, UploadRequest request)
    {
        if (!Channels.Any(c => c.Id == request.Channel)) return Error("这个频道不存在。", 400);
        var name = (request.Name ?? "").Trim();
        if (name.Length is < 1 or > 80 || name.Any(c => char.IsControl(c) || c is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*') || name is "." or "..")
            return Error("文件名需要 1–80 个字符，且不能包含路径符号。", 400);
        var mime = (request.Mime ?? "").Trim();
        if (mime.Length is < 1 or > 60 || mime.Any(c => char.IsControl(c) || c == ' ')) mime = "application/octet-stream";
        var caption = (request.Caption ?? "").Trim();
        if (!ValidText(caption, true)) return Error("附件说明最多 1000 个字符。", 400);
        byte[] data;
        try { data = Convert.FromBase64String(request.Data ?? ""); }
        catch (FormatException) { return Error("附件内容无法读取。", 400); }
        if (data.Length is < 1 or > MaxFileBytes) return Error("单个附件需要在 1 B–1.2 MB 之间。", 400);
        lock (_gate)
        {
            Prune();
            if (!TryParticipant(authorization, out var person)) return Error("会话已过期，请重新加入。", 401);
            if (_shared.Count >= MaxFiles || _fileData.Values.Sum(b => (long)b.Length) + data.Length > MaxFileTotal)
                return Error("文件库已满（最多 24 个文件、总计约 12 MB），请先撤回部分附件。", 409);
            var now = DateTimeOffset.UtcNow;
            var fileId = "f" + (++_fileSequence).ToString("x") + Guid.NewGuid().ToString("N")[..8];
            var attachment = new Attachment(fileId, name, data.Length, mime);
            var message = new Message(++_sequence, request.Channel, person.Member, caption, now, attachment);
            person.LastSeen = DateTimeOffset.UtcNow;
            _messages.Add(message);
            _shared.Add(new SharedFile(fileId, name, data.Length, mime, request.Channel, person.Member, now, message.Id));
            _fileData[fileId] = data;
            TrimChannel(request.Channel);
            _revision++;
            return Results.Ok(message);
        }
    }

    IResult Download(string authorization, string id)
    {
        lock (_gate)
        {
            Prune();
            if (!TryParticipant(authorization, out _)) return Error("会话已过期，请重新加入。", 401);
            var info = _shared.FirstOrDefault(f => f.Id == id);
            if (info is null || !_fileData.TryGetValue(id, out var data)) return Error("文件已不在文件库中。", 404);
            return Results.File(data, info.Mime, info.Name);
        }
    }

    IResult Recall(string authorization, RecallRequest request)
    {
        lock (_gate)
        {
            Prune();
            if (!TryParticipant(authorization, out var person)) return Error("会话已过期，请重新加入。", 401);
            var index = _messages.FindIndex(m => m.Id == request.MessageId);
            if (index < 0) return Error("消息不存在或已被清理。", 404);
            var message = _messages[index];
            if (message.Sender.Id != person.Member.Id) return Error("只能撤回自己发送的消息。", 403);
            if (message.Recalled) return Error("消息已经撤回。", 400);
            if (DateTimeOffset.UtcNow - message.Time > RecallWindow) return Error("超过 10 分钟的消息不能撤回。", 400);
            var updated = message with { Recalled = true, Text = "", File = null };
            _messages[index] = updated;
            if (message.File is { } file)
            {
                _shared.RemoveAll(f => f.Id == file.Id);
                _fileData.Remove(file.Id);
            }
            _revision++;
            return Results.Ok(updated);
        }
    }

    IResult Announce(string authorization, AnnouncementRequest request)
    {
        var text = (request.Text ?? "").Trim();
        if (text.Length > 500 || text.Any(c => char.IsControl(c) && c is not ('\n' or '\t' or '\r')))
            return Error("公告最多 500 个字符，且不能包含异常控制字符。", 400);
        lock (_gate)
        {
            Prune();
            if (!TryParticipant(authorization, out var person)) return Error("会话已过期，请重新加入。", 401);
            if (person.Member.Id != _ownerId) return Error("只有房主可以发布或修改公告。", 403);
            _notice = text.Length == 0 ? null : new Announcement(text, person.Member.Name, DateTimeOffset.UtcNow);
            _revision++;
            return Results.Ok(new NoticeState(_notice, _revision));
        }
    }

    IResult Profile(string authorization, ProfileRequest request)
    {
        if (!ValidAvatar(request.Avatar)) return Error("头像需要是 1 个表情或留空。", 400);
        if (request.Tone is < 0 or > 4) return Error("请选择有效的头像配色。", 400);
        lock (_gate)
        {
            Prune();
            if (!TryParticipant(authorization, out var person)) return Error("会话已过期，请重新加入。", 401);
            var updated = person.Member with { Avatar = CleanAvatar(request.Avatar), Tone = request.Tone };
            person.Member = updated;
            person.LastSeen = DateTimeOffset.UtcNow;
            for (var i = 0; i < _messages.Count; i++)
                if (_messages[i].Sender.Id == updated.Id) _messages[i] = _messages[i] with { Sender = updated };
            for (var i = 0; i < _shared.Count; i++)
                if (_shared[i].Sender.Id == updated.Id) _shared[i] = _shared[i] with { Sender = updated };
            _revision++;
            return Results.Ok(updated);
        }
    }

    IResult Typing(string authorization)
    {
        lock (_gate)
        {
            Prune();
            if (!TryParticipant(authorization, out var person)) return Error("会话已过期，请重新加入。", 401);
            var wasTyping = _typing.ContainsKey(person.Member.Id);
            _typing[person.Member.Id] = DateTimeOffset.UtcNow.AddSeconds(12);
            person.LastSeen = DateTimeOffset.UtcNow;
            if (!wasTyping) _revision++;
            return Results.Ok();
        }
    }

    void TrimChannel(string channel)
    {
        while (_messages.Count(m => m.Channel == channel) > 100)
        {
            var index = _messages.FindIndex(m => m.Channel == channel);
            var removed = _messages[index];
            _messages.RemoveAt(index);
            if (removed.File is { } file)
            {
                _shared.RemoveAll(f => f.Id == file.Id);
                _fileData.Remove(file.Id);
            }
        }
    }

    IResult Leave(string authorization)
    {
        lock (_gate)
        {
            if (authorization.StartsWith("Bearer ", StringComparison.Ordinal) && _people.Remove(authorization[7..], out var departed))
            {
                _typing.Remove(departed.Member.Id);
                _revision++;
            }
            return Results.NoContent();
        }
    }

    void Prune()
    {
        var threshold = DateTimeOffset.UtcNow.AddSeconds(-15);
        foreach (var key in _people.Where(p => p.Value.LastSeen < threshold).Select(p => p.Key).ToArray())
        {
            _people.Remove(key);
            _revision++;
        }
        var expiredTyping = _typing.Where(x => x.Value < DateTimeOffset.UtcNow).Select(x => x.Key).ToArray();
        foreach (var id in expiredTyping) _typing.Remove(id);
        if (expiredTyping.Length > 0) _revision++;
        if (_ownerId.Length > 0 && _people.Count > 0 && !_people.Values.Any(p => p.Member.Id == _ownerId))
        {
            _ownerId = _people.Values.First().Member.Id;
            _revision++;
        }
    }

    bool TryParticipant(string auth, out Participant person)
    {
        person = null!;
        if (auth.Length != 71 || !auth.StartsWith("Bearer ", StringComparison.Ordinal) || !_people.TryGetValue(auth[7..], out var found)) return false;
        person = found;
        return true;
    }

    static IResult Error(string message, int status) => Results.Json(new ApiError(message), statusCode: status);
    public async ValueTask DisposeAsync()
    {
        try { await _app.StopAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        finally { await _app.DisposeAsync().ConfigureAwait(false); }
    }
}
