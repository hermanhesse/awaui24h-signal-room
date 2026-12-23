using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AwAUI.Platform;
using AwAUI.UI;
using SignalRoom.Core;

namespace SignalRoom.Desktop;

public partial class MainPage
{
    static readonly Snapshot Empty = new(-1, [], []);
    public static readonly string[] EmojiChoices = ["😀", "😄", "😂", "😅", "😊", "😉", "😎", "🤔", "🥳", "😴", "🤯", "😭", "😍", "🔥", "👍", "👏", "🙏", "🎉", "✨", "💡", "✅", "📌", "☕", "🚀"];
    public static readonly string[] AvatarChoices = ["🦊", "🐼", "🐱", "🐰", "🐻", "🐨", "🦁", "🐯", "🐸", "🐧", "🦄", "🐙"];
    public sealed record EmojiRow(string Key, string[] Items);
    public static readonly EmojiRow[] EmojiRows = [new("top", EmojiChoices[..12]), new("bottom", EmojiChoices[12..])];
    public sealed record VkRow(string Key, string[] Keys);
    public static readonly string[] VkPhrases = ["你好", "收到", "谢谢", "稍等", "好的", "没问题"];
    public static readonly string[] VkDigits = ["1", "2", "3", "4", "5", "6", "7", "8", "9", "0"];
    public static readonly VkRow[] VkLetterRows =
    [
        new("q", ["q", "w", "e", "r", "t", "y", "u", "i", "o", "p"]),
        new("a", ["a", "s", "d", "f", "g", "h", "j", "k", "l"]),
        new("z", ["z", "x", "c", "v", "b", "n", "m", ",", "."])
    ];
    public static readonly VkRow[] VkSymbolRows =
    [
        new("p1", ["，", "。", "？", "！", "、", "：", "；", "“", "”", "（", "）"]),
        new("p2", ["《", "》", "【", "】", "「", "」", "…", "—", "·", "～", "＋"]),
        new("s3", ["@", "#", "￥", "%", "&", "*", "/", "\\", "(", ")"]),
        new("s4", ["-", "_", "=", "+", "<", ">", "|", "^", "~"])
    ];
    readonly State<int> _mode = new(0);
    readonly State<bool> _demo = new(false), _busy = new(false), _sending = new(false), _healthy = new(false), _copied = new(false);
    readonly State<string> _nickname = new(""), _inviteText = new(""), _draft = new(""), _notice = new(""), _channel = new("general");
    readonly State<Member?> _me = new((Member?)null);
    readonly State<Invite?> _invite = new((Invite?)null);
    readonly State<Invite[]> _addresses = new([]);
    readonly State<Snapshot> _snapshot = new(Empty);
    readonly State<long[]> _seen = new([0, 0, 0]);
    readonly State<int> _zoom = new(100);
    readonly State<string> _rightTab = new("notice");
    readonly State<string> _layout = new("desktop");
    readonly State<string> _mobilePage = new("chat");
    readonly State<bool> _rightOpen = new(false);
    readonly State<bool> _emojiOpen = new(false), _avatarOpen = new(false), _uploading = new(false), _announcing = new(false);
    readonly State<bool> _vkOpen = new(false), _vkShift = new(false), _vkSymbols = new(false);
    readonly State<string> _avatar = new(""), _avatarDraft = new(""), _announcementDraft = new("");
    readonly State<int> _avatarTone = new(-1), _avatarToneDraft = new(0);
    readonly State<string> _savingId = new("");
    readonly State<bool> _searchOpen = new(false), _atBottom = new(true);
    readonly State<string> _searchText = new(""), _typingText = new(""), _replyQuote = new("");
    readonly State<long?> _replyTo = new((long?)null);
    readonly State<int> _newBelow = new(0);
    readonly State<string> _tableSource = new("members");
    readonly State<string> _tableQuery = new("");
    readonly State<string> _tableSort = new("default");
    readonly State<bool> _tableAsc = new(false), _tableCopied = new(false);
    readonly State<int> _tablePage = new(0), _tablePageSize = new(5), _tableCols = new(15);
    readonly Dictionary<string, string> _drafts = new(StringComparer.Ordinal);
    DateTimeOffset _lastTypingSent = DateTimeOffset.MinValue;
    readonly Dictionary<string, (string Name, string Mime, byte[] Data)> _demoFiles = new(StringComparer.Ordinal);
    readonly ScrollController _scroller = new();
    readonly ScrollController _panelScroller = new();
    RoomHost? _host;
    RoomClient? _client;
    CancellationTokenSource? _poll, _lifetime;
    readonly ConcurrentQueue<Action> _uiWork = new();
    IDisposable? _pump;
    int _generation;
    bool _loopbackOnly;

    public sealed record MemberStat(Member Member, int Count, int Chars, int Bar);
    public sealed record ChannelStat(Channel Channel, int Count, int Bar);
    public sealed record TimelineGroup(string Date, SharedFile[] Items);
    public sealed record TextRun(string Text, string Style, int Key = 0);
    public sealed record FormatLine(string Key, TextRun[] Runs);
    public sealed record MessageRow(Message Message, bool Grouped, bool Searching);
    public sealed record TrendPoint(string Key, string Label, int Count, int Height);
    public sealed record ChartSlice(string Key, string Label, int Count, int Percent, string Color);
    public sealed record ChannelBar(string Key, string Label, int Count, int Height, string Tone);
    public sealed record HourBar(string Key, int Count, int Height, bool Peak);
    public sealed record TableColumn(int Index, string Key, string Label, string Class, bool Locked = false);
    public sealed record TableCell(int Index, string Key, string Text, string Class);
    public sealed record TableRow(string Key, TableCell[] Cells);
    sealed record TableMessageItem(long Id, DateTimeOffset Time, string Sender, string Channel, string Preview, string Search);
    sealed record TableMemberItem(string Id, string Name, string Role, int Count, int Chars, int Share, string Search);
    sealed record TableFileItem(string Id, string Name, long Size, DateTimeOffset Time, string Sender, string Channel, string SizeText, string Search);

