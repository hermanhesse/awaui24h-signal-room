using System.Text;
using System.Net;
using SignalRoom.Core;

static void Ensure(bool pass, string scenario)
{
    if (!pass) throw new InvalidOperationException(scenario);
    Console.WriteLine($"PASS  {scenario}");
}

static async Task Expect<T>(Func<Task> action, string scenario) where T : Exception
{
    try { await action(); }
    catch (T) { Ensure(true, scenario); return; }
    throw new InvalidOperationException(scenario);
}

await using var host = await RoomHost.StartAsync(0);
var target = host.LanInvites().FirstOrDefault() ?? host.LocalInvite;
var invite = Invite.Parse(target.ToString());
Ensure(invite == target, $"invite round-trips on {(target == host.LocalInvite ? "loopback" : "private network interface")}");
await Expect<RoomException>(() => Task.FromResult(Invite.Parse("signal://8.8.8.8:42816/ABC234")), "public address rejected");
await Expect<RoomException>(() => RoomClient.ConnectAsync(new Invite(target.Address, "X" + target.Code), "访客"), "invalid room code rejected");
using var alice = await RoomClient.ConnectAsync(host.LocalInvite, "小岚");
using var bob = await RoomClient.ConnectAsync(invite, "阿树");
await Expect<RoomException>(() => RoomClient.ConnectAsync(invite, "小岚"), "duplicate nickname rejected");
var initial = (await alice.ReadAsync())!;
Ensure(initial.Members.Length == 2 && initial.Messages.Length == 0, "two real clients see presence and clean history");
Ensure(await bob.ReadAsync(initial.Revision) is null, "unchanged snapshot uses HTTP 204");
var sent = await alice.SendAsync("general", "你好，同一个局域网！");
var received = (await bob.ReadAsync(initial.Revision))!;
Ensure(received.Messages.Single() == sent && sent.Sender == alice.Me, "Chinese message and sender arrive on second client");
var reply = await bob.SendAsync("project", "收到，我在项目频道。\n第二行也能保留。");
Ensure((await alice.ReadAsync(received.Revision))!.Messages.Any(m => m == reply && m.Channel == "project" && m.Text.Contains('\n')), "reply arrives with channel and multiline text intact");
await Expect<RoomException>(() => alice.SendAsync("general", "  "), "empty messages rejected");
await Expect<RoomException>(() => alice.SendAsync("other", "hello"), "unknown channel rejected");
await Expect<RoomException>(() => alice.SendAsync("general", new string('x', 1001)), "oversized messages rejected");
using var anonymous = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = target.Address };
using var denied = await anonymous.GetAsync("v1/snapshot");
Ensure(denied.StatusCode == HttpStatusCode.Unauthorized, "history cannot be read without room session");
await bob.LeaveAsync();
Ensure((await alice.ReadAsync())!.Members.Length == 1, "peer departure removes presence");
await Expect<RoomSessionExpired>(() => bob.ReadAsync(), "revoked session cannot read history");
using var rejoined = await RoomClient.ConnectAsync(invite, "阿树");
Ensure((await rejoined.ReadAsync())!.Messages.Length == 2, "rejoined client sees retained room history");
await using var separate = await RoomHost.StartAsync(0, loopbackOnly: true);
using var fresh = await RoomClient.ConnectAsync(separate.LocalInvite, "新访客");
Ensure((await fresh.ReadAsync())!.Messages.Length == 0, "room history is isolated and never loaded from disk");

using var carol = await RoomClient.ConnectAsync(invite, "小满", default, "🦊", 3);
Ensure(carol.Me.Avatar == "🦊" && carol.Me.Tone == 3, "join accepts avatar and tone");
Ensure((await alice.ReadAsync())!.Members.Any(m => m.Id == carol.Me.Id && m.Avatar == "🦊"), "members expose chosen avatar");

var updatedProfile = await alice.UpdateProfileAsync("🐼", 2);
Ensure(updatedProfile.Avatar == "🐼" && updatedProfile.Tone == 2 && updatedProfile.Id == alice.Me.Id, "profile update returns changed member");
var afterProfile = (await rejoined.ReadAsync())!;
Ensure(afterProfile.Members.Single(m => m.Id == alice.Me.Id).Avatar == "🐼", "avatar update propagates to member list");
Ensure(afterProfile.Messages.Where(m => m.Sender.Id == alice.Me.Id).All(m => m.Sender.Avatar == "🐼"), "avatar update propagates to existing messages");

