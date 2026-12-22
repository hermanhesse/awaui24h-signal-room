using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using AwAUI.Platform;
using AwAUI.UI;
using SignalRoom.Core;

namespace SignalRoom.Desktop;

public partial class MainPage
{
    static readonly Snapshot Empty = new(-1, [], []);
    readonly State<int> _mode = new(0);
    readonly State<bool> _demo = new(false), _busy = new(false), _sending = new(false), _healthy = new(false), _copied = new(false);
    readonly State<string> _nickname = new(""), _inviteText = new(""), _draft = new(""), _notice = new(""), _channel = new("general");
    readonly State<Member?> _me = new((Member?)null);
    readonly State<Invite?> _invite = new((Invite?)null);
    readonly State<Invite[]> _addresses = new([]);
    readonly State<Snapshot> _snapshot = new(Empty);
    readonly State<long[]> _seen = new([0, 0, 0]);
    readonly ScrollController _scroller = new();
    RoomHost? _host;
    RoomClient? _client;
    CancellationTokenSource? _poll, _lifetime;
    readonly ConcurrentQueue<Action> _uiWork = new();
    IDisposable? _pump;
    int _generation;
    bool _loopbackOnly;

    Channel CurrentChannel => RoomHost.Channels.First(c => c.Id == _channel.Value);
    Message[] VisibleMessages => _snapshot.Value.Messages.Where(m => m.Channel == _channel.Value).ToArray();
    int OnlineCount => _snapshot.Value.Members.Length;
    int DraftLength => _draft.Value.Length;
    string IdentityLabel => _demo.Value ? "演示用户" : _mode.Value == 1 ? "本机 · 房主" : _mode.Value == 2 ? "本机 · 成员" : "尚未加入房间";
    string ConnectionLabel => _demo.Value ? "演示会话" : _mode.Value == 0 ? "等待连接" : !_healthy.Value ? "重连中" : _mode.Value == 1 ? (_loopbackOnly ? "仅本机可用" : "房间运行中") : "已加入房间";
    string InviteHint => _demo.Value ? "这里展示邀请码的位置。退出演示后可创建真实房间。" : _mode.Value == 0 ? "创建房间后，把邀请地址发给同一网络下的朋友。" : _loopbackOnly ? "未找到可用的局域网地址；此邀请仅能连接本机。" : "对方需要运行近场，并与房主处于同一个局域网。";
    string TranscriptDate => (_demo.Value ? DemoTime : DateTimeOffset.Now).ToString("yyyy.MM.dd", CultureInfo.InvariantCulture) + " / 会话";
    string AddressLabel => $"切换地址 · {Array.IndexOf(_addresses.Value, _invite.Value) + 1}/{_addresses.Value.Length}";

    protected override void OnMount()
    {
        _lifetime = new();
        _pump = Root?.Clock?.Schedule(TimeSpan.FromMilliseconds(32), DrainUI);
        if (LaunchOptions.Demo) ShowDemo();
    }

    protected override void OnUnmount()
    {
        _pump?.Dispose();
        _pump = null;
        _lifetime?.Cancel();
        _lifetime?.Dispose();
        _lifetime = null;
        _poll?.Cancel();
        _poll?.Dispose();
        _poll = null;
        var client = _client;
        var host = _host;
        _client = null;
        _host = null;
        _ = CloseAsync(client, host);
    }

    void OnUI(Action action) => _uiWork.Enqueue(action);

    // Clock callbacks execute on the window's UI thread; all state writes stay on that thread.
    void DrainUI()
    {
        if (!IsMounted || _lifetime is null || _lifetime.IsCancellationRequested) return;
        while (_uiWork.TryDequeue(out var action)) action();
        if (IsMounted && _lifetime is { IsCancellationRequested: false } && _pump is not null)
            _pump = Root?.Clock?.Schedule(TimeSpan.FromMilliseconds(32), DrainUI);
    }

    void Create() => _ = OpenAsync(true);
    void Join() => _ = OpenAsync(false);
    void Send() => _ = SendAsync();
    void Copy() => _ = CopyAsync();

