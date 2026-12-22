using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SignalRoom.Core;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(JoinRequest))]
[JsonSerializable(typeof(SendRequest))]
[JsonSerializable(typeof(UploadRequest))]
[JsonSerializable(typeof(RecallRequest))]
[JsonSerializable(typeof(AnnouncementRequest))]
[JsonSerializable(typeof(NoticeState))]
[JsonSerializable(typeof(ProfileRequest))]
[JsonSerializable(typeof(Joined))]
[JsonSerializable(typeof(Snapshot))]
[JsonSerializable(typeof(Message))]
[JsonSerializable(typeof(Member))]
[JsonSerializable(typeof(ApiError))]
internal sealed partial class RoomJson : JsonSerializerContext;

public sealed class RoomClient : IDisposable
{
    readonly HttpClient _http;
    RoomClient(Invite invite)
    {
        _http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, MaxConnectionsPerServer = 4 })
        {
            BaseAddress = invite.Address,
            Timeout = TimeSpan.FromSeconds(8)
        };
    }

    public Member Me { get; private set; } = null!;

    public static async Task<RoomClient> ConnectAsync(Invite invite, string name, CancellationToken cancellation = default, string? avatar = null, int? tone = null)
    {
        var client = new RoomClient(invite);
        try
        {
            using var response = await client._http.PostAsJsonAsync("v1/join", new JoinRequest(invite.Code, name, avatar, tone), RoomJson.Default.JoinRequest, cancellation).ConfigureAwait(false);
            await Check(response, cancellation).ConfigureAwait(false);
            var joined = await response.Content.ReadFromJsonAsync(RoomJson.Default.Joined, cancellation).ConfigureAwait(false) ?? throw new RoomException("房间响应为空。");
            client._http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", joined.Token);
            client.Me = joined.Me;
            return client;
        }
        catch { client.Dispose(); throw; }
    }

    public async Task<Snapshot?> ReadAsync(long? after = null, CancellationToken cancellation = default)
    {
        using var response = await _http.GetAsync(after is null ? "v1/snapshot" : $"v1/snapshot?after={after.Value}", cancellation).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NoContent) return null;
        await Check(response, cancellation).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync(RoomJson.Default.Snapshot, cancellation).ConfigureAwait(false);
    }

    public async Task<Message> SendAsync(string channel, string text, long? replyTo = null, CancellationToken cancellation = default)
    {
        using var response = await _http.PostAsJsonAsync("v1/message", new SendRequest(channel, text, replyTo), RoomJson.Default.SendRequest, cancellation).ConfigureAwait(false);
        await Check(response, cancellation).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync(RoomJson.Default.Message, cancellation).ConfigureAwait(false) ?? throw new RoomException("消息未收到确认。");
    }

    public async Task TypingAsync(CancellationToken cancellation = default)
    {
        using var response = await _http.PostAsync("v1/typing", null, cancellation).ConfigureAwait(false);
        await Check(response, cancellation).ConfigureAwait(false);
    }

    public async Task<Message> SendFileAsync(string channel, string name, string mime, byte[] data, string caption = "", CancellationToken cancellation = default)
    {
        var upload = new UploadRequest(channel, name, mime, Convert.ToBase64String(data), caption);
        using var response = await _http.PostAsJsonAsync("v1/upload", upload, RoomJson.Default.UploadRequest, cancellation).ConfigureAwait(false);
        await Check(response, cancellation).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync(RoomJson.Default.Message, cancellation).ConfigureAwait(false) ?? throw new RoomException("附件未收到确认。");
    }

    public async Task<byte[]> DownloadFileAsync(string id, CancellationToken cancellation = default)
    {
        using var response = await _http.GetAsync($"v1/file/{Uri.EscapeDataString(id)}", cancellation).ConfigureAwait(false);
        await Check(response, cancellation).ConfigureAwait(false);
        return await response.Content.ReadAsByteArrayAsync(cancellation).ConfigureAwait(false);
    }

    public async Task<Message> RecallAsync(long messageId, CancellationToken cancellation = default)
    {
        using var response = await _http.PostAsJsonAsync("v1/recall", new RecallRequest(messageId), RoomJson.Default.RecallRequest, cancellation).ConfigureAwait(false);
        await Check(response, cancellation).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync(RoomJson.Default.Message, cancellation).ConfigureAwait(false) ?? throw new RoomException("撤回未收到确认。");
    }

    public async Task<NoticeState> SetAnnouncementAsync(string text, CancellationToken cancellation = default)
    {
        using var response = await _http.PostAsJsonAsync("v1/announcement", new AnnouncementRequest(text), RoomJson.Default.AnnouncementRequest, cancellation).ConfigureAwait(false);
        await Check(response, cancellation).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync(RoomJson.Default.NoticeState, cancellation).ConfigureAwait(false) ?? throw new RoomException("公告未收到确认。");
    }

    public async Task<Member> UpdateProfileAsync(string avatar, int tone, CancellationToken cancellation = default)
    {
        using var response = await _http.PostAsJsonAsync("v1/profile", new ProfileRequest(avatar, tone), RoomJson.Default.ProfileRequest, cancellation).ConfigureAwait(false);
        await Check(response, cancellation).ConfigureAwait(false);
        var updated = await response.Content.ReadFromJsonAsync(RoomJson.Default.Member, cancellation).ConfigureAwait(false) ?? throw new RoomException("头像未收到确认。");
        Me = updated;
        return updated;
    }

    public async Task LeaveAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try { using var response = await _http.PostAsync("v1/leave", null, timeout.Token).ConfigureAwait(false); }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException) { }
    }

    static async Task Check(HttpResponseMessage response, CancellationToken cancellation)
    {
        if (response.IsSuccessStatusCode) return;
        if (response.StatusCode == HttpStatusCode.Unauthorized) throw new RoomSessionExpired();
        if (response.Content.Headers.ContentType?.MediaType == "application/json")
        {
            var error = await response.Content.ReadFromJsonAsync(RoomJson.Default.ApiError, cancellation).ConfigureAwait(false);
            if (error?.Error is { Length: > 0 and <= 180 }) throw new RoomException(error.Error);
        }
        throw new RoomException(response.StatusCode == HttpStatusCode.TooManyRequests ? "操作过于频繁，请稍后再试。" : $"房间拒绝了请求（{(int)response.StatusCode}）。");
    }

    public void Dispose() => _http.Dispose();
}

public sealed class RoomSessionExpired() : Exception("会话已过期，请重新加入。");