await Expect<RoomException>(() => carol.SetAnnouncementAsync("访客公告"), "non-owner cannot publish announcement");
var notice = await alice.SetAnnouncementAsync("今晚 8 点同步进度。");
Ensure(notice.Notice is { Text: "今晚 8 点同步进度。", Author: "小岚" }, "owner publishes announcement");
Ensure((await rejoined.ReadAsync())!.Notice?.Text == "今晚 8 点同步进度。", "announcement arrives in snapshot");
Ensure((await alice.SetAnnouncementAsync("   ")).Notice is null, "empty announcement clears notice");
await alice.SetAnnouncementAsync("文件与公告测试");

var payload = Encoding.UTF8.GetBytes("近场文件库测试\nline2");
var fileMessage = await carol.SendFileAsync("project", "计划.txt", "text/plain", payload, "第一版计划");
var withFile = (await alice.ReadAsync())!;
var storedMessage = withFile.Messages.Single(m => m.Id == fileMessage.Id);
Ensure(storedMessage.File is { Name: "计划.txt" } && storedMessage.File.Size == payload.Length && storedMessage.Text == "第一版计划", "file message carries attachment metadata and caption");
Ensure(withFile.Files is { Length: 1 } && withFile.Files[0].Id == fileMessage.File!.Id && withFile.Files[0].Sender.Name == "小满", "shared file appears in library");
var downloaded = await alice.DownloadFileAsync(fileMessage.File!.Id);
Ensure(downloaded.SequenceEqual(payload), "authenticated peer downloads identical bytes");
using (var anonymousFile = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = target.Address })
{
    using var deniedFile = await anonymousFile.GetAsync($"v1/file/{fileMessage.File!.Id}");
    Ensure(deniedFile.StatusCode == HttpStatusCode.Unauthorized, "file download requires room session");
}
await Expect<RoomException>(() => carol.SendFileAsync("project", "../evil.txt", "text/plain", payload), "path-like file name rejected");
await Expect<RoomException>(() => carol.SendFileAsync("project", "big.bin", "application/octet-stream", new byte[RoomHost.MaxFileBytes + 1]), "oversized attachment rejected");
await Expect<RoomException>(() => alice.RecallAsync(fileMessage.Id), "cannot recall another member's message");
var recalledFile = await carol.RecallAsync(fileMessage.Id);
Ensure(recalledFile.Recalled && recalledFile.Text.Length == 0 && recalledFile.File is null, "sender recalls file message");
var afterRecall = (await alice.ReadAsync())!;
Ensure(afterRecall.Messages.Single(m => m.Id == fileMessage.Id).Recalled && (afterRecall.Files ?? []).Length == 0, "recalled file is removed from library");
await Expect<RoomException>(() => carol.RecallAsync(fileMessage.Id), "recalled message cannot be recalled twice");
var textMessage = await carol.SendAsync("general", "这条会被撤回");
var recalledText = await carol.RecallAsync(textMessage.Id);
Ensure(recalledText.Recalled && (await alice.ReadAsync())!.Messages.Single(m => m.Id == textMessage.Id).Recalled, "text message recall propagates");

await Task.Delay(260);
var quoted = await carol.SendAsync("general", "我引用你刚才那句", sent.Id);
var quoteView = (await alice.ReadAsync())!;
var storedQuote = quoteView.Messages.Single(m => m.Id == quoted.Id);
Ensure(quoted.ReplyTo == sent.Id && storedQuote.ReplyTo == sent.Id && storedQuote.ReplyQuote is { Length: > 0 } && storedQuote.ReplyQuote.StartsWith("小岚："), "reply-to carries original message and quote");
await carol.RecallAsync(quoted.Id);
await Task.Delay(260);
var quotingRecalled = await carol.SendAsync("general", "引用已撤回的消息", quoted.Id);
Ensure(quotingRecalled.ReplyTo == quoted.Id && quotingRecalled.ReplyQuote is null, "replying to a recalled message drops the quote");
await carol.TypingAsync();
var typingView = (await alice.ReadAsync())!;
Ensure(typingView.Typing is { } typing && typing.Contains("小满") && !typing.Contains("小岚"), "typing indicator reaches peers and excludes self");