    async Task OpenAsync(bool create)
    {
        if (_busy.Peek() || _mode.Peek() != 0 || _lifetime is null) return;
        var nickname = _nickname.Peek().Trim();
        if (nickname.Length is < 1 or > 20 || nickname.Any(char.IsControl))
        {
            _notice.Value = "先填写 1–20 个字符的昵称。";
            return;
        }
        Invite? target = null;
        if (!create)
        {
            try { target = Invite.Parse(_inviteText.Peek()); }
            catch (RoomException error) { _notice.Value = error.Message; return; }
        }
        _busy.Value = true;
        _notice.Value = "";
        var lifetime = _lifetime.Token;
        RoomHost? host = null;
        RoomClient? client = null;
        try
        {
            Invite[] addresses = [];
            var loopbackOnly = false;
            if (create)
            {
                try { host = await RoomHost.StartAsync(cancellation: lifetime).ConfigureAwait(false); }
                catch (IOException) { host = await RoomHost.StartAsync(0, cancellation: lifetime).ConfigureAwait(false); }
                target = host.LocalInvite;
                addresses = host.LanInvites();
                loopbackOnly = addresses.Length == 0;
                if (loopbackOnly) addresses = [target];
            }
            else addresses = [target!];
            client = await RoomClient.ConnectAsync(target!, nickname, lifetime).ConfigureAwait(false);
            var start = await client.ReadAsync(cancellation: lifetime).ConfigureAwait(false) ?? Empty;
            var connected = client;
            var serving = host;
            OnUI(() =>
            {
                if (!IsMounted || lifetime.IsCancellationRequested) { _ = CloseAsync(connected, serving); return; }
                _client = connected;
                _host = serving;
                _loopbackOnly = loopbackOnly;
                var cancellation = _poll = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                _generation++;
                Reactive.Batch(() =>
                {
                    _mode.Value = create ? 1 : 2;
                    _healthy.Value = true;
                    _busy.Value = false;
                    _me.Value = connected.Me;
                    _addresses.Value = addresses;
                    _invite.Value = addresses[0];
                    _seen.Value = RoomHost.Channels.Select(c => LastMessage(start, c.Id)).ToArray();
                    _snapshot.Value = start;
                });
                FollowBottom();
                _ = PollAsync(connected, _generation, start.Revision, cancellation.Token);
            });
        }
        catch (Exception error)
        {
            try { await CloseAsync(client, host).ConfigureAwait(false); }
            finally
            {
                OnUI(() =>
                {
                    if (lifetime.IsCancellationRequested) return;
                    _busy.Value = false;
                    _notice.Value = error is RoomException ? error.Message : create ? "无法创建房间。请确认系统允许本应用使用网络。" : "没能连接到房主。请确认处于同一网络、房间仍开启，且防火墙允许连接。";
                });
            }
        }
    }

