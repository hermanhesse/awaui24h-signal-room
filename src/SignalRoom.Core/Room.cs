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
public sealed record Member(string Id, string Name, int Tone);
public sealed record Message(long Id, string Channel, Member Sender, string Text, DateTimeOffset Time);
public sealed record Snapshot(long Revision, Member[] Members, Message[] Messages);
public sealed record Joined(string Token, Member Me);
public sealed record JoinRequest(string Code, string Name);
public sealed record SendRequest(string Channel, string Text);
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
    public static IReadOnlyList<Channel> Channels { get; } = Array.AsReadOnly(new Channel[] {
        new("general", "公共频道", "打声招呼，也欢迎分享今天正在做的事。"),
        new("project", "项目协作", "同步进度、交换想法，把事情一起向前推。"),
        new("random", "随便聊聊", "留给工作之外的小事。")
    });
    const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    readonly object _gate = new();
    readonly Dictionary<string, Participant> _people = new(StringComparer.Ordinal);
    readonly List<Message> _messages = [];
    readonly WebApplication _app;
    long _revision, _sequence;
    int _nextTone;
    sealed class Participant(Member member)
    {
        public Member Member { get; } = member;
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
        app.MapPost("/v1/leave", (HttpRequest request) => Leave(request.Headers.Authorization.ToString()));
    }

    public string Code { get; }
    public int Port { get; private set; }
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
            options.Limits.MaxRequestBodySize = 16_384;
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

    IResult Join(JoinRequest request)
    {
        if (request.Code is not { Length: 6 } || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(request.Code), Encoding.UTF8.GetBytes(Code)))
            return Error("邀请码不正确，或房间已经重开。", 403);
        var name = request.Name?.Trim() ?? "";
        if (name.Length is < 1 or > 20 || name.Any(char.IsControl)) return Error("昵称需要 1–20 个字符，且不能换行。", 400);
        lock (_gate)
        {
            Prune();
            if (_people.Count >= 24) return Error("房间已满（最多 24 人）。", 409);
            if (_people.Values.Any(x => string.Equals(x.Member.Name, name, StringComparison.OrdinalIgnoreCase)))
                return Error("昵称已被使用，请换一个。", 409);
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var member = new Member(Guid.NewGuid().ToString("N"), name, _nextTone++ % 5);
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
            return Results.Ok(new Snapshot(_revision, _people.Values.Select(p => p.Member).ToArray(), _messages.ToArray()));
        }
    }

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
            var message = new Message(++_sequence, request.Channel, person.Member, text, now);
            _messages.Add(message);
            if (_messages.Count(m => m.Channel == request.Channel) > 100)
                _messages.RemoveAt(_messages.FindIndex(m => m.Channel == request.Channel));
            _revision++;
            return Results.Ok(message);
        }
    }

    IResult Leave(string authorization)
    {
        lock (_gate)
        {
            if (authorization.StartsWith("Bearer ", StringComparison.Ordinal) && _people.Remove(authorization[7..])) _revision++;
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
