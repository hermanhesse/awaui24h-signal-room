using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SignalRoom.Core;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(JoinRequest))]
[JsonSerializable(typeof(SendRequest))]
[JsonSerializable(typeof(Joined))]
[JsonSerializable(typeof(Snapshot))]
[JsonSerializable(typeof(Message))]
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
            Timeout = TimeSpan.FromSeconds(4)
        };
    }

    public Member Me { get; private set; } = null!;

    public static async Task<RoomClient> ConnectAsync(Invite invite, string name, CancellationToken cancellation = default)
    {
        var client = new RoomClient(invite);
        try
        {
            using var response = await client._http.PostAsJsonAsync("v1/join", new JoinRequest(invite.Code, name), RoomJson.Default.JoinRequest, cancellation).ConfigureAwait(false);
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

    public async Task<Message> SendAsync(string channel, string text, CancellationToken cancellation = default)
    {
        using var response = await _http.PostAsJsonAsync("v1/message", new SendRequest(channel, text), RoomJson.Default.SendRequest, cancellation).ConfigureAwait(false);
        await Check(response, cancellation).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync(RoomJson.Default.Message, cancellation).ConfigureAwait(false) ?? throw new RoomException("消息未收到确认。");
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
        throw new RoomException(response.StatusCode == HttpStatusCode.TooManyRequests ? "加入房间过于频繁，请稍后再试。" : $"房间拒绝了请求（{(int)response.StatusCode}）。");
    }

    public void Dispose() => _http.Dispose();
}

public sealed class RoomSessionExpired() : Exception("会话已过期，请重新加入。");
