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