    Channel CurrentChannel => RoomHost.Channels.First(c => c.Id == _channel.Value);
    Message[] VisibleMessages => _snapshot.Value.Messages.Where(m => m.Channel == _channel.Value).ToArray();
    MessageRow[] Rows
    {
        get
        {
            var query = _searchText.Value.Trim();
            var searching = _searchOpen.Value && query.Length > 0;
            var source = VisibleMessages;
            if (searching)
                source = source.Where(m => !m.Recalled && (
                    (m.Text.Length > 0 && ContainsText(m.Text, query)) ||
                    (m.File is { } f && ContainsText(f.Name, query)) ||
                    ContainsText(m.Sender.Name, query))).ToArray();
            var rows = new List<MessageRow>();
            Message? prev = null;
            foreach (var m in source)
            {
                var grouped = !searching && !m.Recalled && prev is { Recalled: false } && m.ReplyTo is null &&
                    prev.Sender.Id == m.Sender.Id && m.Time - prev.Time < TimeSpan.FromMinutes(5);
                rows.Add(new MessageRow(m, grouped, searching));
                prev = m;
            }
            return rows.ToArray();
        }
    }
    static bool ContainsText(string haystack, string needle) => haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);
    SharedFile[] Files => (_snapshot.Value.Files ?? []).OrderByDescending(f => f.Time).ToArray();
    Announcement? Notice => _snapshot.Value.Notice;
    int OnlineCount => _snapshot.Value.Members.Length;
    int DraftLength => _draft.Value.Length;
    int DraftHeight => Math.Clamp(34 + Math.Max(0, _draft.Value.Split('\n').Length - 1) * 17, 34, 92);
    bool IsHost => _mode.Value == 1;
    bool CanPublish => _demo.Value || _mode.Value == 1;
    int FileTotalSize => Files.Sum(f => (int)f.Size);
    string IdentityLabel => _demo.Value ? "演示用户" : _mode.Value == 1 ? "本机 · 房主" : _mode.Value == 2 ? "本机 · 成员" : "尚未加入房间";
    string ConnectionLabel => _demo.Value ? "演示会话" : _mode.Value == 0 ? "等待连接" : !_healthy.Value ? "重连中" : _mode.Value == 1 ? (_loopbackOnly ? "仅本机可用" : "房间运行中") : "已加入房间";
    string InviteHint => _demo.Value ? "这里展示邀请码的位置。退出演示后可创建真实房间。" : _mode.Value == 0 ? "创建房间后，把邀请地址发给同一网络下的朋友。" : _loopbackOnly ? "未找到可用的局域网地址；此邀请仅能连接本机。" : "对方需要运行近场，并与房主处于同一个局域网。";
    string TranscriptDate => (_demo.Value ? DemoTime : DateTimeOffset.Now).ToString("yyyy.MM.dd", CultureInfo.InvariantCulture) + " / 会话";
    string AddressLabel => $"切换地址 · {Array.IndexOf(_addresses.Value, _invite.Value) + 1}/{_addresses.Value.Length}";
    string MyAvatar => _me.Value is { } me ? me.Avatar : _avatar.Value;
    int MyTone => _me.Value is { } me ? me.Tone : (_avatarTone.Value >= 0 ? _avatarTone.Value : 0);
    string RightTabTitle => _rightTab.Value switch { "notice" => "公告栏", "files" => "文件库", "timeline" => "发布时间线", "stats" => "话痨统计", "charts" => "数据图表", "tables" => "表格面板", _ => "在线成员" };
    string LayoutLabel => _layout.Value == "mobile" ? "手机" : _layout.Value == "compact" ? "紧凑" : "宽屏";
    int TotalUnread => RoomHost.Channels.Sum(c => Unread(c.Id));

    int TotalMessages => _snapshot.Value.Messages.Count(m => !m.Recalled);
    int TotalChars => _snapshot.Value.Messages.Where(m => !m.Recalled).Sum(m => m.Text.Length);
    int ActiveMembers => _snapshot.Value.Members.Count(m => _snapshot.Value.Messages.Any(x => !x.Recalled && x.Sender.Id == m.Id));
    string TopChatter => ChatterStats().FirstOrDefault() is { Count: > 0 } top ? top.Member.Name : "暂无";

    public MemberStat[] ChatterStats()
    {
        var messages = _snapshot.Value.Messages.Where(m => !m.Recalled).ToArray();
        var max = Math.Max(1, _snapshot.Value.Members.Select(m => messages.Count(x => x.Sender.Id == m.Id)).DefaultIfEmpty(1).Max());
        return _snapshot.Value.Members
            .Select(m => new MemberStat(m, messages.Count(x => x.Sender.Id == m.Id), messages.Where(x => x.Sender.Id == m.Id).Sum(x => x.Text.Length), messages.Count(x => x.Sender.Id == m.Id) * 100 / max))
            .Where(s => s.Count > 0 || _snapshot.Value.Members.Length <= 8)
            .OrderByDescending(s => s.Count).ThenBy(s => s.Member.Name, StringComparer.Ordinal).ToArray();
    }

    public ChannelStat[] ChannelStats()
    {
        var messages = _snapshot.Value.Messages.Where(m => !m.Recalled).ToArray();
        var max = Math.Max(1, RoomHost.Channels.Select(c => messages.Count(m => m.Channel == c.Id)).DefaultIfEmpty(1).Max());
        return RoomHost.Channels.Select(c => { var n = messages.Count(m => m.Channel == c.Id); return new ChannelStat(c, n, n * 100 / max); }).ToArray();
    }

    public TimelineGroup[] TimelineGroups() => Files.GroupBy(f => f.Time.ToLocalTime().ToString("yyyy.MM.dd", CultureInfo.InvariantCulture))
        .Select(g => new TimelineGroup(g.Key, g.OrderByDescending(f => f.Time).ToArray())).ToArray();

    DateTimeOffset ClockNow => _demo.Value ? DemoTime : DateTimeOffset.Now;
    int ReplyCount => _snapshot.Value.Messages.Count(m => !m.Recalled && m.ReplyTo is not null);

    public TrendPoint[] TrendPoints()
    {
        var today = ClockNow.ToLocalTime().Date;
        var messages = _snapshot.Value.Messages.Where(m => !m.Recalled).ToArray();
        var days = Enumerable.Range(0, 5).Select(i => today.AddDays(i - 4)).ToArray();
        var counts = days.Select(d => messages.Count(m => m.Time.ToLocalTime().Date == d)).ToArray();
        var max = Math.Max(1, counts.Max());
        return days.Select((d, i) => new TrendPoint("d" + i, i == 4 ? "今天" : d.ToString("MM.dd", CultureInfo.InvariantCulture), counts[i], Math.Max(3, counts[i] * 52 / max))).ToArray();
    }

    public ChartSlice[] MemberSlices()
    {
        var stats = ChatterStats().Where(s => s.Count > 0).ToArray();
        var total = stats.Sum(s => s.Count);
        if (total == 0) return [];
        string[] colors = ["#4a7aff", "#ff6ca5", "#ffc94d", "#34d399", "#8b7cf6", "#ff8a4c"];
        var slices = new List<ChartSlice>();
        var used = 0;
        for (var i = 0; i < stats.Length; i++)
        {
            var percent = i == stats.Length - 1 ? 100 - used : stats[i].Count * 100 / total;
            used += percent;
            slices.Add(new ChartSlice(stats[i].Member.Id, stats[i].Member.Name, stats[i].Count, percent, colors[i % colors.Length]));
        }
        return slices.ToArray();
    }

    public string DonutGradient()
    {
        var slices = MemberSlices();
        if (slices.Length == 0) return "conic-gradient(rgba(120,135,180,0.2) 0% 100%)";
        var sb = new StringBuilder("conic-gradient(");
        var start = 0;
        for (var i = 0; i < slices.Length; i++)
        {
            var end = i == slices.Length - 1 ? 100 : start + slices[i].Percent;
            if (i > 0) sb.Append(", ");
            sb.Append(slices[i].Color).Append(' ').Append(start).Append("% ").Append(end).Append('%');
            start = end;
        }
        return sb.Append(')').ToString();
    }

    public ChannelBar[] ChannelBars()
    {
        var stats = ChannelStats();
        var max = Math.Max(1, stats.Select(s => s.Count).DefaultIfEmpty(1).Max());
        return stats.Select(s => new ChannelBar(s.Channel.Id, s.Channel.Name, s.Count, Math.Max(4, s.Count * 46 / max), ChannelTone(s.Channel.Id))).ToArray();
    }

    public HourBar[] HourBars()
    {
        var counts = new int[24];
        foreach (var m in _snapshot.Value.Messages.Where(m => !m.Recalled)) counts[m.Time.ToLocalTime().Hour]++;
        var max = Math.Max(1, counts.Max());
        var peak = Array.IndexOf(counts, counts.Max());
        return Enumerable.Range(0, 24).Select(h => new HourBar("h" + h, counts[h], counts[h] > 0 ? Math.Max(3, counts[h] * 26 / max) : 2, counts[h] > 0 && h == peak)).ToArray();
    }

    string PeakHourLabel
    {
        get
        {
            var top = HourBars().OrderByDescending(b => b.Count).FirstOrDefault();
            return top is { Count: > 0 } ? $"最活跃 {top.Key[1..].PadLeft(2, '0')}:00 · {top.Count} 条" : "暂无消息";
        }
    }

    public TableColumn[] TableColumns() => _tableSource.Value switch
    {
        "messages" => [
            new(0, "time", "时间", "tc-time"),
            new(1, "sender", "成员", "tc-sender"),
            new(2, "text", "内容", "tc-fill", true),
            new(3, "channel", "频道", "tc-chan")
        ],
        "files" => [
            new(0, "name", "文件", "tc-fill", true),
            new(1, "size", "大小", "tc-size"),
            new(2, "sender", "成员", "tc-sender"),
            new(3, "channel", "频道", "tc-chan")
        ],
        _ => [
            new(0, "name", "成员", "tc-fill", true),
            new(1, "count", "消息", "tc-num"),
            new(2, "chars", "字符", "tc-num"),
            new(3, "share", "占比", "tc-num")
        ]
    };

    bool ColVisible(int index) => (_tableCols.Value & (1 << index)) != 0;
    public TableColumn[] VisibleColumns() => TableColumns().Where(c => ColVisible(c.Index)).ToArray();
    string TableHeaderLabel(TableColumn col) => _tableSort.Value == col.Key ? col.Label + (_tableAsc.Value ? " ▲" : " ▼") : col.Label;
    string TableSourceLabel => _tableSource.Value == "messages" ? "消息记录" : _tableSource.Value == "files" ? "文件清单" : "成员统计";
    string TableSortLabel => _tableSort.Value == "default" ? "默认排序" : $"按{TableColumns().FirstOrDefault(c => c.Key == _tableSort.Value)?.Label ?? "列"} {(_tableAsc.Value ? "↑" : "↓")}";
    int TableTotal => AllTableRows().Length;
    int TablePageCount => Math.Max(1, (TableTotal + _tablePageSize.Value - 1) / _tablePageSize.Value);
    int TablePageIndex => Math.Clamp(_tablePage.Value, 0, TablePageCount - 1);

    public TableRow[] AllTableRows()
    {
        var query = _tableQuery.Value.Trim();
        var needle = query.ToLowerInvariant();
        var asc = _tableAsc.Value;
        var sort = _tableSort.Value;
        if (_tableSource.Value == "messages")
        {
            var items = _snapshot.Value.Messages.Select(m =>
            {
                var body = m.Recalled ? "（已撤回）" : m.File is { } f
                    ? (m.Text.Trim().Length > 0 ? StripFormat(m.Text).Replace("\n", " ").Trim() + " [文件] " + f.Name : "[文件] " + f.Name)
                    : StripFormat(m.Text).Replace("\n", " ").Trim();
                var preview = body.Length > 26 ? body[..26] + "…" : body;
                var sender = m.Sender.Name;
                var channel = ChannelName(m.Channel);
                return new TableMessageItem(m.Id, m.Time, sender, channel, preview, (sender + " " + body + " " + channel).ToLowerInvariant());
            }).Where(x => needle.Length == 0 || x.Search.Contains(needle));
            items = sort switch
            {
                "time" => asc ? items.OrderBy(x => x.Time) : items.OrderByDescending(x => x.Time),
                "sender" => asc ? items.OrderBy(x => x.Sender, StringComparer.Ordinal) : items.OrderByDescending(x => x.Sender, StringComparer.Ordinal),
                "channel" => asc ? items.OrderBy(x => x.Channel, StringComparer.Ordinal) : items.OrderByDescending(x => x.Channel, StringComparer.Ordinal),
                "text" => asc ? items.OrderBy(x => x.Preview, StringComparer.Ordinal) : items.OrderByDescending(x => x.Preview, StringComparer.Ordinal),
                _ => items.OrderByDescending(x => x.Time)
            };
            return items.Select(x => new TableRow("m" + x.Id, new TableCell[] {
                new(0, "time", x.Time.ToLocalTime().ToString("dd HH:mm", CultureInfo.InvariantCulture), "tc-time"),
                new(1, "sender", x.Sender, "tc-sender"),
                new(2, "text", x.Preview, "tc-fill"),
                new(3, "channel", x.Channel, "tc-chan")
            }.Where(c => ColVisible(c.Index)).ToArray())).ToArray();
        }
        if (_tableSource.Value == "files")
        {
            var items = Files.Select(f =>
            {
                var sender = f.Sender.Name;
                var channel = ChannelName(f.Channel);
                return new TableFileItem(f.Id, f.Name, f.Size, f.Time, sender, channel, FormatSize(f.Size), (f.Name + " " + sender + " " + channel).ToLowerInvariant());
            }).Where(x => needle.Length == 0 || x.Search.Contains(needle));
            items = sort switch
            {
                "name" => asc ? items.OrderBy(x => x.Name, StringComparer.Ordinal) : items.OrderByDescending(x => x.Name, StringComparer.Ordinal),
                "size" => asc ? items.OrderBy(x => x.Size) : items.OrderByDescending(x => x.Size),
                "sender" => asc ? items.OrderBy(x => x.Sender, StringComparer.Ordinal) : items.OrderByDescending(x => x.Sender, StringComparer.Ordinal),
                "channel" => asc ? items.OrderBy(x => x.Channel, StringComparer.Ordinal) : items.OrderByDescending(x => x.Channel, StringComparer.Ordinal),
                _ => items.OrderByDescending(x => x.Time)
            };
            return items.Select(x => new TableRow("f" + x.Id, new TableCell[] {
                new(0, "name", x.Name, "tc-fill"),
                new(1, "size", x.SizeText, "tc-size"),
                new(2, "sender", x.Sender, "tc-sender"),
                new(3, "channel", x.Channel, "tc-chan")
            }.Where(c => ColVisible(c.Index)).ToArray())).ToArray();
        }
        var messages = _snapshot.Value.Messages.Where(m => !m.Recalled).ToArray();
        var total = Math.Max(1, messages.Length);
        var members = _snapshot.Value.Members.Select(m =>
        {
            var count = messages.Count(x => x.Sender.Id == m.Id);
            var chars = messages.Where(x => x.Sender.Id == m.Id).Sum(x => x.Text.Length);
            var role = MemberRole(m);
            return new TableMemberItem(m.Id, m.Name, role, count, chars, count * 100 / total, (m.Name + " " + role).ToLowerInvariant());
        }).Where(x => needle.Length == 0 || x.Search.Contains(needle));
        members = sort switch
        {
            "name" => asc ? members.OrderBy(x => x.Name, StringComparer.Ordinal) : members.OrderByDescending(x => x.Name, StringComparer.Ordinal),
            "chars" => asc ? members.OrderBy(x => x.Chars) : members.OrderByDescending(x => x.Chars),
            "count" or "share" => asc ? members.OrderBy(x => x.Count) : members.OrderByDescending(x => x.Count),
            _ => members.OrderByDescending(x => x.Count).ThenBy(x => x.Name, StringComparer.Ordinal)
        };
        return members.Select(x => new TableRow("u" + x.Id, new TableCell[] {
            new(0, "name", x.Name, "tc-fill"),
            new(1, "count", x.Count.ToString(CultureInfo.InvariantCulture), "tc-num"),
            new(2, "chars", x.Chars.ToString(CultureInfo.InvariantCulture), "tc-num"),
            new(3, "share", x.Share + "%", "tc-num")
        }.Where(c => ColVisible(c.Index)).ToArray())).ToArray();
    }

    public TableRow[] TablePageRows()
    {
        var rows = AllTableRows();
        var page = Math.Clamp(_tablePage.Value, 0, Math.Max(1, (rows.Length + _tablePageSize.Value - 1) / _tablePageSize.Value) - 1);
        return rows.Skip(page * _tablePageSize.Value).Take(_tablePageSize.Value).ToArray();
    }

    protected override void OnMount()
    {
        _lifetime = new();
        _pump = Root?.Clock?.Schedule(TimeSpan.FromMilliseconds(32), DrainUI);
        Root?.Host?.SetContentScale(1.0);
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
    void Attach() => _ = AttachAsync();
    void PublishNotice() => _ = PublishNoticeAsync();
    void ApplyAvatar() => _ = ApplyAvatarAsync();
    void ToggleEmoji()
    {
        var open = !_emojiOpen.Peek();
        _emojiOpen.Value = open;
        if (open) _vkOpen.Value = false;
    }
    void InsertEmoji(string emoji) { _draft.Value = _draft.Peek() + emoji; NoteTyping(); }

    void ToggleVk()
    {
        var open = !_vkOpen.Peek();
        _vkOpen.Value = open;
        if (open) { _emojiOpen.Value = false; _avatarOpen.Value = false; }
    }
    string VkKeyLabel(string key) => _vkShift.Peek() && key.Length == 1 && char.IsLetter(key[0]) ? key.ToUpperInvariant() : key;
    void VkKeyPress(string key)
    {
        var shifted = _vkShift.Peek();
        VkInsert(VkKeyLabel(key));
        if (shifted) _vkShift.Value = false;
    }
    void VkInsert(string text)
    {
        var draft = _draft.Peek();
        if (draft.Length + text.Length > 1000) { _notice.Value = "每条消息最多 1000 个字符。"; return; }
        _draft.Value = draft + text;
        NoteTyping();
    }
    void VkSpace() => VkInsert(" ");
    void VkBackspace()
    {
        var draft = _draft.Peek();
        if (draft.Length == 0) return;
        var info = new StringInfo(draft);
        var last = info.SubstringByTextElements(info.LengthInTextElements - 1);
        _draft.Value = draft[..^last.Length];
        NoteTyping();
    }
    void VkClear() => _draft.Value = "";
    void VkToggleShift() => _vkShift.Value = !_vkShift.Peek();
    void VkToggleSymbols()
    {
        _vkSymbols.Value = !_vkSymbols.Peek();
        _vkShift.Value = false;
    }
    void VkSend() => Send();
    void OnDraftChange(InputEvent _) => NoteTyping();
    void OnDraftKey(KeyEvent e)
    {
        if (e.IsComposing) return;
        NoteTyping();
        if (e.PhysicalKey == PhysicalKey.Escape || e.Key == "Escape") { CancelPanels(); return; }
        if (e.HasPrimaryModifier && (e.PhysicalKey == PhysicalKey.KeyF || e.Key == "f")) { OpenSearch(); return; }
        if (e.PhysicalKey is PhysicalKey.Enter or PhysicalKey.NumpadEnter || e.Key == "Enter")
        {
            if (e.Modifiers.HasFlag(KeyModifiers.Shift)) return;
            Send();
            Root?.RequestAfterLayout(() => { if (IsMounted && _draft.Peek().Trim().Length == 0) _draft.Value = ""; });
        }
    }
    void CancelPanels()
    {
        _emojiOpen.Value = false;
        _vkOpen.Value = false;
        _avatarOpen.Value = false;
        CloseSearch();
        CancelReply();
    }
    void OpenSearch() { _searchOpen.Value = true; _emojiOpen.Value = false; _vkOpen.Value = false; _avatarOpen.Value = false; }
    void CloseSearch()
    {
        _searchOpen.Value = false;
        _searchText.Value = "";
    }
    void Reply(Message item)
    {
        if (item.Recalled) return;
        var summary = StripFormat(item.Text).Replace("\n", " ").Trim();
        if (summary.Length == 0 && item.File is { } f) summary = "[文件] " + f.Name;
        if (summary.Length > 70) summary = summary[..70] + "…";
        _replyTo.Value = item.Id;
        _replyQuote.Value = $"{item.Sender.Name}：{summary}";
        _emojiOpen.Value = false;
    }
    void CancelReply() { _replyTo.Value = null; _replyQuote.Value = ""; }
    void CopyMessage(Message item) => _ = CopyMessageAsync(item);
    async Task CopyMessageAsync(Message item)
    {
        if (item.Recalled) return;
        var text = StripFormat(item.Text).Replace("\n", " ").Trim();
        if (item.File is { } f) text = (text.Length > 0 ? text + " " : "") + $"[{f.Name}]";
        if (text.Length == 0) return;
        try
        {
            var clipboard = Root?.Platform?.Clipboard;
            if (clipboard is not null && clipboard.IsSupported)
            {
                await clipboard.SetTextAsync(text).ConfigureAwait(false);
                OnUI(() => _notice.Value = "已复制消息内容。");
            }
            else OnUI(() => _notice.Value = "当前平台不支持剪贴板。");
        }
        catch { OnUI(() => _notice.Value = "复制失败，请重试。"); }
    }
    void NoteTyping()
    {
        if (_demo.Peek() || _mode.Peek() == 0 || _client is null || !_healthy.Peek()) return;
        var now = DateTimeOffset.UtcNow;
        if (now - _lastTypingSent < TimeSpan.FromSeconds(3)) return;
        _lastTypingSent = now;
        var client = _client;
        var cancellation = _poll?.Token ?? default;
        _ = Task.Run(async () => { try { await client.TypingAsync(cancellation).ConfigureAwait(false); } catch { } });
    }
    void OpenTab(string tab)
    {
        if (_layout.Peek() == "compact" && _rightOpen.Peek() && _rightTab.Peek() == tab) { _rightOpen.Value = false; return; }
        _rightTab.Value = tab;
        Root?.RequestAfterLayout(() => { if (IsMounted) _panelScroller.JumpTo(0, 0); });
        if (_layout.Peek() == "compact") _rightOpen.Value = true;
        else if (_layout.Peek() == "mobile") { _avatarOpen.Value = false; _emojiOpen.Value = false; _mobilePage.Value = "panel"; }
    }
    void ShowNotice() => OpenTab("notice");
    void ShowFiles() => OpenTab("files");
    void ShowTimeline() => OpenTab("timeline");
    void ShowStats() => OpenTab("stats");
    void ShowCharts() => OpenTab("charts");
    void ShowTables() => OpenTab("tables");
    void ShowMembers() => OpenTab("members");
    void CloseRight() => _rightOpen.Value = false;

    void PickTableSource(int index)
    {
        var next = index == 1 ? "messages" : index == 2 ? "files" : "members";
        if (_tableSource.Peek() == next) return;
        _tableSource.Value = next;
        _tableQuery.Value = "";
        _tableSort.Value = "default";
        _tableAsc.Value = false;
        _tablePage.Value = 0;
        _tableCols.Value = 15;
        _tableCopied.Value = false;
    }
    void OnTableQueryChange(InputEvent _) => _tablePage.Value = 0;
    void SortTable(int index)
    {
        var col = TableColumns().FirstOrDefault(c => c.Index == index);
        if (col is null) return;
        if (_tableSort.Peek() == col.Key) _tableAsc.Value = !_tableAsc.Peek();
        else
        {
            _tableSort.Value = col.Key;
            _tableAsc.Value = col.Key is "name" or "sender" or "channel" or "text";
        }
        _tablePage.Value = 0;
    }
    static string ColChipTitle(TableColumn col) => col.Locked ? "固定显示" : "显示或隐藏列";
    void ToggleCol(int index)
    {
        var col = TableColumns().FirstOrDefault(c => c.Index == index);
        if (col is null) return;
        if (col.Locked) { _notice.Value = "固定列用于展示主要内容，不能隐藏。"; return; }
        _tableCols.Value ^= 1 << index;
    }
    void TablePrev() => _tablePage.Value = Math.Max(0, TablePageIndex - 1);
    void TableNext() => _tablePage.Value = Math.Min(TablePageCount - 1, TablePageIndex + 1);
    void CyclePageSize() { _tablePageSize.Value = _tablePageSize.Peek() == 5 ? 10 : 5; _tablePage.Value = 0; }
    void ExportTable() => _ = ExportTableAsync();
    async Task ExportTableAsync()
    {
        var cols = TableColumns().Where(c => ColVisible(c.Index)).ToArray();
        var rows = AllTableRows();
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", cols.Select(c => Csv(c.Label))));
        foreach (var row in rows)
            sb.AppendLine(string.Join(",", row.Cells.Where(c => ColVisible(c.Index)).Select(c => Csv(c.Text))));
        try
        {
            var clipboard = Root?.Platform?.Clipboard;
            if (clipboard is not null && clipboard.IsSupported)
            {
                await clipboard.SetTextAsync(sb.ToString()).ConfigureAwait(false);
                OnUI(() => { _tableCopied.Value = true; _notice.Value = $"已复制 CSV（{rows.Length} 行 · {cols.Length} 列）。"; });
            }
            else OnUI(() => _notice.Value = "当前平台不支持剪贴板。");
        }
        catch { OnUI(() => _notice.Value = "导出失败，请重试。"); }
    }
    static string Csv(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";

    void UseDesktop() => SetLayout("desktop");
    void UseCompact() => SetLayout("compact");
    void UseMobile() => SetLayout("mobile");
    void SetLayout(string layout)
    {
        if (_layout.Peek() == layout) return;
        _layout.Value = layout;
        _rightOpen.Value = false;
        _avatarOpen.Value = false;
        _emojiOpen.Value = false;
        _vkOpen.Value = false;
        if (layout == "mobile")
        {
            if (_zoom.Peek() != 100) SetZoom(100);
            var page = _mobilePage.Peek();
            _mobilePage.Value = _mode.Peek() == 0 ? "chat" : page is "list" or "me" ? page : "chat";
        }
        ApplyWindowSize(layout);
    }
    void ApplyWindowSize(string layout)
    {
        try
        {
            var window = Root?.Host?.Window;
            if (window is null) return;
            var (w, h) = layout == "mobile" ? (430f, 820f) : layout == "compact" ? (940f, 760f) : (1280f, 830f);
            window.SetClientSize(new AwAUI.Size(w, h));
        }
        catch (Exception) { }
    }
    void MobileList() => MobileGo("list");
    void MobileChat() => MobileGo("chat");
    void MobilePanel() => MobileGo("panel");
    void MobileMe() => MobileGo("me");
    void MobileGo(string page)
    {
        _avatarOpen.Value = false;
        if (page != "chat") { _emojiOpen.Value = false; _vkOpen.Value = false; }
        _mobilePage.Value = page;
    }
    void FormatBold() => WrapFormat("**", "**", "加粗文字");
    void FormatItalic() => WrapFormat("*", "*", "斜体文字");
    void FormatCode() => WrapFormat("`", "`", "代码");
    void ClearAnnouncementDraft() => _announcementDraft.Value = "";
    void SaveAttachment(Message item, Attachment att) => SaveFile(new SharedFile(att.Id, att.Name, att.Size, att.Mime, item.Channel, item.Sender, item.Time, item.Id));

    void WrapFormat(string prefix, string suffix, string placeholder)
    {
        var draft = _draft.Peek();
        var inner = string.IsNullOrWhiteSpace(draft) ? placeholder : draft.Trim();
        _draft.Value = prefix + inner + suffix;
        NoteTyping();
        _emojiOpen.Value = false;
    }

    void ZoomBy(int delta) => SetZoom(_zoom.Peek() + delta);
    void ResetZoom() => SetZoom(100);
    void SetZoom(int value)
    {
        if (_layout.Peek() == "mobile" && value != 100) return;
        var next = Math.Clamp(value, 80, 140);
        if (next == _zoom.Peek()) return;
        _zoom.Value = next;
        Root?.Host?.SetContentScale(next / 100.0);
    }

    void OnWheel(WheelEvent e)
    {
        if ((e.Modifiers & KeyModifiers.Control) == 0 || e.DeltaY == 0) return;
        ZoomBy(e.DeltaY < 0 ? 10 : -10);
    }

    void OnPanelWheel(WheelEvent e)
    {
        if ((e.Modifiers & KeyModifiers.Control) != 0)
        {
            if (e.DeltaY != 0) ZoomBy(e.DeltaY < 0 ? 10 : -10);
            return;
        }
        if (e.DeltaY == 0) return;
        var next = Math.Clamp(_panelScroller.OffsetY - e.DeltaY, 0, Math.Max(0, _panelScroller.MaxOffset.Y));
        Root?.RequestAfterLayout(() => { if (IsMounted) _panelScroller.JumpTo(0, next); });
    }

    void OnPanelScroll(ScrollEvent e) { }

    void ToggleAvatar()
    {
        if (_avatarOpen.Peek()) { _avatarOpen.Value = false; return; }
        var me = _me.Peek();
        _avatarDraft.Value = me?.Avatar ?? _avatar.Peek();
        _avatarToneDraft.Value = me?.Tone ?? (_avatarTone.Peek() >= 0 ? _avatarTone.Peek() : 0);
        _avatarOpen.Value = true;
    }

    void PickAvatar(string emoji) => _avatarDraft.Value = _avatarDraft.Peek() == emoji ? "" : emoji;
    void PickTone(int tone) => _avatarToneDraft.Value = tone;

    async Task ApplyAvatarAsync()
    {
        var avatar = _avatarDraft.Peek();
        var tone = _avatarToneDraft.Peek();
        _avatar.Value = avatar;
        _avatarTone.Value = tone;
        _avatarOpen.Value = false;
        if (_demo.Peek())
        {
            var me = _me.Peek();
            if (me is null) return;
            var updated = me with { Avatar = avatar, Tone = tone };
            var view = _snapshot.Peek();
            Reactive.Batch(() =>
            {
                _me.Value = updated;
                _snapshot.Value = view with
                {
                    Members = view.Members.Select(m => m.Id == updated.Id ? updated : m).ToArray(),
                    Messages = view.Messages.Select(m => m.Sender.Id == updated.Id ? m with { Sender = updated } : m).ToArray(),
                    Files = (view.Files ?? []).Select(f => f.Sender.Id == updated.Id ? f with { Sender = updated } : f).ToArray()
                };
                _notice.Value = "头像已更新（演示模式仅本机生效）。";
            });
            return;
        }
        if (_mode.Peek() == 0 || _client is null) { _notice.Value = "头像已选好，加入房间后会一起带上。"; return; }
        var client = _client;
        var generation = _generation;
        try
        {
            var updated = await client.UpdateProfileAsync(avatar, tone).ConfigureAwait(false);
            OnUI(() =>
            {
                if (_generation != generation || !IsMounted) return;
                var view = _snapshot.Peek();
                Reactive.Batch(() =>
                {
                    _me.Value = updated;
                    _snapshot.Value = view with
                    {
                        Members = view.Members.Select(m => m.Id == updated.Id ? updated : m).ToArray(),
                        Messages = view.Messages.Select(m => m.Sender.Id == updated.Id ? m with { Sender = updated } : m).ToArray(),
                        Files = (view.Files ?? []).Select(f => f.Sender.Id == updated.Id ? f with { Sender = updated } : f).ToArray()
                    };
                    _notice.Value = "头像已更新。";
                });
            });
        }
        catch (Exception error)
        {
            OnUI(() => { if (_generation == generation && IsMounted) _notice.Value = error is RoomSessionExpired ? "会话已过期，请重新加入。" : error is RoomException ? error.Message : "头像更新失败，请稍后再试。"; });
        }
    }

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
            var avatar = _avatar.Peek();
            var tone = _avatarTone.Peek() >= 0 ? _avatarTone.Peek() : (int?)null;
            client = await RoomClient.ConnectAsync(target!, nickname, lifetime, avatar, tone).ConfigureAwait(false);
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
                    _avatar.Value = connected.Me.Avatar;
                    _avatarTone.Value = connected.Me.Tone;
                    _addresses.Value = addresses;
                    _invite.Value = addresses[0];
                    _seen.Value = RoomHost.Channels.Select(c => LastMessage(start, c.Id)).ToArray();
                    _snapshot.Value = start;
                    _announcementDraft.Value = start.Notice?.Text ?? "";
                    _rightTab.Value = "notice";
                    _emojiOpen.Value = false;
                    _avatarOpen.Value = false;
                    _rightOpen.Value = false;
                    if (_layout.Peek() == "mobile") _mobilePage.Value = "chat";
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
        var replyTo = _replyTo.Peek();
        var replyQuote = replyTo is not null ? _replyQuote.Peek() : null;
        if (_demo.Peek())
        {
            var view = _snapshot.Peek();
            var targetId = view.Messages.Select(m => m.Id).DefaultIfEmpty().Max() + 1;
            Apply(view with { Revision = view.Revision + 1, Messages = [.. view.Messages, new(targetId, ch, _me.Peek()!, draft, DateTimeOffset.Now, null, false, replyTo, replyQuote)] });
            _notice.Value = "";
            _draft.Value = "";
            _drafts[ch] = "";
            _emojiOpen.Value = false;
            CancelReply();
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
            var sent = await client.SendAsync(ch, draft, replyTo, cancellation).ConfigureAwait(false);
            OnUI(() =>
            {
                if (_generation != generation || !IsMounted) return;
                _sending.Value = false;
                if (_draft.Peek() == original) { _draft.Value = ""; _drafts[ch] = ""; }
                CancelReply();
                var current = _snapshot.Peek();
                if (!current.Messages.Any(m => m.Id == sent.Id)) Apply(current with { Revision = current.Revision + 1, Messages = [.. current.Messages, sent] });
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

    async Task AttachAsync()
    {
        if (_uploading.Peek() || _mode.Peek() == 0) return;
        var provider = Root?.Platform?.Files;
        if (provider is null || !provider.IsSupported) { _notice.Value = "当前平台不支持选择文件。"; return; }
        var lifetime = _lifetime?.Token ?? default;
        PickerResult<IReadOnlyList<StorageFile>> picked;
        try { picked = await provider.PickFilesAsync(new FilePickerOptions { Title = "选择要分享的文件", AllowMultiple = false }, lifetime).ConfigureAwait(false); }
        catch (Exception error) when (error is OperationCanceledException or IOException) { return; }
        if (!picked.IsOk || picked.Value is null || picked.Value.Count == 0) return;
        var file = picked.Value[0];
        byte[] data;
        try
        {
            await using var stream = await file.OpenReadAsync().ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, lifetime).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > RoomHost.MaxFileBytes) { OnUI(() => { if (IsMounted) _notice.Value = "单个附件最大 1.2 MB。"; }); return; }
                buffer.Write(chunk, 0, read);
            }
            data = buffer.ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException) { OnUI(() => { if (IsMounted) _notice.Value = "读取文件失败，请重试。"; }); return; }
        if (data.Length == 0) { OnUI(() => { if (IsMounted) _notice.Value = "不能发送空文件。"; }); return; }
        var name = file.Name;
        var mime = GuessMime(name);
        var caption = _draft.Peek().Trim();
        var ch = _channel.Peek();
        if (_demo.Peek())
        {
            OnUI(() =>
            {
                if (!IsMounted || !_demo.Peek()) return;
                var view = _snapshot.Peek();
                var id = "f" + Guid.NewGuid().ToString("N")[..10];
                var att = new Attachment(id, name, data.Length, mime);
                var msg = new Message(view.Messages.Select(m => m.Id).DefaultIfEmpty().Max() + 1, ch, _me.Peek()!, caption, DateTimeOffset.Now, att);
                var info = new SharedFile(id, name, data.Length, mime, ch, _me.Peek()!, msg.Time, msg.Id);
                _demoFiles[id] = (name, mime, data);
                Reactive.Batch(() =>
                {
                    _snapshot.Value = view with { Revision = view.Revision + 1, Messages = [.. view.Messages, msg], Files = [.. (view.Files ?? []), info] };
                    _draft.Value = "";
                    _emojiOpen.Value = false;
                    _notice.Value = "已添加到演示文件库。";
                    _rightTab.Value = "files";
                });
                FollowBottom();
            });
            return;
        }
        var client = _client;
        if (client is null) return;
        if (!_healthy.Peek()) { _notice.Value = "尚未恢复连接，无法发送附件。"; return; }
        var generation = _generation;
        _uploading.Value = true;
        _notice.Value = "";
        try
        {
            var sent = await client.SendFileAsync(ch, name, mime, data, caption, lifetime).ConfigureAwait(false);
            OnUI(() =>
            {
                if (_generation != generation || !IsMounted) return;
                _uploading.Value = false;
                if (_draft.Peek().Trim() == caption) _draft.Value = "";
                var current = _snapshot.Peek();
                if (!current.Messages.Any(m => m.Id == sent.Id) && sent.File is { } att)
                {
                    var info = new SharedFile(att.Id, att.Name, att.Size, att.Mime, ch, sent.Sender, sent.Time, sent.Id);
                    Apply(current with { Revision = current.Revision + 1, Messages = [.. current.Messages, sent], Files = [.. (current.Files ?? []), info] });
                }
                if (_channel.Peek() == ch) FollowBottom();
                _notice.Value = "附件已发布到文件库。";
            });
        }
        catch (Exception error)
        {
            OnUI(() =>
            {
                if (_generation != generation || !IsMounted) return;
                _uploading.Value = false;
                _notice.Value = error is RoomSessionExpired ? "会话已经过期，请重新加入。" : error is RoomException ? error.Message : "附件发送失败，请检查连接后重试。";
            });
        }
    }

    void SaveFile(SharedFile file) => _ = SaveFileAsync(file);

    async Task SaveFileAsync(SharedFile file)
    {
        if (_savingId.Peek().Length > 0) return;
        var provider = Root?.Platform?.Files;
        if (provider is null || !provider.IsSupported) { _notice.Value = "当前平台不支持保存文件。"; return; }
        var lifetime = _lifetime?.Token ?? default;
        _savingId.Value = file.Id;
        try
        {
            byte[] data;
            if (_demo.Peek())
            {
                if (!_demoFiles.TryGetValue(file.Id, out var stored)) { _notice.Value = "演示文件已不在缓存中。"; return; }
                data = stored.Data;
            }
            else
            {
                var client = _client;
                if (client is null) return;
                data = await client.DownloadFileAsync(file.Id, lifetime).ConfigureAwait(false);
            }
            var pick = await provider.PickSaveFileAsync(new FilePickerOptions { Title = "保存文件", SuggestedFileName = file.Name }, lifetime).ConfigureAwait(false);
            if (!pick.IsOk || pick.Value is null) return;
            await using (var stream = await pick.Value.OpenWriteAsync().ConfigureAwait(false))
                await stream.WriteAsync(data, lifetime).ConfigureAwait(false);
            OnUI(() => { if (IsMounted) _notice.Value = $"已保存：{file.Name}"; });
        }
        catch (RoomSessionExpired) { OnUI(() => { if (IsMounted) _notice.Value = "会话已过期，请重新加入后再保存。"; }); }
        catch (Exception error) { OnUI(() => { if (IsMounted) _notice.Value = error is RoomException ? error.Message : "保存失败，请重试。"; }); }
        finally { OnUI(() => { if (IsMounted) _savingId.Value = ""; }); }
    }

    void Recall(Message message) => _ = RecallAsync(message);

    async Task RecallAsync(Message message)
    {
        if (message.Recalled || message.Sender.Id != _me.Peek()?.Id) return;
        if (_demo.Peek())
        {
            var view = _snapshot.Peek();
            var updated = message with { Recalled = true, Text = "", File = null };
            if (message.File is { } removed) _demoFiles.Remove(removed.Id);
            Reactive.Batch(() =>
            {
                _snapshot.Value = view with
                {
                    Revision = view.Revision + 1,
                    Messages = view.Messages.Select(m => m.Id == message.Id ? updated : m).ToArray(),
                    Files = (view.Files ?? []).Where(f => f.MessageId != message.Id).ToArray()
                };
                _notice.Value = "已撤回一条消息。";
            });
            return;
        }
        var client = _client;
        if (client is null) return;
        var generation = _generation;
        var lifetime = _lifetime?.Token ?? default;
        try
        {
            var updated = await client.RecallAsync(message.Id, lifetime).ConfigureAwait(false);
            OnUI(() =>
            {
                if (_generation != generation || !IsMounted) return;
                var view = _snapshot.Peek();
                Reactive.Batch(() =>
                {
                    _snapshot.Value = view with
                    {
                        Revision = view.Revision + 1,
                        Messages = view.Messages.Select(m => m.Id == updated.Id ? updated : m).ToArray(),
                        Files = (view.Files ?? []).Where(f => f.MessageId != updated.Id).ToArray()
                    };
                    _notice.Value = "已撤回一条消息。";
                });
            });
        }
        catch (Exception error)
        {
            OnUI(() => { if (_generation == generation && IsMounted) _notice.Value = error is RoomSessionExpired ? "会话已经过期，请重新加入。" : error is RoomException ? error.Message : "撤回失败，请稍后再试。"; });
        }
    }

    async Task PublishNoticeAsync()
    {
        if (!CanPublish) { _notice.Value = "只有房主可以发布或修改公告。"; return; }
        if (_announcing.Peek()) return;
        var text = _announcementDraft.Peek().Trim();
        if (text.Length > 500) { _notice.Value = "公告最多 500 个字符。"; return; }
        if (_demo.Peek())
        {
            var me = _me.Peek()!;
            var view = _snapshot.Peek();
            var notice = text.Length == 0 ? null : new Announcement(text, me.Name, DateTimeOffset.Now);
            Reactive.Batch(() =>
            {
                _snapshot.Value = view with { Revision = view.Revision + 1, Notice = notice };
                _notice.Value = notice is null ? "公告已清除。" : "公告已发布。";
            });
            return;
        }
        var client = _client;
        if (client is null) return;
        var generation = _generation;
        var lifetime = _lifetime?.Token ?? default;
        _announcing.Value = true;
        try
        {
            var result = await client.SetAnnouncementAsync(text, lifetime).ConfigureAwait(false);
            OnUI(() =>
            {
                if (_generation != generation || !IsMounted) return;
                _announcing.Value = false;
                var view = _snapshot.Peek();
                Reactive.Batch(() =>
                {
                    _snapshot.Value = view with { Revision = result.Revision, Notice = result.Notice };
                    _notice.Value = result.Notice is null ? "公告已清除。" : "公告已发布。";
                });
            });
        }
        catch (Exception error)
        {
            OnUI(() =>
            {
                if (_generation != generation || !IsMounted) return;
                _announcing.Value = false;
                _notice.Value = error is RoomSessionExpired ? "会话已经过期，请重新加入。" : error is RoomException ? error.Message : "公告发布失败，请稍后再试。";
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
        var follow = _atBottom.Peek() || _scroller.MaxOffset.Y - _scroller.OffsetY < 45;
        var typing = snapshot.Typing ?? [];
        var typingText = typing.Length == 0 ? "" : string.Join("、", typing.Take(3)) + (typing.Length > 3 ? " 等人" : "") + " 正在输入…";
        Reactive.Batch(() =>
        {
            _snapshot.Value = snapshot;
            MarkSeen(channel, latest);
            _typingText.Value = typingText;
        });
        if (follow && prior != latest) FollowBottom();
        else if (prior != latest)
        {
            var incoming = snapshot.Messages.Count(m => m.Channel == channel && m.Id > prior && m.Sender.Id != _me.Value?.Id);
            if (incoming > 0) _newBelow.Value = _newBelow.Peek() + incoming;
        }
    }

    void Select(string channel)
    {
        _drafts[_channel.Peek()] = _draft.Peek();
        var restored = _drafts.GetValueOrDefault(channel, "");
        Reactive.Batch(() =>
        {
            _channel.Value = channel;
            _draft.Value = restored;
            MarkSeen(channel, LastMessage(_snapshot.Peek(), channel));
            _newBelow.Value = 0;
            _searchOpen.Value = false;
            _searchText.Value = "";
            CancelReply();
            if (_layout.Peek() == "compact") _rightOpen.Value = false;
            if (_layout.Peek() == "mobile") { _mobilePage.Value = "chat"; _avatarOpen.Value = false; _emojiOpen.Value = false; }
        });
        FollowBottom();
    }

    void FollowBottom()
    {
        _atBottom.Value = true;
        _newBelow.Value = 0;
        Root?.RequestAfterLayout(() => { if (IsMounted) _scroller.JumpTo(0, _scroller.MaxOffset.Y); });
    }
    void JumpLatest() => FollowBottom();
    void OnTranscriptScroll(ScrollEvent e)
    {
        var atBottom = (e.Controller?.MaxOffset.Y ?? 0) - e.Offset.Y < 45;
        if (atBottom != _atBottom.Peek()) _atBottom.Value = atBottom;
        if (atBottom && _newBelow.Peek() > 0) _newBelow.Value = 0;
    }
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
    int Unread(string channel) => channel == _channel.Value ? 0 : _snapshot.Value.Messages.Count(m => m.Channel == channel && !m.Recalled && m.Id > _seen.Value[ChannelNumber(channel)] && m.Sender.Id != _me.Value?.Id);
    string MessageAlignment(Message item) => item.Sender.Id == _me.Value?.Id ? "mine" : "";
    string MessageTone(Message item) => item.Sender.Id == _me.Value?.Id ? "own-bubble" : "";
    bool CanRecall(Message item) => !item.Recalled && item.Sender.Id == _me.Value?.Id;
    string RecallLabel(Message item) => item.Sender.Id == _me.Value?.Id ? "你撤回了一条消息" : $"{item.Sender.Name} 撤回了一条消息";
    string MemberRole(Member member) => member.Id == _me.Value?.Id ? "你 · THIS DEVICE" : member.Id == _host?.OwnerId ? "房主" : "同网成员";
    static string Tone(int tone) => $"tone-{tone}";
    static string ChannelTone(string channel) => channel == "general" ? "tile-mint" : channel == "project" ? "tile-lilac" : "tile-butter";
    static string Initial(string name) => name.Length > 0 ? StringInfo.GetNextTextElement(name) : "?";
    static string AvatarText(Member member) => member.Avatar.Length > 0 ? member.Avatar : Initial(member.Name);
    static string AvatarClass(Member member) => member.Avatar.Length > 0 ? "avatar-emoji" : "avatar-letter";
    static string ChannelName(string id) => RoomHost.Channels.FirstOrDefault(c => c.Id == id)?.Name ?? id;

    public static string FormatSize(long bytes) => bytes < 1024 ? $"{bytes} B" : bytes < 1048576 ? $"{bytes / 1024.0:0.#} KB" : $"{bytes / 1048576.0:0.##} MB";

    static string GuessMime(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".svg" => "image/svg+xml",
        ".txt" or ".md" or ".log" => "text/plain",
        ".csv" => "text/csv",
        ".json" => "application/json",
        ".pdf" => "application/pdf",
        ".zip" => "application/zip",
        ".mp3" => "audio/mpeg",
        ".mp4" => "video/mp4",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        _ => "application/octet-stream"
    };

    public static string FileExt(string name, string mime)
    {
        var ext = Path.GetExtension(name).TrimStart('.');
        if (ext.Length is > 0 and <= 4) return ext.ToUpperInvariant();
        return mime.StartsWith("image/") ? "IMG" : mime.StartsWith("audio/") ? "AUD" : mime.StartsWith("video/") ? "VID" : "FILE";
    }

    public static string FileTone(string mime) => mime.StartsWith("image/") ? "ft-pink" : mime.StartsWith("audio/") || mime.StartsWith("video/") ? "ft-gold" : mime.StartsWith("text/") || mime.Contains("pdf") || mime.Contains("word") || mime.Contains("sheet") ? "ft-blue" : "ft-mint";

    public static List<FormatLine> FormatLines(string text)
    {
        var lines = new List<FormatLine>();
        var lineIndex = 0;
        foreach (var raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var runs = new List<TextRun>();
            var plain = new StringBuilder();
            void Flush() { if (plain.Length > 0) { runs.Add(new TextRun(plain.ToString(), "plain", runs.Count)); plain.Clear(); } }
            var i = 0;
            while (i < raw.Length)
            {
                if (i + 1 < raw.Length && raw[i] == '*' && raw[i + 1] == '*')
                {
                    var end = raw.IndexOf("**", i + 2, StringComparison.Ordinal);
                    if (end > i + 2) { Flush(); runs.Add(new TextRun(raw[(i + 2)..end], "bold", runs.Count)); i = end + 2; continue; }
                }
                if (raw[i] == '`')
                {
                    var end = raw.IndexOf('`', i + 1);
                    if (end > i + 1) { Flush(); runs.Add(new TextRun(raw[(i + 1)..end], "code", runs.Count)); i = end + 1; continue; }
                }
                if (raw[i] == '*')
                {
                    var end = raw.IndexOf('*', i + 1);
                    if (end > i + 1) { Flush(); runs.Add(new TextRun(raw[(i + 1)..end], "italic", runs.Count)); i = end + 1; continue; }
                }
                plain.Append(raw[i]);
                i++;
            }
            Flush();
            if (runs.Count == 0) runs.Add(new TextRun(" ", "plain", 0));
            lines.Add(new FormatLine($"l{lineIndex++}", runs.ToArray()));
        }
        return lines;
    }

    string ChannelPreview(string channel)
    {
        var messages = _snapshot.Value.Messages.Where(m => m.Channel == channel).ToArray();
        if (messages.Length == 0) return RoomHost.Channels.First(c => c.Id == channel).Note;
        var last = messages[^1];
        if (last.Recalled) return "撤回了一条消息";
        var text = last.Text.Length > 0 ? StripFormat(last.Text) : "";
        if (last.File is { } file) text = text.Length > 0 ? $"[文件] {file.Name} · {text}" : $"[文件] {file.Name}";
        text = text.Replace("\n", " ").Trim();
        return text.Length > 26 ? text[..26] + "…" : text;
    }

    static string StripFormat(string text) => text.Replace("**", "").Replace("`", "").Replace("*", "");

    string ChannelTime(string channel)
    {
        var messages = _snapshot.Value.Messages.Where(m => m.Channel == channel).ToArray();
        if (messages.Length == 0) return "";
        var time = messages[^1].Time.ToLocalTime();
        var today = (_demo.Value ? DemoTime : DateTimeOffset.Now).ToLocalTime().Date;
        if (time.Date == today) return time.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (time.Date == today.AddDays(-1)) return "昨天";
        return time.ToString("MM/dd", CultureInfo.InvariantCulture);
    }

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
        _demoFiles.Clear();
        Reactive.Batch(() =>
        {
            _mode.Value = 0;
            if (_demo.Peek()) _draft.Value = "";
            _demo.Value = false;
            _healthy.Value = false;
            _busy.Value = false;
            _sending.Value = false;
            _copied.Value = false;
            _uploading.Value = false;
            _announcing.Value = false;
            _savingId.Value = "";
            _emojiOpen.Value = false;
            _vkOpen.Value = false;
            _vkShift.Value = false;
            _vkSymbols.Value = false;
            _avatarOpen.Value = false;
            _drafts.Clear();
            _searchOpen.Value = false;
            _searchText.Value = "";
            _typingText.Value = "";
            _newBelow.Value = 0;
            _atBottom.Value = true;
            CancelReply();
            _rightTab.Value = "notice";
            _rightOpen.Value = false;
            _tableSource.Value = "members";
            _tableQuery.Value = "";
            _tableSort.Value = "default";
            _tableAsc.Value = false;
            _tablePage.Value = 0;
            _tablePageSize.Value = 5;
            _tableCols.Value = 15;
            _tableCopied.Value = false;
            _channel.Value = "general";
            if (_layout.Peek() == "mobile") _mobilePage.Value = "chat";
            _announcementDraft.Value = "";
            _avatarTone.Value = -1;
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
        var lin = new Member("demo-lin", "林间", 0, "🦊");
        var you = new Member("demo-you", "顾北", 1, "🐼");
        var qiao = new Member("demo-qiao", "小乔", 2, "🐰");
        var bo = new Member("demo-bo", "阿泊", 3, "🦉");
        var checklist = Encoding.UTF8.GetBytes("交互走查清单\n1. 入口按钮按压反馈\n2. 频道切换过渡\n3. 消息撤回确认\n4. 文件保存流程\n");
        var minutes = Encoding.UTF8.GetBytes("# 周会纪要\n\n- 本周完成局域网联调\n- 文件库与公告面板进入测试\n- 周五前整理发布清单\n");
        var map = Encoding.UTF8.GetBytes("场地平面图（文字版）\n二楼工作室：靠窗长桌 6 人\n茶水间：咖啡机旁\n");
        _demoFiles["demo-f1"] = ("交互走查清单.txt", "text/plain", checklist);
        _demoFiles["demo-f2"] = ("周会纪要.md", "text/plain", minutes);
        _demoFiles["demo-f3"] = ("场地平面图.txt", "text/plain", map);
        var notice = new Announcement("今晚 8 点在二楼工作室同步本周进度，记得带上你的演示稿。", "林间", DemoTime.AddMinutes(-12));
        var files = new[]
        {
            new SharedFile("demo-f1", "交互走查清单.txt", checklist.Length, "text/plain", "project", bo, DemoTime.AddMinutes(-3), 4),
            new SharedFile("demo-f2", "周会纪要.md", minutes.Length, "text/plain", "project", qiao, DemoTime.AddMinutes(-1), 6),
            new SharedFile("demo-f3", "场地平面图.txt", map.Length, "text/plain", "random", lin, DemoTime.AddDays(-1), 0)
        };
        var demo = new Snapshot(1, [lin, you, qiao, bo], [
            new(0, "random", lin, "昨天的场地平面图，方便大家找路。", DemoTime.AddDays(-1), new Attachment("demo-f3", "场地平面图.txt", map.Length, "text/plain")),
            new(1, "general", lin, "大家好，二楼工作室的局域网房间开好了。", DemoTime.AddMinutes(-7)),
            new(2, "general", qiao, "收到！不用再切账号，方便多了。", DemoTime.AddMinutes(-6)),
            new(3, "general", you, "我也进来了。等会儿在 **项目协作** 同步一下进度。", DemoTime.AddMinutes(-4)),
            new(4, "project", bo, "我刚把第一版交互过了一遍，附件是 `走查清单`。", DemoTime.AddMinutes(-3), new Attachment("demo-f1", "交互走查清单.txt", checklist.Length, "text/plain")),
            new(5, "general", bo, "好，我先把今天的讨论提纲准备好。", DemoTime.AddMinutes(-1)),
            new(6, "project", qiao, "我把上午的 *会议纪要* 整理好了，已放进文件库。", DemoTime, new Attachment("demo-f2", "周会纪要.md", minutes.Length, "text/plain")),
            new(7, "random", lin, "茶水间多了一罐咖啡豆，欢迎来喝。", DemoTime)
        ], notice, files);
        Reactive.Batch(() =>
        {
            _demo.Value = true;
            _mode.Value = 2;
            _healthy.Value = true;
            _notice.Value = "";
            _snapshot.Value = demo;
            _seen.Value = [5, 0, 0];
            _me.Value = you;
            _avatar.Value = you.Avatar;
            _avatarTone.Value = you.Tone;
            _announcementDraft.Value = notice.Text;
            _rightTab.Value = "notice";
            _emojiOpen.Value = false;
            _avatarOpen.Value = false;
            _copied.Value = false;
        });
    }
}