    async Task PollAsync(RoomClient client, int generation, long after, CancellationToken cancellation)
    {
        int errors = 0;
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(650), cancellation).ConfigureAwait(false);
                try
                {
                    var snapshot = await client.ReadAsync(after, cancellation).ConfigureAwait(false);
                    if (snapshot is not null) after = snapshot.Revision;
                    var recovered = errors > 0;
                    errors = 0;
                    if (snapshot is not null || recovered) OnUI(() =>
                    {
                        if (_generation != generation || !IsMounted) return;
                        if (snapshot is not null) Apply(snapshot);
                        if (recovered) { _healthy.Value = true; _notice.Value = "连接已恢复。"; }
                    });
                }
                catch (RoomSessionExpired)
                {
                    OnUI(() => { if (_generation == generation && IsMounted) ExitWith("连接已失效，请重新加入房间。"); });
                    return;
                }
                catch (Exception error) when (!cancellation.IsCancellationRequested && error is HttpRequestException or OperationCanceledException or RoomException or JsonException)
                {
                    if (++errors == 1) OnUI(() =>
                    {
                        if (_generation != generation || !IsMounted) return;
                        _healthy.Value = false;
                        _notice.Value = "连接中断，正在尝试恢复…";
                    });
                    if (errors >= 6)
                    {
                        OnUI(() => { if (_generation == generation && IsMounted) ExitWith("房主暂时不可达。确认房间仍开启后，可用原邀请重新加入。"); });
                        return;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }

    async Task SendAsync()
    {
        if (_sending.Peek() || _mode.Peek() == 0) return;
        var original = _draft.Peek();
        var draft = original.Trim();
        if (draft.Length == 0) { _notice.Value = "输入一些内容再发送。"; return; }
        if (draft.Length > 1000) { _notice.Value = "每条消息最多 1000 个字符。"; return; }
        var ch = _channel.Peek();
        if (_demo.Peek())
        {
            var view = _snapshot.Peek();
            Apply(view with { Revision = view.Revision + 1, Messages = [..view.Messages, new(view.Messages.Select(m => m.Id).DefaultIfEmpty().Max() + 1, ch, _me.Peek()!, draft, DateTimeOffset.Now)] });
            _notice.Value = "";
            _draft.Value = "";
            FollowBottom();
            return;
        }
        var client = _client;
        if (client is null) return;
        if (!_healthy.Peek()) { _notice.Value = "尚未恢复连接，草稿已保留。"; return; }
        var generation = _generation;
        var cancellation = _poll?.Token ?? default;
        _sending.Value = true;
        _notice.Value = "";
        try
        {
            var sent = await client.SendAsync(ch, draft, cancellation).ConfigureAwait(false);
            OnUI(() =>
            {
                if (_generation != generation || !IsMounted) return;
                _sending.Value = false;
                if (_draft.Peek() == original) _draft.Value = "";
                var current = _snapshot.Peek();
                if (!current.Messages.Any(m => m.Id == sent.Id)) Apply(current with { Messages = [..current.Messages, sent] });
                if (_channel.Peek() == ch) FollowBottom();
            });
        }
        catch (Exception error)
        {
            OnUI(() =>
            {
                if (_generation != generation || !IsMounted) return;
                _sending.Value = false;
                if (error is RoomSessionExpired) { ExitWith("会话已经过期，请重新加入。草稿已保留。"); return; }
                _notice.Value = error is RoomException ? error.Message : "发送未确认，草稿已保留。请检查连接后再试。";
            });
        }
    }

    void Apply(Snapshot snapshot)
    {
        var before = _snapshot.Peek();
        if (snapshot.Revision < before.Revision) return;
        var channel = _channel.Peek();
        var prior = LastMessage(before, channel);
        var latest = LastMessage(snapshot, channel);
        var follow = _scroller.MaxOffset.Y - _scroller.OffsetY < 45;
        Reactive.Batch(() => { _snapshot.Value = snapshot; MarkSeen(channel, latest); });
        if (follow && prior != latest) FollowBottom();
    }

    void Select(string channel)
    {
        Reactive.Batch(() => { _channel.Value = channel; MarkSeen(channel, LastMessage(_snapshot.Peek(), channel)); });
        FollowBottom();
    }

    void FollowBottom() => Root?.RequestAfterLayout(() => { if (IsMounted) _scroller.JumpTo(0, _scroller.MaxOffset.Y); });
    static long LastMessage(Snapshot snapshot, string channel) => snapshot.Messages.Where(m => m.Channel == channel).Select(m => m.Id).DefaultIfEmpty().Max();
    static int ChannelNumber(string channel) => channel == "general" ? 0 : channel == "project" ? 1 : 2;
    void MarkSeen(string channel, long id)
    {
        var index = ChannelNumber(channel);
        var seen = _seen.Peek();
        if (seen[index] >= id) return;
        var updated = (long[])seen.Clone();
        updated[index] = id;
        _seen.Value = updated;
    }
    int Unread(string channel) => channel == _channel.Value ? 0 : _snapshot.Value.Messages.Count(m => m.Channel == channel && m.Id > _seen.Value[ChannelNumber(channel)] && m.Sender.Id != _me.Value?.Id);
    string MessageAlignment(Message item) => item.Sender.Id == _me.Value?.Id ? "mine" : "";
    string MessageTone(Message item) => item.Sender.Id == _me.Value?.Id ? "own-bubble" : "";
    string MemberRole(Member member) => member.Id == _me.Value?.Id ? "你 · THIS DEVICE" : "同网成员";
    static string Tone(int tone) => $"tone-{tone}";
    static string ChannelTone(string channel) => channel == "general" ? "tile-mint" : channel == "project" ? "tile-lilac" : "tile-butter";
    static string Initial(string name) => name.Length > 0 ? StringInfo.GetNextTextElement(name) : "?";

    void NextAddress()
    {
        var list = _addresses.Peek();
        if (list.Length > 1) _invite.Value = list[(Array.IndexOf(list, _invite.Peek()) + 1) % list.Length];
    }

    async Task CopyAsync()
    {
        var invite = _invite.Peek();
        if (invite is null || _demo.Peek()) return;
        var generation = _generation;
        try
        {
            await Platform.Clipboard.SetTextAsync(invite.ToString()).ConfigureAwait(false);
            OnUI(() => { if (_generation == generation && IsMounted) { _notice.Value = "邀请地址已复制。发给同一网络下的朋友即可。"; _copied.Value = true; } });
            _ = ResetCopiedAsync(generation);
        }
        catch
        {
            OnUI(() => { if (_generation == generation && IsMounted) _notice.Value = $"剪贴板不可用，请手动输入：{invite}"; });
        }
    }

    async Task ResetCopiedAsync(int generation)
    {
        await Task.Delay(1600).ConfigureAwait(false);
        OnUI(() => { if (_generation == generation && IsMounted) _copied.Value = false; });
    }

    void Exit() => ExitWith(_demo.Peek() ? "" : _mode.Peek() == 1 ? "房间已关闭，未保存聊天记录。" : "已离开房间。");
    void ExitWith(string reason)
    {
        _generation++;
        _poll?.Cancel();
        _poll?.Dispose();
        _poll = null;
        var client = _client;
        var host = _host;
        _client = null;
        _host = null;
        Reactive.Batch(() =>
        {
            _mode.Value = 0;
            if (_demo.Peek()) _draft.Value = "";
            _demo.Value = false;
            _healthy.Value = false;
            _busy.Value = false;
            _sending.Value = false;
            _copied.Value = false;
            _notice.Value = reason;
            _snapshot.Value = Empty;
            _seen.Value = [0, 0, 0];
            _me.Value = null;
            _addresses.Value = [];
            _invite.Value = null;
        });
        _ = CloseAsync(client, host);
    }

    static async Task CloseAsync(RoomClient? client, RoomHost? host)
    {
        try { if (client is not null) await client.LeaveAsync().ConfigureAwait(false); }
        catch (ObjectDisposedException) { }
        finally
        {
            client?.Dispose();
            if (host is not null) await host.DisposeAsync().ConfigureAwait(false);
        }
    }

    static readonly DateTimeOffset DemoTime = new(2026, 12, 23, 10, 42, 0, TimeSpan.FromHours(8));
    void ShowDemo()
    {
        var lin = new Member("demo-lin", "林间", 0);
        var you = new Member("demo-you", "顾北", 1);
        var qiao = new Member("demo-qiao", "小乔", 2);
        var bo = new Member("demo-bo", "阿泊", 3);
        var demo = new Snapshot(1, [lin, you, qiao, bo], [
            new(1, "general", lin, "大家好，二楼工作室的局域网房间开好了。", DemoTime.AddMinutes(-7)),
            new(2, "general", qiao, "收到！不用再切账号，方便多了。", DemoTime.AddMinutes(-6)),
            new(3, "general", you, "我也进来了。等会儿在 #项目协作 同步一下进度。", DemoTime.AddMinutes(-4)),
            new(4, "project", bo, "我刚把第一版交互过了一遍，随时可以开聊。", DemoTime.AddMinutes(-3)),
            new(5, "general", bo, "好，我先把今天的讨论提纲准备好。", DemoTime.AddMinutes(-1)),
            new(6, "project", qiao, "我在项目频道等大家。", DemoTime),
            new(7, "random", lin, "茶水间多了一罐咖啡豆，欢迎来喝。", DemoTime)
        ]);
        Reactive.Batch(() =>
        {
            _demo.Value = true;
            _mode.Value = 2;
            _healthy.Value = true;
            _notice.Value = "";
            _snapshot.Value = demo;
            _seen.Value = [5, 0, 0];
            _me.Value = you;
        });
    }
}
