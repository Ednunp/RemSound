using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using RemSound.Core;
using RemSound.Receiver;
using RemSound.Sender;

namespace RemSound.App;

/// <summary>
/// Several people on one relay. Ed, 2026-09-18, after GitHub issue #29: a relay carried one pair, and a third person
/// heard nothing and was heard by no one. Now everyone on one password is a group, each heard as themselves; another
/// password is another group; and a phone or older app still pairs, with one member of the group. These steps run the
/// Windows side on its own, then everything together against the real relay. The relay's own rules are pinned by
/// server/test_relay.py.
/// </summary>
internal static partial class SelfTest
{
    /// <summary>
    /// RELAY GROUP FRAMING, MEMBER ADDRESSES AND THE MEMBER LIST.
    ///
    /// <para>No network: the relay group client on its own, fed what a relay sends. Until a relay confirms a group,
    /// packets go exactly as before. In a group, a packet to the relay goes with our id after the header; a heartbeat
    /// also goes in ordinary form, to claim the pair slot beside a waiting phone; an address check is echoed exactly as
    /// it came. A member's packet comes back in ordinary form, credited to an address of their own that stays the same
    /// for the same person. A packet for a member goes to their relay, never to their reserved address.</para>
    /// </summary>
    private static string? AuditRelayGroupFramingAndMembers()
    {
        var relay = new IPEndPoint(IPAddress.Parse("203.0.113.7"), RemPacket.DefaultPort);
        var (_, fingerprint) = RemSoundCrypto.ForPlainPassword("relay-group-framing");
        var sent = new List<(byte[] Data, IPEndPoint To)>();
        void Capture(ReadOnlySpan<byte> data, IPEndPoint to) { lock (sent) sent.Add((data.ToArray(), to)); }
        var me = new RelayGroupClient(Guid.NewGuid());
        me.SetIdentity("Me", fingerprint);
        me.Start((data, length, to) => { Capture(data.AsSpan(0, length), to); return true; });
        try
        {
            var audio = PlainPacket(RemPacketType.Audio, 7, [1, 2, 3, 4, 5]);
            Check(!me.TryRoute(audio, relay, Capture) && sent.Count == 0,
                "nothing is said to a relay until the user connects to one: a relay is somewhere you go, not a peer that finds you");

            me.Connect(relay);
            Check(!me.TryRoute(audio, relay, Capture),
                "until a relay confirms a group, a packet to it must go exactly as it always has (pairs are untouched)");
            (byte[] Data, IPEndPoint To) LastHello() => sent.LastOrDefault(s => s.To.Equals(relay) && s.Data.Length > 5
                && s.Data[4] == RelayGroupClient.GroupVersion && s.Data[5] == RelayGroupClient.TypeHello);
            var hello = LastHello();
            Check(hello.Data is not null, "connecting to a relay must say hello at once, to join the group for our password");
            var tickCountAt = RelayGroupClient.GroupHeaderSize + RelayGroupClient.NameBytes + RelayGroupClient.GroupTagBytes;
            Check(hello.Data!.Length == tickCountAt + 1
                  && hello.Data.AsSpan(RelayGroupClient.GroupHeaderSize + RelayGroupClient.NameBytes, RelayGroupClient.GroupTagBytes).SequenceEqual(fingerprint)
                  && RelayGroupClient.DecodeName(hello.Data.AsSpan(RelayGroupClient.GroupHeaderSize, RelayGroupClient.NameBytes)) == "Me"
                  && hello.Data[tickCountAt] == 0,
                "the hello must carry our name, our password fingerprint as the group tag, and a tick list that says nobody yet");

            var alice = Guid.NewGuid();
            var bob = Guid.NewGuid();

            me.SetTicked([alice], pairPartner: false);
            hello = LastHello();
            Check(hello.Data!.Length == tickCountAt + 1 + RelayGroupClient.ClientIdSize && hello.Data[tickCountAt] == 1
                  && new Guid(hello.Data.AsSpan(tickCountAt + 1, RelayGroupClient.ClientIdSize), bigEndian: true) == alice,
                "ticking someone must tell the relay at once who it is, because the relay only passes sound where both have ticked");
            me.SetTicked([], pairPartner: false);
            Check(LastHello().Data![tickCountAt] == 0, "unticking everyone must say so, not quietly leave the last list standing");
            Feed(me, relay, RosterPacket([(alice, "Alice"), (bob, "Bob"), (me.ClientId, "Me")], paired: false), RelayInbound.Consumed,
                "a member list is bookkeeping, not audio");
            Check(me.IsInGroup(relay), "a member list from the relay must put us in its group");
            Check(me.Members.Select(m => m.Name).Order().SequenceEqual(["Alice", "Bob"]),
                $"the members must be the others in the list, by name, and never us ({string.Join(", ", me.Members.Select(m => m.Name))})");

            sent.Clear();
            Check(me.TryRoute(audio, relay, Capture) && sent.Count == 1, "in a group, a packet to the relay must go once, group-framed");
            var framed = sent[0].Data;
            Check(framed.Length == audio.Length + RelayGroupClient.ClientIdSize && framed[4] == RelayGroupClient.GroupVersion
                  && framed.AsSpan(RemPacket.HeaderSize, RelayGroupClient.ClientIdSize).SequenceEqual(IdBytes(me.ClientId))
                  && framed.AsSpan(RelayGroupClient.GroupHeaderSize).SequenceEqual(audio.AsSpan(RemPacket.HeaderSize)),
                "group framing is the ordinary header at version 2, then our id, then the packet untouched");

            sent.Clear();
            me.TryRoute(PlainPacket(RemPacketType.Heartbeat, 0xFFFF, new byte[RemPacket.HeartbeatPayloadSize]), relay, Capture);
            Check(sent.Count == 2 && sent.Any(s => s.Data[4] == RemPacket.Version) && sent.Any(s => s.Data[4] == RelayGroupClient.GroupVersion),
                "a heartbeat must go in both forms: the ordinary one is what claims the pair slot beside a phone waiting for one");
            Check(!me.TryRoute(PlainPacket(RemPacketType.AddrCheck, 0, new byte[16]), relay, Capture),
                "an address check must be echoed exactly as it came, never group-framed");

            Feed(me, relay, RosterPacket([(alice, "Alice"), (bob, "Bob")], paired: true), RelayInbound.Consumed, "a member list");
            sent.Clear();
            me.TryRoute(audio, relay, Capture);
            Check(sent.Count == 1 && sent[0].Data[4] == RelayGroupClient.GroupVersion,
                "a phone or older app paired with us is somebody you have to tick like anyone else: until you do, your audio must not go to it");
            me.SetTicked([], pairPartner: true);
            sent.Clear();
            me.TryRoute(audio, relay, Capture);
            Check(sent.Count == 2 && sent.Any(s => s.Data[4] == RemPacket.Version) && sent.Any(s => s.Data[4] == RelayGroupClient.GroupVersion),
                "once that phone is ticked, audio must go in both forms: group-framed for the group, ordinary for the phone");
            me.SetTicked([], pairPartner: false);
            sent.Clear();
            me.TryRoute(audio, relay, Capture);
            Check(sent.Count == 1 && sent[0].Data[4] == RelayGroupClient.GroupVersion,
                "unticking that phone must stop the ordinary copy again, not leave it running");
            me.SetTicked([], pairPartner: true);

            var fromAlice = GroupPacket((byte)RemPacketType.Audio, alice, [9, 8, 7]);
            var length = fromAlice.Length;
            Check(me.HandleInbound(fromAlice, ref length, relay, out var source) == RelayInbound.Delivered && source is not null,
                "a member's packet through the relay must be delivered");
            Check(length == fromAlice.Length - RelayGroupClient.ClientIdSize && fromAlice[4] == RemPacket.Version
                  && fromAlice.AsSpan(RemPacket.HeaderSize, length - RemPacket.HeaderSize).SequenceEqual((byte[])[9, 8, 7]),
                "a member's packet must come back in ordinary form, the id taken out and the payload untouched");
            var aliceMember = me.Members.Single(m => m.Name == "Alice");
            var bobMember = me.Members.Single(m => m.Name == "Bob");
            Check(source!.Equals(aliceMember.Address) && RelayGroupClient.IsMemberAddress(source.Address) && relay.Equals(me.RelayOf(source)),
                $"a member's packet must be credited to that member's own reserved address, behind the relay (got {source})");
            Check(!aliceMember.Address.Equals(bobMember.Address), "two people must never share an address, or they would be one person again");

            var again = new RelayGroupClient(Guid.NewGuid());
            again.Connect(relay);
            Feed(again, relay, RosterPacket([(alice, "Alice")], paired: false), RelayInbound.Consumed, "a member list");
            Check(again.Members.Single().Address.Equals(aliceMember.Address),
                "the same person must get the same address every time, so the volume and pan given to them come back with them");

            sent.Clear();
            Check(me.TryRoute(PlainPacket(RemPacketType.Heartbeat, 0xFFFF, new byte[RemPacket.HeartbeatPayloadSize]), aliceMember.Address, Capture)
                  && sent.Count == 1 && sent[0].To.Equals(relay) && sent[0].Data[4] == RelayGroupClient.GroupVersion,
                "a packet for a member (a pong, a remote command) must go to their relay, group-framed, never to their reserved address");

            Feed(me, relay, RosterPacket([(alice, "Alice")], paired: false), RelayInbound.Consumed, "a member list");
            sent.Clear();
            Check(me.Members.Count == 1 && me.TryRoute(audio, bobMember.Address, Capture) && sent.Count == 0,
                "someone who has left must drop off the list, and a packet for their old address must be dropped, not sent");

            var ours = GroupPacket((byte)RemPacketType.Audio, me.ClientId, [1]);
            var oursLength = ours.Length;
            Check(me.HandleInbound(ours, ref oursLength, relay, out _) == RelayInbound.Consumed, "our own packet must never be played back to us");
            var stray = GroupPacket((byte)RemPacketType.Audio, alice, [1]);
            var strayLength = stray.Length;
            Check(me.HandleInbound(stray, ref strayLength, new IPEndPoint(IPAddress.Parse("198.51.100.9"), 47830), out _) == RelayInbound.NotGroup,
                "a group packet from somewhere that is not a relay we joined must not be taken as a member's");

            using var sender = new AudioSender();
            Check(!sender.SendVia(audio, audio.Length, new IPEndPoint(IPAddress.Parse("240.1.2.3"), RemPacket.DefaultPort)),
                "the sender must never put a member's reserved address on the wire");
            return "until a relay confirms a group, nothing changes; in one, packets go with our id (heartbeats, and audio beside a paired phone, "
                + "in ordinary form too); members come back in ordinary form under stable addresses of their own, never on the wire";
        }
        finally { me.Stop(); }
    }

    /// <summary>
    /// SEVERAL PEOPLE SHARE ONE RELAY, EACH HEARD AS THEMSELVES.
    ///
    /// <para>The real relay, run under Python on this machine, and five app instances: three on one password, one on
    /// another, and one "older app" with no group support that stands for a phone. The three must form one group and
    /// each hear the other two as two separate people; the one on another password must hear nobody; the older app must
    /// still pair with one member of the group and hear them, and that member hear it. Uncompressed audio, so a frame
    /// through the group is as big as it gets. Nothing plays: the receivers decode only.</para>
    /// </summary>
    private static string? AuditSeveralPeopleShareOneRelay()
    {
        var root = FindSourceRoot();
        if (root is null) return Skip("the source tree is not reachable (set REMSOUND_SOURCE_ROOT, as run-tests.ps1 does)");
        var python = FindPython();
        if (python is null) return Skip("there is no Python on this machine to run the relay (py.exe, or a python.exe outside WindowsApps)");

        var port = FreeUdpPort();
        var logDir = Path.Combine(Path.GetTempPath(), $"remsound-relay-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(logDir);
        var logPath = Path.Combine(logDir, "relay.log");
        using var relayProcess = StartRelay(python, Path.Combine(root, "server", "remsound-relay.py"), port, logPath);
        var apps = new List<RelayTestApp>();
        try
        {
            Check(WaitUntil(() => ReadShared(logPath).Contains("event=startup"), 10000) && !relayProcess.HasExited,
                $"the relay must start under {python}");
            var relay = new IPEndPoint(IPAddress.Loopback, port);

            // The older app first: it takes a pair slot and waits, as a phone does, and the first member to arrive pairs
            // with it. Each arrival waited for in the relay's own log, not a fixed 1.5 s (2026-09-28).
            var older = new RelayTestApp("Phone", "garden party", relay, groups: false);
            apps.Add(older);
            Check(WaitUntil(() => ReadShared(logPath).Contains("event=peer_joined"), 10000),
                "the older app must take a pair slot on the relay - which also shows the relay bound its port");
            Check(!ReadShared(logPath).Contains("event=bind_failed"), "the relay must bind its port");
            var alice = new RelayTestApp("Alice", "garden party", relay, groups: true);
            apps.Add(alice);
            Check(WaitUntil(() => ReadShared(logPath).Contains("event=client_joined"), 10000), "Alice must join the relay as a member");
            var bob = new RelayTestApp("Bob", "garden party", relay, groups: true);
            var carol = new RelayTestApp("Carol", "garden party", relay, groups: true);
            var dave = new RelayTestApp("Dave", "another password entirely", relay, groups: true);
            apps.AddRange([bob, carol, dave]);
            var group = new[] { alice, bob, carol };

            Check(WaitUntil(() => group.All(a => a.Group!.IsInGroup(relay) && a.Group.Members.Count == 2) && dave.Group!.IsInGroup(relay), 15000),
                "three people on one password must form one group of three, and a fourth on another password a group of their own ("
                + string.Join("; ", group.Append(dave).Select(a => $"{a.Name}: {(a.Group!.IsInGroup(relay) ? $"in, with {a.Group.Members.Count}" : "not in")}")) + ")");
            Check(dave.Group!.Members.Count == 0, $"someone on another password must not see the group's members ({dave.Group.Members.Count})");
            Check(carol.Group!.Members.Select(m => m.Name).Order().SequenceEqual(["Alice", "Bob"]),
                $"each member must see the others by name ({string.Join(", ", carol.Group.Members.Select(m => m.Name))})");
            Check(WaitUntil(() => group.Count(a => a.Group!.IsV1Paired(relay)) == 1, 8000),
                "exactly one member must pair with the older app waiting on the relay, so it still reaches someone ("
                + string.Join(", ", group.Where(a => a.Group!.IsV1Paired(relay)).Select(a => a.Name)) + ")");
            var partner = group.Single(a => a.Group!.IsV1Paired(relay));

            foreach (var (app, level) in new[] { (alice, 0.3f), (bob, 0.5f), (carol, 0.7f), (older, 0.4f) }) app.StartTalking(level);

            // Nobody has ticked anybody yet, so nobody hears anybody: on a relay, as on a network, sound only flows where
            // each has ticked the other. This is what stops a room full of strangers arriving in your ears. A window long enough
            // for a stream to announce itself three times over (2026-09-28: 2.5 s).
            Thread.Sleep(800);
            Check(group.All(a => a.Receiver.LiveSessionCountForTest == 0),
                "before anyone is ticked, nobody on the relay must be heard ("
                + string.Join(", ", group.Select(a => $"{a.Name}: {a.Receiver.LiveSessionCountForTest}")) + ")");

            // Alice ticks Bob, but Bob has not ticked Alice: still nothing, in either direction.
            alice.Tick(alice.Group!.Members.Where(m => m.Name == "Bob").Select(m => m.Id));
            Thread.Sleep(800);
            Check(alice.Receiver.LiveSessionCountForTest == 0 && bob.Receiver.LiveSessionCountForTest == 0,
                $"ticking someone who has not ticked you back must be heard by neither of you (Alice {alice.Receiver.LiveSessionCountForTest}, Bob {bob.Receiver.LiveSessionCountForTest})");

            // Now everyone ticks everyone, which is what the relay list does when you tick a row.
            foreach (var a in group) a.Tick(a.Group!.Members.Select(m => m.Id), pairPartner: true);
            Check(WaitUntil(() => group.All(a => a.Group!.Members.All(m => a.Receiver.IsAudioFlowingFrom(m.Address.Address, TimeSpan.FromSeconds(2)))), 8000),
                "each member must hear the other two ("
                + string.Join("; ", group.Select(a => $"{a.Name} hears {string.Join(", ", a.Group!.Members.Where(m => a.Receiver.IsAudioFlowingFrom(m.Address.Address, TimeSpan.FromSeconds(2))).Select(m => m.Name))}")) + ")");
            foreach (var a in group)
            {
                var expected = a == partner ? 3 : 2;
                // A stream only starts when its Format packet comes round again, so give the newly-ticked ones a moment.
                Check(WaitUntil(() => a.Receiver.LiveSessionCountForTest == expected, 10000),
                    $"{a.Name} must hear each of the other two as a person of their own{(a == partner ? ", and the older app as a third" : "")} "
                    + $"({a.Receiver.LiveSessionCountForTest} streams, expected {expected}); through one relay address they used to knock each other out");
            }
            Check(WaitUntil(() => partner.Receiver.IsAudioFlowingFrom(relay.Address, TimeSpan.FromSeconds(2)), 5000),
                $"the member paired with the older app ({partner.Name}) must hear it through the relay");
            Check(WaitUntil(() => older.Receiver.IsAudioFlowingFrom(relay.Address, TimeSpan.FromSeconds(2)), 5000) && older.Receiver.LiveSessionCountForTest == 1,
                $"the older app must still hear exactly one person through the relay, its partner ({older.Receiver.LiveSessionCountForTest} streams)");
            Thread.Sleep(300);
            Check(dave.Receiver.LiveSessionCountForTest == 0,
                $"someone on another password must hear nobody from the group ({dave.Receiver.LiveSessionCountForTest} streams)");

            // Carol unticks everyone. Her sound must stop reaching the other two, and theirs must stop reaching her —
            // a tick is one switch for both directions, and taking it off has to actually take it off.
            var carolAddress = alice.Group!.Members.Single(m => m.Name == "Carol").Address.Address;
            carol.Tick([]);
            Check(WaitUntil(() => carol.Receiver.LiveSessionCountForTest == 0
                                  && !alice.Receiver.IsAudioFlowingFrom(carolAddress, TimeSpan.FromSeconds(2))
                                  && !bob.Receiver.IsAudioFlowingFrom(carolAddress, TimeSpan.FromSeconds(2)), 10000),
                $"unticking must stop the sound both ways (Carol still hears {carol.Receiver.LiveSessionCountForTest}; "
                + $"Alice still hears Carol: {alice.Receiver.IsAudioFlowingFrom(carolAddress, TimeSpan.FromSeconds(2))}; "
                + $"Bob still hears Carol: {bob.Receiver.IsAudioFlowingFrom(carolAddress, TimeSpan.FromSeconds(2))})");
            Check(alice.Receiver.IsAudioFlowingFrom(alice.Group.Members.Single(m => m.Name == "Bob").Address.Address, TimeSpan.FromSeconds(2)),
                "one person unticking must not disturb the two who still have each other ticked");

            // And ticking again brings it straight back, without anyone reconnecting.
            carol.Tick(carol.Group!.Members.Select(m => m.Id), pairPartner: true);
            Check(WaitUntil(() => carol.Receiver.LiveSessionCountForTest >= 2
                                  && alice.Receiver.IsAudioFlowingFrom(carolAddress, TimeSpan.FromSeconds(2)), 10000),
                $"ticking again must bring the sound back both ways without reconnecting (Carol hears {carol.Receiver.LiveSessionCountForTest})");

            return $"three people on one password heard each other as three, and only once each had ticked the other; unticking stopped it both "
                + $"ways and ticking brought it back; {partner.Name} also partnered the older app, which still heard one person; "
                + "a fourth on another password heard nobody";
        }
        finally
        {
            foreach (var app in apps) app.Dispose();
            try { relayProcess.Kill(entireProcessTree: true); } catch { /* already gone */ }
            try { Directory.Delete(logDir, recursive: true); } catch { /* temp */ }
        }
    }

    /// <summary>
    /// A PROFILE THAT CONNECTS TO A SERVER ON START KEEPS ITS TICKS WHEN THE PASSWORD'S KEY ARRIVES.
    ///
    /// <para>At start-up the key is still being worked out when the profile connects to its server. The connect recorded
    /// that as an EMPTY password, so the key arriving a moment later read as a change of password: every tick on the
    /// server went, the profile was marked changed and NVDA said "Password changed". Found by the 2026-09-25 review.</para>
    /// </summary>
    private static string? AServerJoinedBeforeTheKeyKeepsItsTicks()
    {
        MainForm? form = null;
        using var server = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var at = (IPEndPoint)server.Client.LocalEndPoint!;
        try
        {
            try { form = new MainForm(null, Profile.NewBlank(), null, null, headless: true); }
            catch (Exception ex) { return MainWindowCouldNotBeBuilt(ex); }
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            Check(Require(typeof(MainForm).GetField("currentAudioFingerprint", flags), "MainForm.currentAudioFingerprint not found").GetValue(form) is null,
                "premise: the key must not be known yet when the profile connects, as at start-up");
            form.ConnectToRelayForTest($"127.0.0.1:{at.Port}", at);
            var ticked = Require(FieldOf<HashSet<Guid>>(form, "relayTicked"), "MainForm.relayTicked not found");
            var someone = Guid.NewGuid();
            ticked.Add(someone);
            var keyArrives = Require(typeof(MainForm).GetMethod("RelayPasswordChanged", flags), "MainForm.RelayPasswordChanged not found");

            // The same bug marked the profile changed and had NVDA say "Password changed" (2026-09-25); both are asked too
            // (2026-09-28). Speech is recorded, not spoken, while the run is windowless.
            Windowless.SetActiveForTest(true);
            var saidMark = HeadlessRecords.Speech.Mark;
            var dirtyBefore = form.UnsavedChangesForTest;
            keyArrives.Invoke(form, [new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }]);
            Check(ticked.Contains(someone), "THE BUG: the password's key arriving after the connect is not a change of password - the ticks on the server must stay");
            Check(form.UnsavedChangesForTest == dirtyBefore, "and the key arriving must not mark the profile as changed");
            Check(!HeadlessRecords.Speech.Since(saidMark).Any(l => l.Contains("Password changed", StringComparison.Ordinal)),
                $"and nothing may say \"Password changed\" - it has not ({string.Join(" | ", HeadlessRecords.Speech.Since(saidMark))})");

            // And a real change after that still starts the list again, and says so.
            keyArrives.Invoke(form, [new byte[] { 8, 7, 6, 5, 4, 3, 2, 1 }]);
            Check(ticked.Count == 0, "a real change of password afterwards must still clear the ticks: they belong to the people on the old password");
            Check(HeadlessRecords.Speech.Since(saidMark).Any(l => l.Contains("Password changed", StringComparison.Ordinal)),
                "and a real change must be said - which is also what shows the silence above was listened for");
            return "a server joined before the key was known keeps its ticks when the key arrives, without marking the profile or saying "
                 + "\"Password changed\"; a real password change still clears them, and says so";
        }
        finally
        {
            try { form?.Dispose(); } catch { /* teardown */ }
            Windowless.SetActiveForTest(false);
        }
    }

    /// <summary>
    /// CONNECTING TO A RELAY, REMEMBERING IT, AND TICKING WHO IS ON IT.
    ///
    /// <para>Ed's design, 2026-09-20: a relay is a place you go, not a person in your peer list. This drives the real
    /// window — the address box, the Connect button, the remembered-relays list and the tick list — through the handlers
    /// the controls call, with a relay's member list fed in exactly as its socket would deliver one. It pins what ticking
    /// someone on a relay actually does: they become a peer of their own, our audio goes to the RELAY once (not to the
    /// made-up address we know them by), and their audio is let in. And it pins the two things a person cannot work out
    /// for themselves: that the list is hidden until you connect, and that someone who has not ticked you back is named
    /// as such rather than being silently silent.</para>
    /// </summary>
    private static string? AuditConnectingToARelayFromTheWindow()
    {
        var restoreMuted = CuePlayer.GloballyMuted;
        CuePlayer.GloballyMuted = true;
        MainForm? form = null;
        try
        {
            try { form = new MainForm(null, Profile.NewBlank(), null, null, headless: true); }
            catch (Exception ex) { return MainWindowCouldNotBeBuilt(ex); }

            var relay = new IPEndPoint(IPAddress.Parse("203.0.113.44"), RemPacket.DefaultPort);
            var entry = "relay.example.test:47830";
            bool PeersRowShown() => form.RelayPeersRowForTest is { } row && IsSetVisibleForAltAudit(row);
            // What a screen reader reads on tabbing in is the accessible name, not the label beside it. Ed had to ask
            // twice on 2026-09-20 because the label said one thing and the list still answered to the old name.
            Check(form.RelayPeersListForTest.AccessibleName?.Contains("on server", StringComparison.Ordinal) == true
                  && form.DiscoveredPeersListForTest.AccessibleName?.Contains("not on a server", StringComparison.Ordinal) == true,
                $"both discovered lists must SAY which they are when you tab into them "
                + $"({form.DiscoveredPeersListForTest.AccessibleName} / {form.RelayPeersListForTest.AccessibleName})");
            Check(!PeersRowShown(), "the server's own peer list must be hidden until you are connected to one");
            Check(form.RelayGroupForTest.ConnectedRelay is null, "nothing is joined until the user connects: a relay is somewhere you go");

            form.ConnectToRelayForTest(entry, relay);
            Check(relay.Equals(form.RelayGroupForTest.ConnectedRelay), "pressing Connect must join that relay");
            Check(PeersRowShown(), "connecting must show the list of people on the server");
            Check(form.RelayConnectButtonForTest.Text.Replace("&", "").Contains("Disconnect", StringComparison.Ordinal),
                $"once you are on a server the button must offer to leave it or change it ({form.RelayConnectButtonForTest.Text})");
            Check(form.RememberedRelaysForTest.Any(e => e == entry),
                "a relay you have connected to must be remembered, as it was typed, so you never type it twice");

            // The relay's member list arrives on the sending socket, as it does in the app.
            var alice = Guid.NewGuid();
            var bob = Guid.NewGuid();
            Feed(form.RelayGroupForTest, relay, RosterPacket([(alice, "Alice", true), (bob, "Bob", false)], paired: false),
                RelayInbound.Consumed, "a member list");
            form.SyncRelayPeersListForTest();
            Check(form.RelayPeersListForTest.Items.Cast<object>().Select(i => i.ToString()!).Order().SequenceEqual(["Alice", "Bob"]),
                $"the people on the relay must be listed by name ({string.Join(", ", form.RelayPeersListForTest.Items.Cast<object>())})");
            Check(Enumerable.Range(0, form.RelayPeersListForTest.Items.Count).All(i => !form.RelayPeersListForTest.GetItemChecked(i)),
                "nobody on a relay is ticked for you: arriving in a room is not agreeing to be heard");
            Check(form.SelectedSendEndpointsForTest().Length == 0, "and until you tick somebody, nothing is sent anywhere");
            // The list's own status label belongs to the list: it is what a screen reader is told on every arrow press,
            // and the relay's connection status has a line of its own beside Connect.
            Check(!form.RelayListStatusForTest.Contains("Connected to", StringComparison.Ordinal),
                $"the relay list's status label must carry the list's own state, not the connection's ({form.RelayListStatusForTest})");

            // Tick Alice, who has already ticked us.
            var aliceRow = form.RelayPeersListForTest.Items.Cast<object>().ToList().FindIndex(i => i.ToString() == "Alice");
            form.RelayPeerTickedForTest(aliceRow, true);
            var aliceMember = form.RelayGroupForTest.Members.Single(m => m.Name == "Alice");
            Check(form.SelectedSendEndpointsForTest() is [var only] && only.Equals(relay),
                "ticking somebody on a relay must send our audio to the RELAY, once, not to the address we know them by");
            Check(form.ReceiverForTest.IsSenderAllowedForTest(aliceMember.Address),
                "and must let their audio in, at the address the relay credits them to");
            Check(!form.ReceiverForTest.IsSenderAllowedForTest(form.RelayGroupForTest.Members.Single(m => m.Name == "Bob").Address),
                "somebody you have not ticked must still be turned away");

            // Tick Bob, who has not ticked us: the status line must say so rather than leaving it a mystery.
            var bobRow = form.RelayPeersListForTest.Items.Cast<object>().ToList().FindIndex(i => i.ToString() == "Bob");
            form.RelayPeerTickedForTest(bobRow, true);
            form.SyncRelayPeersListForTest();
            Check(form.RelayStatusForTest.Contains("waiting for Bob", StringComparison.OrdinalIgnoreCase),
                $"somebody who has not ticked you back must be named as such, not silently silent ({form.RelayStatusForTest})");
            Check(!form.RelayStatusForTest.Contains("Alice", StringComparison.Ordinal),
                $"and somebody who HAS ticked you back must not be listed as waiting ({form.RelayStatusForTest})");
            Feed(form.RelayGroupForTest, relay, RosterPacket([(alice, "Alice", true), (bob, "Bob", true)], paired: false),
                RelayInbound.Consumed, "a member list");
            form.SyncRelayPeersListForTest();
            Check(!form.RelayStatusForTest.Contains("waiting", StringComparison.OrdinalIgnoreCase),
                $"once they tick you back, nobody is waited for ({form.RelayStatusForTest})");

            // A relay from before it said who had ticked you must still list its people, rather than never joining.
            // It names somebody new, so the list can only be right if that older list was really read.
            var dave = Guid.NewGuid();
            Feed(form.RelayGroupForTest, relay, OlderRosterPacket([(alice, "Alice"), (bob, "Bob"), (dave, "Dave")], paired: false),
                RelayInbound.Consumed, "a member list from an older relay");
            form.SyncRelayPeersListForTest();
            Check(form.RelayPeersListForTest.Items.Cast<object>().Any(i => i.ToString() == "Dave"),
                $"a relay from before the tick flag must still show its people ({string.Join(", ", form.RelayPeersListForTest.Items.Cast<object>())})");

            // Unticking takes it all off again. Somebody you have ticked is in Connected peers now, not in the server
            // list, so that is where you untick them — exactly as for somebody on your network.
            form.DeselectPeerByUserForTest(alice);
            form.DeselectPeerByUserForTest(bob);
            Check(form.SelectedSendEndpointsForTest().Length == 0 && !form.ReceiverForTest.IsSenderAllowedForTest(aliceMember.Address),
                "unticking must stop sending to them and stop letting them in");
            Check(form.RelayTickedForTest.Count == 0,
                "and must clear the server's ticks, or this machine puts them straight back");
            form.SyncRelayPeersListForTest();
            Check(form.RelayPeersListForTest.Items.Cast<object>().Select(i => i.ToString()!).Order().SequenceEqual(["Alice", "Bob", "Dave"]),
                $"and they come back to the server list, beside everyone else there, ready to be ticked again ({string.Join(", ", form.RelayPeersListForTest.Items.Cast<object>())})");

            // Changing the profile password is a different set of people, so the ticks cannot carry over.
            form.RelayPeerTickedForTest(form.RelayPeersListForTest.Items.Cast<object>().ToList().FindIndex(i => i.ToString() == "Alice"), true);
            // First the key for the password it joined under arrives, as it always does - joined before the key was ready,
            // that is not a change of password (see AServerJoinedBeforeTheKeyKeepsItsTicks). Then a real change.
            var (_, joinedFingerprint) = RemSoundCrypto.ForPlainPassword("the password it joined under");
            form.RelayPasswordChangedForTest(joinedFingerprint);
            Check(form.RelayTickedForTest.Count == 1, "premise: the key arriving for the password it joined under keeps the tick");
            var (_, otherFingerprint) = RemSoundCrypto.ForPlainPassword("a completely different password");
            form.RelayPasswordChangedForTest(otherFingerprint);
            Check(form.RelayTickedForTest.Count == 0,
                "changing your password puts you among different people, so nobody stays ticked from the group you have left");

            // Delete on the remembered list forgets one.
            form.ForgetRelayForTest(entry);
            Check(!form.RememberedRelaysForTest.Any(e => e == entry),
                "Delete on the remembered relays list must forget that relay");

            form.DisconnectFromRelayForTest();
            Check(form.RelayGroupForTest.ConnectedRelay is null && !PeersRowShown(),
                "disconnecting must leave the server and take its list away with it");
            Check(form.RelayConnectButtonForTest.Text.Replace("&", "").Contains("Connect to server", StringComparison.Ordinal),
                $"and the button must offer to connect again ({form.RelayConnectButtonForTest.Text})");

            // A profile puts its ticks back before anybody is on the list — the list only arrives seconds later. The
            // ticks have to be picked up when those people appear, or a profile would load and nothing would be heard.
            var restored = Profile.NewBlank();
            restored.RelayServer = entry;
            restored.RelayTickedIds = [alice.ToString("D")];
            form.ApplyRelayProfileForTest(restored);
            form.ConnectToRelayForTest(entry, relay);
            Check(form.SelectedSendEndpointsForTest().Length == 0, "a restored tick reaches nobody until that person is on the relay");
            Feed(form.RelayGroupForTest, relay, RosterPacket([(alice, "Alice", true), (bob, "Bob", false)], paired: false),
                RelayInbound.Consumed, "a member list");
            form.SyncRelayPeersListForTest();
            Check(form.ReceiverForTest.IsSenderAllowedForTest(form.RelayGroupForTest.Members.Single(m => m.Name == "Alice").Address)
                  && form.SelectedSendEndpointsForTest() is [var restoredTarget] && restoredTarget.Equals(relay),
                "a profile's ticks must take effect the moment those people appear on the relay, without the user ticking again");
            form.DisconnectFromRelayForTest();

            // Only a relay sends an address check. One arriving from an address the user typed into the peer list is how
            // RemSound knows it is a server: it is taken out of the peers, and the user is asked whether to connect to it as
            // one (since 2026-10-01 a server is never kept as a peer - SERVERS ARE NEVER PEERS has the rest).
            var typed = new IPEndPoint(IPAddress.Parse("203.0.113.55"), RemPacket.DefaultPort);
            form.ServerAnsweredAtForTest(typed);
            Check(!form.IsKnownServerForTest(typed.Address), "an address check from somewhere nobody chose must say nothing");
            form.MarkTypedPeerForTest(typed.Address);
            form.SelectPeerForTest(new PeerAnnouncement(Guid.NewGuid(), "Typed by hand", typed.Port,
                CanSend: true, CanReceive: true, DateTime.UtcNow, typed.Address));
            form.ServerAnsweredAtForTest(typed);
            Check(form.IsKnownServerForTest(typed.Address) && !form.IsSelectedForTest(typed.Address),
                "an address typed into the peer list that answers as a relay must be known as a server and taken out of the peers");
            Check(!form.ShouldOfferRelayForTest(typed), "and asked about once only, not on every address check it sends");
            return "the list is hidden until you connect; connecting remembers the relay and lists its people, none ticked; "
                + "ticking sends to the relay once and lets that person in; somebody who has not ticked you back is named; "
                + "an older relay's list still shows; unticking, a password change, Delete and Disconnect all undo what they should";
        }
        finally
        {
            try { form?.Dispose(); } catch { /* teardown */ }
            CuePlayer.GloballyMuted = restoreMuted;
        }
    }

    /// <summary>
    /// WHAT HAPPENS WHEN SOMEBODY ELSE TICKS YOU.
    ///
    /// <para>Ed, 2026-09-20. Three ways: ask (the default), tick them back at once, or nothing until you do it
    /// yourself. There are two ways to know somebody has ticked you — their audio arriving at our port unasked for, and
    /// the relay's member list saying so — and both land in the same decision. This drives that decision directly, in
    /// each of the three modes, on the real window.</para>
    ///
    /// <para>The question itself is a message box, which a headless run has nobody to answer; in that mode the app
    /// declines to ask, so what "ask" is held to here is that it connects nobody on its own. The two modes that act
    /// without a question — automatic and manual — are proven all the way to the peer list.</para>
    /// </summary>
    private static string? WhatHappensWhenSomebodyTicksYou()
    {
        // The default, before anything touches it.
        Check(new AppConfig().AcceptPeerConnections == PeerAcceptMode.Prompt,
            "asking must be the default: nobody should be connected to without either a question or a decision");
        var rows = PreferencesDialog.AcceptPeerOptionsForTest;
        Check(rows.Count == 3 && rows[0] == PeerAcceptMode.Prompt && rows[1] == PeerAcceptMode.Automatic && rows[2] == PeerAcceptMode.Manual,
            $"the list must offer ask, automatic and manual, in that order (got {string.Join(", ", rows)})");
        var saved = AppConfig.Load();
        var restoreMode = saved.AcceptPeerConnections;
        var restoreMuted = CuePlayer.GloballyMuted;
        CuePlayer.GloballyMuted = true;
        MainForm? form = null;
        try
        {
            saved.AcceptPeerConnections = PeerAcceptMode.Manual;
            saved.Save();
            Check(AppConfig.Load().AcceptPeerConnections == PeerAcceptMode.Manual, "the choice must persist through AppConfig");

            try { form = new MainForm(null, Profile.NewBlank(), null, null, headless: true); }
            catch (Exception ex) { return MainWindowCouldNotBeBuilt(ex); }

            var theirs = new IPEndPoint(IPAddress.Parse("198.51.100.21"), RemPacket.DefaultPeerDialPort);
            bool Connected(IPEndPoint ep) => form!.SelectedSendEndpointsForTest().Any(e => e.Address.Equals(ep.Address));

            // Manual: nothing happens at all. This is how RemSound has always worked.
            form.SomeoneWantsToConnectForTest(theirs, samePassword: true);
            Check(!Connected(theirs) && form.AcceptAskedForTest.Count == 0,
                "on manual, somebody sending to us must connect nobody and be recorded nowhere");

            // Automatic: ticked back at once, so sound flows without either of you doing anything more.
            SetAcceptMode(PeerAcceptMode.Automatic);
            form.SomeoneWantsToConnectForTest(theirs, samePassword: true);
            Check(Connected(theirs), "on automatic, somebody who ticks us must be ticked back at once");

            // Somebody on a different password is never offered or accepted: their audio could not be played anyway.
            var stranger = new IPEndPoint(IPAddress.Parse("198.51.100.99"), RemPacket.DefaultPeerDialPort);
            form.SomeoneWantsToConnectForTest(stranger, samePassword: false);
            Check(!Connected(stranger), "somebody on a different password must never be connected to, whatever the mode");

            // Asking: a headless run has nobody to answer, so nobody is connected — and it is recorded as asked, so
            // the same address cannot turn into a stream of questions.
            SetAcceptMode(PeerAcceptMode.Prompt);
            var asker = new IPEndPoint(IPAddress.Parse("198.51.100.31"), RemPacket.DefaultPeerDialPort);
            form.SomeoneWantsToConnectForTest(asker, samePassword: true);
            Check(!Connected(asker), "asking must connect nobody until the question is answered");
            var askedOnce = form.AcceptAskCountForTest;
            Check(askedOnce == 1, $"asking must actually ask, once ({askedOnce} times)");
            form.SomeoneWantsToConnectForTest(asker, samePassword: true);
            form.SomeoneWantsToConnectForTest(asker, samePassword: true);
            Check(form.AcceptAskCountForTest == askedOnce,
                $"and the same person must be asked about once, not every time a packet of theirs arrives "
                + $"({form.AcceptAskCountForTest} times)");

            // A phone or older app paired with us through the relay. It cannot say it has ticked us — it knows nothing
            // about ticking — so being given a pair slot beside us is the statement, and it must go through the same
            // decision. Left out, it sat in the list unticked and silent, which is exactly what happened on 2026-09-20.
            var phoneRelay = new IPEndPoint(IPAddress.Parse("203.0.113.78"), RemPacket.DefaultPort);
            form.ConnectToRelayForTest("phone.relay.test", phoneRelay);
            SetAcceptMode(PeerAcceptMode.Manual);
            Feed(form.RelayGroupForTest, phoneRelay, RosterPacket(Array.Empty<(Guid Id, string Name, bool TicksUs)>(), paired: true),
                RelayInbound.Consumed, "a member list");
            form.SyncRelayPeersListForTest();
            Check(!form.RelayPairTickedForTest, "on manual, a phone paired with us through the relay must not be ticked for us");
            SetAcceptMode(PeerAcceptMode.Automatic);
            form.SyncRelayPeersListForTest();
            Check(form.RelayPairTickedForTest,
                "on automatic, a phone paired with us through the relay must be ticked back — without it, it is in the list and silent");
            Check(form.SelectedSendEndpointsForTest().Any(e => e.Equals(phoneRelay)),
                "and our audio must then go to the relay, which is where that phone hears it");
            form.DisconnectFromRelayForTest();

            // The same decision, from the relay's member list rather than from unasked-for audio.
            var relay = new IPEndPoint(IPAddress.Parse("203.0.113.77"), RemPacket.DefaultPort);
            form.ConnectToRelayForTest("relay.example.test", relay);
            var mate = Guid.NewGuid();
            Feed(form.RelayGroupForTest, relay, RosterPacket([(mate, "Ticked us", true)], paired: false),
                RelayInbound.Consumed, "a member list");
            SetAcceptMode(PeerAcceptMode.Manual);
            form.SyncRelayPeersListForTest();
            Check(form.RelayTickedForTest.Count == 0, "on manual, somebody ticking us on a relay must not tick them back");
            SetAcceptMode(PeerAcceptMode.Automatic);
            form.SyncRelayPeersListForTest();
            Check(form.RelayTickedForTest.Contains(mate),
                "on automatic, somebody who ticks us on a relay must be ticked back, the same as anybody else");

            // Accepting somebody must select them ONCE. It used to re-apply the ticks twice for one person, which put
            // two "peer selected" lines in the log for one row and did the whole round of work twice.
            var mateAddress = form.RelayGroupForTest.Members.Single(m => m.Id == mate).Address;
            Check(form.SelectedSendEndpointsForTest().Count(e => e.Equals(relay)) == 1,
                "and must be sent to once, not twice over");
            var relayRow = new PeerListItem(new PeerAnnouncement(mate, "Ticked us", mateAddress.Port,
                CanSend: true, CanReceive: true, DateTime.UtcNow, mateAddress.Address)).ToString();
            Check(relayRow.Contains("on the server", StringComparison.Ordinal)
                  && !relayRow.Contains(mateAddress.Address.ToString(), StringComparison.Ordinal),
                $"somebody reached through a relay must read as being on the server, not as a made-up address ({relayRow})");

            // And the signal itself: a Format packet from somebody not ticked is what tells us they have ticked US.
            // Everything above drives the decision directly, so without this the thing that sets it off is untested.
            using (var receiver = new Receiver.AudioReceiver())
            {
                var heard = new List<(IPEndPoint From, bool Same)>();
                receiver.OnUnselectedSenderHeard = (from, same) => { lock (heard) heard.Add((from, same)); };
                var (_, ourFingerprint) = RemSoundCrypto.ForPlainPassword("the password we are on");
                var (_, otherFingerprint) = RemSoundCrypto.ForPlainPassword("some other password");
                receiver.AudioFingerprint = ourFingerprint;
                try { receiver.Start(FreeUdpPort()); }
                catch (Exception ex) { return Skip($"could not start a receiver: {ex.Message}"); }
                receiver.SetOutputDevices([]);
                receiver.SetPlaybackEnabled(true);
                var welcome = new IPEndPoint(IPAddress.Parse("198.51.100.41"), RemPacket.DefaultPeerDialPort);
                receiver.SetAllowedSenders([welcome]);

                static byte[] FormatPacket(ReadOnlySpan<byte> fingerprint, out int length)
                {
                    var packet = new byte[RemPacket.HeaderSize + 96];
                    RemPacket.WriteHeader(packet, RemPacketType.Format, 1, 1);
                    length = RemPacket.HeaderSize + RemPacket.WriteFormatPayload(packet.AsSpan(RemPacket.HeaderSize),
                        new AudioFormatInfo(48000, 2, 24, 1, 6, 48000 * 6), fingerprint);
                    return packet;
                }

                var ours = FormatPacket(ourFingerprint, out var oursLength);
                var unasked = new IPEndPoint(IPAddress.Parse("198.51.100.42"), RemPacket.DefaultPeerDialPort);
                receiver.InjectExternalPacket(ours, oursLength, unasked);
                Check(heard.Count == 1 && heard[0].From.Address.Equals(unasked.Address) && heard[0].Same,
                    $"audio arriving from somebody not ticked must be reported as them wanting to connect, on our password ({heard.Count} reported)");

                receiver.InjectExternalPacket(ours, oursLength, unasked);
                Check(heard.Count == 1, "and reported once, not on every packet they send");

                receiver.InjectExternalPacket(ours, oursLength, welcome);
                Check(heard.Count == 1, "somebody already ticked is not somebody asking to connect");

                var fromElsewhere = FormatPacket(otherFingerprint, out var elsewhereLength);
                var stranger2 = new IPEndPoint(IPAddress.Parse("198.51.100.43"), RemPacket.DefaultPeerDialPort);
                receiver.InjectExternalPacket(fromElsewhere, elsewhereLength, stranger2);
                Check(heard.Count == 2 && !heard[1].Same,
                    "somebody on another password must be reported as such, so the app can leave them alone");
            }

            return "asking is the default and the list offers ask, automatic and manual in that order; manual connects "
                + "nobody, automatic ticks them back at once, asking connects nobody until answered and asks once per "
                + "person; a different password is never accepted; the relay's list drives the same decision; and "
                + "unasked-for audio is what sets it off, once per person, never for somebody already ticked";
        }
        finally
        {
            try { form?.Dispose(); } catch { /* teardown */ }
            try { var c = AppConfig.Load(); c.AcceptPeerConnections = restoreMode; c.Save(); } catch { /* best effort */ }
            CuePlayer.GloballyMuted = restoreMuted;
        }
    }

    /// <summary>
    /// THE SEND-ONLY SERVICE, AND SOMEBODY TICKING IT ON A RELAY.
    ///
    /// <para>Ed, 2026-09-20. The service has nobody at a screen to ask, so it gets two answers rather than the app's
    /// three: tick them back, or leave it to the profile. Off by default — the service reaches exactly the people its
    /// profile names until you say otherwise. Left as it was, somebody who joins the relay after the profile was saved
    /// could never hear the service, because sound only passes where each has ticked the other.</para>
    /// </summary>
    private static string? TheServiceAndSomebodyTickingItOnARelay()
    {
        var relay = new IPEndPoint(IPAddress.Parse("203.0.113.90"), RemPacket.DefaultPort);
        var fromProfile = Guid.NewGuid();
        var tickedUs = Guid.NewGuid();
        var silent = Guid.NewGuid();
        RelayGroupClient.Member Member(Guid id, string name, bool ticksUs) =>
            new(id, new IPEndPoint(IPAddress.Parse("240.0.0.1"), RemPacket.DefaultPort), name, relay, ticksUs);
        var members = new[] { Member(tickedUs, "Ticked the service", true), Member(silent, "Has not", false) };

        var off = ServiceNetworkPresence.TicksFor([fromProfile], members, acceptAutomatically: false);
        Check(off.Count == 1 && off[0] == fromProfile,
            $"left off, the service must reach exactly the people its profile names ({off.Count})");

        var on = ServiceNetworkPresence.TicksFor([fromProfile], members, acceptAutomatically: true);
        Check(on.Contains(fromProfile) && on.Contains(tickedUs) && !on.Contains(silent),
            "turned on, it must also tick back everybody on the relay who has ticked IT, and nobody who has not");
        Check(on.Count == 2, $"and nobody twice ({on.Count} for two people)");

        var already = ServiceNetworkPresence.TicksFor([tickedUs], members, acceptAutomatically: true);
        Check(already.Count == 1, $"somebody the profile already names must not be counted twice ({already.Count})");

        // The service profile's own server field. There is no Connect button in that window — nobody is at a screen
        // when the service runs — so the address IS the instruction: set one and it joins on every start.
        var blank = Profile.NewBlank();
        using (var dialog = new ServiceProfileDialog(blank, false))
        {
            Check(string.IsNullOrEmpty(dialog.ResultForTest.RelayServer),
                "a service profile with no server must not claim one");
            Check(!dialog.ResultForTest.RelayConnectOnStart,
                "and must not say it joins one on start");
            dialog.SetServerForTest("203.0.113.120");
            var withServer = dialog.ResultForTest;
            Check(withServer.RelayServer == "203.0.113.120",
                $"a server typed into the service profile must be saved with it ({withServer.RelayServer ?? "nothing"})");
            Check(withServer.RelayConnectOnStart,
                "and an address there means join it on every start — the service has no button to press later");
            Check(ServiceSendHost.BuildRelayEndpoint(withServer) is not null,
                "and the service host must resolve that address to somewhere to go");
            dialog.SetServerForTest("   ");
            Check(dialog.ResultForTest.RelayServer is null && !dialog.ResultForTest.RelayConnectOnStart,
                "clearing the box must mean no server at all, not an empty one it tries to reach");
        }

        // And opening it again must SHOW the server it already has, or saving would quietly drop it.
        var hasServer = Profile.NewBlank();
        hasServer.RelayServer = "203.0.113.121";
        hasServer.RelayConnectOnStart = true;
        using (var reopened = new ServiceProfileDialog(hasServer, false))
        {
            Check(reopened.ResultForTest.RelayServer == "203.0.113.121",
                $"a service profile that already names a server must show it when reopened, or saving drops it "
                + $"({reopened.ResultForTest.RelayServer ?? "nothing"})");
        }

        // The setting itself: off by default, and it survives a save.
        var stored = ServiceStore.LoadAcceptRelayConnectionsAutomatically();
        try
        {
            ServiceStore.SaveAcceptRelayConnectionsAutomatically(true);
            Check(ServiceStore.LoadAcceptRelayConnectionsAutomatically(), "the service's choice must persist");
            ServiceStore.SaveAcceptRelayConnectionsAutomatically(false);
            Check(!ServiceStore.LoadAcceptRelayConnectionsAutomatically(), "and persist when turned off again");
            // Turning it on must not disturb the other settings in the same file.
            var volume = ServiceStore.LoadStartupVolume();
            ServiceStore.SaveAcceptRelayConnectionsAutomatically(true);
            Check(ServiceStore.LoadStartupVolume() == volume, "and must leave the other service settings alone");
        }
        finally { try { ServiceStore.SaveAcceptRelayConnectionsAutomatically(stored); } catch { /* best effort */ } }

        return "the service reaches its profile's people when left off, and also ticks back whoever ticks it on the "
            + "relay when turned on, nobody twice; the choice persists and leaves the other service settings alone";
    }

    /// <summary>
    /// REMOVING A PEER WHILE YOU ARE ON A RELAY.
    ///
    /// <para>Ed, 2026-09-20: taking the iPhone off the desktop put an error box on screen — the WinForms "Continue or
    /// Quit" one, which meant an exception on the window's own thread. It left no trace anywhere, because nothing was
    /// hooked to catch it (now fixed in Program). This drives the real removal, in the state he was in: on a relay,
    /// with somebody ticked there, with a phone paired through it, and with an ordinary network peer as well. Every
    /// part of the refresh that follows a removal runs here — the lists, the live status, the send targets and the
    /// allow-list — so a throw in any of them fails this rather than landing in a box.</para>
    /// </summary>
    private static string? RemovingAPeerWhileOnARelay()
    {
        var restoreMuted = CuePlayer.GloballyMuted;
        CuePlayer.GloballyMuted = true;
        var restoreMode = AppConfig.Load().AcceptPeerConnections;
        MainForm? form = null;
        try
        {
            SetAcceptMode(PeerAcceptMode.Manual);   // no questions: this is about the removal, not the asking
            try { form = new MainForm(null, Profile.NewBlank(), null, null, headless: true); }
            catch (Exception ex) { return MainWindowCouldNotBeBuilt(ex); }

            var relay = new IPEndPoint(IPAddress.Parse("203.0.113.91"), RemPacket.DefaultPort);
            form.ConnectToRelayForTest("remote.example.test", relay);
            var onRelay = Guid.NewGuid();
            Feed(form.RelayGroupForTest, relay, RosterPacket([(onRelay, "ED_LT", true)], paired: true),
                RelayInbound.Consumed, "a member list with a phone paired too");
            form.SyncRelayPeersListForTest();

            // Tick the person on the relay and the phone paired through it, as Ed had.
            var phoneRow = Enumerable.Range(0, form.RelayPeersListForTest.Items.Count)
                .First(i => form.RelayPeersListForTest.Items[i]!.ToString()!.Contains("phone", StringComparison.OrdinalIgnoreCase));
            var personRow = Enumerable.Range(0, form.RelayPeersListForTest.Items.Count).First(i => i != phoneRow);
            form.RelayPeerTickedForTest(personRow, true);
            form.RelayPeerTickedForTest(phoneRow, true);
            Check(form.RelayTickedForTest.Contains(onRelay) && form.RelayPairTickedForTest,
                "the person on the relay and the phone paired through it must both be ticked for this to mean anything");

            // And an ordinary network peer beside them — the iPhone on the LAN, which is what was removed.
            var lanPhone = new PeerAnnouncement(Guid.NewGuid(), "iPhone", RemPacket.DefaultPeerDialPort,
                CanSend: true, CanReceive: true, DateTime.UtcNow, IPAddress.Parse("192.168.1.150"));
            form.SelectPeerForTest(lanPhone);
            Check(form.SelectedSendEndpointsForTest().Length == 2,
                $"we must be sending to the relay and to the network peer ({form.SelectedSendEndpointsForTest().Length})");

            // The removal, and everything the window does after one. A throw anywhere in here is the error box.
            form.DeselectPeerForTest(lanPhone.InstanceId);
            form.SyncAllPeerListsForTest();
            form.UpdateConnectedListLiveStatusForTest();
            form.SyncRelayPeersListForTest();
            Check(form.SelectedSendEndpointsForTest() is [var left] && left.Equals(relay),
                "after removing the network peer only the relay is left, and nothing threw doing it");
            Check(!form.ReceiverForTest.IsSenderAllowedForTest(new IPEndPoint(lanPhone.Address, lanPhone.AudioPort)),
                "and the peer that was removed is turned away again");

            // The other order too: take the relay away while a network peer is still there.
            form.SelectPeerForTest(lanPhone);
            form.DisconnectFromRelayForTest();
            form.SyncAllPeerListsForTest();
            form.UpdateConnectedListLiveStatusForTest();
            Check(form.SelectedSendEndpointsForTest() is [var lan] && lan.Address.Equals(lanPhone.Address),
                "leaving the relay while a network peer is ticked must leave that peer, and nothing may throw");

            return "removing a network peer while on a relay — with somebody ticked there and a phone paired through "
                + "it — leaves the relay alone, turns the removed peer away, and throws nothing; nor does leaving the "
                + "relay with a network peer still ticked";
        }
        finally
        {
            try { form?.Dispose(); } catch { /* teardown */ }
            try { SetAcceptMode(restoreMode); } catch { /* best effort */ }
            CuePlayer.GloballyMuted = restoreMuted;
        }
    }

    /// <summary>
    /// GATE GUARD: A RUN MUST NOT MAKE A NOISE, INCLUDING OUT LOUD.
    ///
    /// <para>Cue sounds have been muted for a run since 2026-08-15. Speech was not, and driving the window drives
    /// the code that speaks: on 2026-09-20 Ed heard fragments of it through NVDA while a run was going on —
    /// \"password\", \"connected\", \"ticked us\". This holds the run to silence on both counts, and counts the
    /// places that speak so a new one cannot quietly arrive outside the rule.</para>
    /// </summary>
    private static string? AGateRunMakesNoNoise()
    {
        Check(ScreenReader.Suppressed, "a gate run must say nothing out loud — it is running on somebody's machine");
        Check(!ScreenReader.Speak("this must never be heard"), "and a call to speak during a run must do nothing at all");
        // The cues, for the whole run - they were muted step by step, so a step that forgot played them (2026-09-24).
        Check(CuePlayer.GloballyMuted, "a gate run must hold the cue sounds muted from start to finish, not leave it to each step");
        Check(CuePlayer.NoDeviceForTest, "and a cue a step unmutes on purpose must still open no device - it would play on the real speakers");

        var root = FindSourceRoot();
        if (root is null) return Skip("the source tree is not reachable (set REMSOUND_SOURCE_ROOT, as run-tests.ps1 does)");
        var speakers = new List<string>();
        var bypasses = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal)) continue;
            var name = Path.GetFileName(file);
            if (name.StartsWith("SelfTest", StringComparison.Ordinal)) continue;
            var text = File.ReadAllText(file);
            if (name != "ScreenReader.cs")
            {
                var at = 0;
                while ((at = text.IndexOf("ScreenReader.Speak(", at, StringComparison.Ordinal)) >= 0) { speakers.Add(name); at += 1; }
                at = 0;
                while ((at = text.IndexOf("ScreenReader.Notify(", at, StringComparison.Ordinal)) >= 0) { speakers.Add(name); at += 1; }
                // Windows' own notification, raised directly, speaks through NVDA without asking the switch. One did, on
                // the pan and EQ tab, until 2026-09-24.
                if (text.Contains("RaiseAutomationNotification(", StringComparison.Ordinal)) bypasses.Add($"{name} (a direct screen-reader notification)");
            }
            // Windows' own boxes make the sound of their icon however hidden they are, and in a headless copy the control
            // channel cannot answer a task dialog. Every one goes through AppMessageBox or AppTaskDialog (2026-09-25),
            // except the update helper's own, which runs as a separate process after RemSound has closed, and the hotkey
            // warning's, which asks Windowless.NobodyToAsk first.
            if (name != "AppMessageBox.cs")
            {
                if (System.Text.RegularExpressions.Regex.IsMatch(text, @"(?<!App)TaskDialog\.ShowDialog\("))
                    bypasses.Add($"{name} (a Windows task dialog shown directly)");
                if (name != "UpdateApplier.cs" && System.Text.RegularExpressions.Regex.IsMatch(text, @"(?<!App)MessageBox\.Show\("))
                    bypasses.Add($"{name} (a Windows message box shown directly)");
                if (name != "MainFormHotkeyController.cs" && text.Contains("MessageBoxW(", StringComparison.Ordinal))
                    bypasses.Add($"{name} (Windows' raw message box)");
            }
            // Tolk and Prism (and NVDA's own controller) are the speech libraries; anything but their wrappers calling them goes
            // round the switch.
            if (name != "TolkScreenReaderOutput.cs" && System.Text.RegularExpressions.Regex.IsMatch(text, @"\bTolk_\w+\(|""Tolk\.dll""|nvdaController_\w+\("))
                bypasses.Add($"{name} (the speech library called directly)");
            if (name != "PrismScreenReaderOutput.cs" && System.Text.RegularExpressions.Regex.IsMatch(text, @"\bprism_\w+\(|""prism\.dll"""))
                bypasses.Add($"{name} (the speech library called directly)");
        }
        Check(speakers.Count > 0, "the app must speak somewhere, or this guard is watching nothing");
        Check(bypasses.Count == 0,
            $"everything that speaks or dings must go through ScreenReader, AppMessageBox or AppTaskDialog, which a run holds silent - these go round them: {string.Join(", ", bypasses)}");
        return $"a run is silent - cues muted throughout, and the {speakers.Count} place(s) that speak are all behind the one switch it "
             + "holds down, with nothing raising speech round it";
    }

    /// <summary>
    /// A PEER LIST CHANGING UNDER YOU MUST KEEP THE CURSOR ON THE PERSON.
    ///
    /// <para>Ed, 2026-09-21. The laptop log of that night has him ticking a phone at 00:17:50, the phone leaving the
    /// discovered list for Connected peers the same second, and at 00:17:52 "peer selected: ED_DT 192.168.1.95" — a
    /// machine he had unticked twenty seconds earlier. Nothing in the app chose ED_DT. The list had moved under his
    /// cursor, which was kept as a row NUMBER, and the number was clamped onto whoever slid into the gap.</para>
    ///
    /// <para>So the cursor follows the person. When that person leaves the list altogether it lands on their
    /// replacement AND says so — under a screen reader a cursor that moves in silence is a keypress on a stranger.</para>
    /// </summary>
    private static string? TheCursorStaysOnThePerson()
    {
        var restoreMuted = CuePlayer.GloballyMuted;
        CuePlayer.GloballyMuted = true;
        var restoreMode = AppConfig.Load().AcceptPeerConnections;
        MainForm? form = null;
        try
        {
            SetAcceptMode(PeerAcceptMode.Manual);   // nothing must tick anybody back behind this test
            try { form = new MainForm(null, Profile.NewBlank(), null, null, headless: true); }
            catch (Exception ex) { return MainWindowCouldNotBeBuilt(ex); }

            // Four of them, on purpose. With only two, a clamped row NUMBER lands on the right person by luck and
            // proves nothing; with four, following the number and following the person give different answers.
            PeerAnnouncement Peer(string name, string address) => new(Guid.NewGuid(), name, RemPacket.DefaultPeerDialPort,
                CanSend: true, CanReceive: true, DateTime.UtcNow, IPAddress.Parse(address));
            var aaa = Peer("AAA_one", "192.168.1.11");
            var bbb = Peer("BBB_two", "192.168.1.12");
            var ccc = Peer("CCC_three", "192.168.1.13");
            var phone = Peer("iPhone", "192.168.1.8");
            foreach (var p in new[] { aaa, bbb, ccc, phone }) form.SelectPeerForTest(p);
            form.SyncAllPeerListsForTest();

            var list = form.ConnectedPeersListForTest;
            // A list that did not take all four is a failure of the thing under test, not a reason to skip it (2026-09-24).
            Check(list.Items.Count == 4, $"the connected list must take all four peers ({list.Items.Count})");
            int RowOf(string name) => Enumerable.Range(0, list.Items.Count)
                .First(i => list.Items[i]!.ToString()!.Contains(name, StringComparison.Ordinal));
            Check(RowOf("AAA_one") == 0 && RowOf("BBB_two") == 1,
                "the rows must be in name order, or the arithmetic below means nothing");

            // The cursor is on the second row. Somebody ABOVE them leaves, so every row below moves up one — and the
            // row number the cursor used to sit on now belongs to somebody else entirely.
            list.SelectedIndex = RowOf("BBB_two");
            form.DeselectPeerForTest(aaa.InstanceId);
            form.SyncAllPeerListsForTest();
            Check(list.Items.Count == 3, $"the list must have shed the row that left ({list.Items.Count})");
            Check(list.SelectedIndex == 0,
                $"the cursor must follow BBB_two up to row 0, not stay on row 1 where CCC_three now sits "
                + $"(it is on \"{(list.SelectedIndex >= 0 ? list.Items[list.SelectedIndex] : null)}\")");
            Check(list.Items[list.SelectedIndex]!.ToString()!.Contains("BBB_two", StringComparison.Ordinal),
                "the row moved; the person did not, and the cursor is on the person");

            // And the case that actually bit Ed: the person UNDER the cursor is the one who goes.
            list.SelectedIndex = RowOf("iPhone");
            var said = new List<string>();
            form.LogForTest.EventTapForTest = line => { lock (said) said.Add(line); };
            try
            {
                form.DeselectPeerForTest(phone.InstanceId);
                form.SyncAllPeerListsForTest();
            }
            finally { form.LogForTest.EventTapForTest = null; }

            Check(list.Items.Count == 2 && list.SelectedIndex >= 0,
                "with the row under the cursor gone, the cursor must land somewhere real rather than being thrown away");
            var moved = said.Where(l => l.Contains("list cursor:", StringComparison.Ordinal)).ToList();
            Check(moved.Count >= 1, $"a cursor that moved to somebody else must be written down, every time ({moved.Count} lines)");
            Check(moved.Any(l => l.Contains("connected peer", StringComparison.Ordinal)),
                $"and the line must name the list it happened in (got: {string.Join(" | ", moved)})");
            Check(moved.Any(l => l.Contains(list.Items[list.SelectedIndex]!.ToString()!, StringComparison.Ordinal)),
                $"and who the cursor ended up on, so the log says what the user was about to press space on "
                + $"(cursor: \"{list.Items[list.SelectedIndex]}\", log: {string.Join(" | ", moved)})");

            return "the cursor follows the person, not the row number: it stays put when somebody above them leaves, "
                + "and when the person under it leaves it lands on their replacement and says so in the log";
        }
        finally
        {
            try { form?.Dispose(); } catch { /* teardown */ }
            try { SetAcceptMode(restoreMode); } catch { /* best effort */ }
            CuePlayer.GloballyMuted = restoreMuted;
        }
    }

    /// <summary>
    /// UNTICKING SOMEBODY MUST KEEP THEM UNTICKED.
    ///
    /// <para>Ed, 2026-09-21: "otherwise you can never cisconnect". On Automatic, unticking somebody who still has you
    /// ticked used to put them straight back — their audio keeps arriving, the app sees audio from somebody unticked,
    /// and ticks them. His answer was to send the other end a message telling it to untick. It does not need one: the
    /// decision is this end's to keep, so this end keeps it, and nothing goes on the wire.</para>
    ///
    /// <para>It holds for the run, not forever. Tick them again and the refusal goes with it.</para>
    /// </summary>
    private static string? UntickingSomebodyKeepsThemUnticked()
    {
        var restoreMuted = CuePlayer.GloballyMuted;
        CuePlayer.GloballyMuted = true;
        var restoreMode = AppConfig.Load().AcceptPeerConnections;
        MainForm? form = null;
        try
        {
            SetAcceptMode(PeerAcceptMode.Automatic);   // the mode Ed was actually on, per his global config
            try { form = new MainForm(null, Profile.NewBlank(), null, null, headless: true); }
            catch (Exception ex) { return MainWindowCouldNotBeBuilt(ex); }

            // Somebody the user has said nothing about: automatic ticks them back, which is what it is for.
            var stranger = new IPEndPoint(IPAddress.Parse("198.51.100.77"), RemPacket.DefaultPeerDialPort);
            form.SomeoneWantsToConnectForTest(stranger, samePassword: true);
            Check(form.SelectedSendEndpointsForTest().Any(e => e.Address.Equals(stranger.Address)),
                "on automatic, somebody who ticks us and whom we have never unticked must still be ticked back");

            // Now somebody the user ticked themselves, and then unticked.
            var them = new PeerAnnouncement(Guid.NewGuid(), "ED_DT", RemPacket.DefaultPeerDialPort,
                CanSend: true, CanReceive: true, DateTime.UtcNow, IPAddress.Parse("192.168.1.95"));
            var theirEndpoint = new IPEndPoint(them.Address, them.AudioPort);
            bool Connected() => form!.SelectedSendEndpointsForTest().Any(e => e.Address.Equals(them.Address));
            form.SelectPeerByUserForTest(them);
            Check(Connected(), "ticking somebody must connect them, or the untick below proves nothing");

            // The untick, and then their audio arriving again — they have not stopped ticking us.
            var said = new List<string>();
            form.LogForTest.EventTapForTest = line => { lock (said) said.Add(line); };
            try { form.DeselectPeerByUserForTest(them.InstanceId); }
            finally { form.LogForTest.EventTapForTest = null; }
            Check(!Connected(), "unticking must actually untick");
            Check(said.Any(l => l.Contains("peer deselected", StringComparison.Ordinal) && l.Contains("by you", StringComparison.Ordinal)),
                $"and the log must say it was the user's doing, not housekeeping (got: {string.Join(" | ", said)})");
            Check(form.AcceptRefusedForTest.Any(k => k.Contains("192.168.1.95", StringComparison.Ordinal)),
                "and the decision must be remembered against them");

            form.SomeoneWantsToConnectForTest(theirEndpoint, samePassword: true);
            Check(!Connected(), "THE BUG: somebody the user has just unticked must not be ticked back by automatic");
            form.SomeoneWantsToConnectForTest(theirEndpoint, samePassword: true);
            Check(!Connected(), "and not on the next packet either — it is a decision, not a one-off");

            // Ticking them again is the user changing their mind, and it takes the refusal with it.
            form.SelectPeerByUserForTest(them);
            Check(Connected(), "ticking them again must connect them");
            Check(!form.AcceptRefusedForTest.Any(k => k.Contains("192.168.1.95", StringComparison.Ordinal)),
                "and must clear the refusal, or automatic would stay switched off for them for the rest of the run");

            return "on automatic, somebody who ticks us is ticked back — but somebody the user has just unticked stays "
                + "unticked however long they keep ticking us, the untick is logged as the user's own, and ticking "
                + "them again clears it; nothing is sent to the other end to achieve any of it";
        }
        finally
        {
            try { form?.Dispose(); } catch { /* teardown */ }
            try { SetAcceptMode(restoreMode); } catch { /* best effort */ }
            CuePlayer.GloballyMuted = restoreMuted;
        }
    }

    /// <summary>
    /// SOMEBODY ON A SERVER BELONGS IN ONE LIST AT A TIME.
    ///
    /// <para>Ed, 2026-09-21: "in discovered peers on server I see ed_dT even though I'm connected already to ed DT on
    /// server. that's weird and should not happen". The server list used to keep everybody and show a tick, while the
    /// list directly above it drops people the moment you connect. Two lists side by side meaning opposite things.</para>
    ///
    /// <para>And the other half of the same knot: the tick lived in two places at once, so unticking somebody in
    /// Connected peers left them in the server's tick list and this machine put them straight back.</para>
    ///
    /// <para>Last, the same machine reached twice — on the network AND through the server — now says so on both rows.</para>
    /// </summary>
    private static string? ServerPeopleAreInOneListAtATime()
    {
        var restoreMuted = CuePlayer.GloballyMuted;
        CuePlayer.GloballyMuted = true;
        var restoreMode = AppConfig.Load().AcceptPeerConnections;
        MainForm? form = null;
        try
        {
            SetAcceptMode(PeerAcceptMode.Automatic);   // the mode that used to undo the untick
            try { form = new MainForm(null, Profile.NewBlank(), null, null, headless: true); }
            catch (Exception ex) { return MainWindowCouldNotBeBuilt(ex); }

            var relay = new IPEndPoint(IPAddress.Parse("203.0.113.92"), RemPacket.DefaultPort);
            form.ConnectToRelayForTest("remote.example.test", relay);
            var onServer = Guid.NewGuid();
            Feed(form.RelayGroupForTest, relay, RosterPacket([(onServer, "ED_DT", true)], paired: false),
                RelayInbound.Consumed, "a member list with ED_DT on it, ticking us");
            form.SyncRelayPeersListForTest();

            var serverList = form.RelayPeersListForTest;
            Check(serverList.Items.Count == 1, $"ED_DT must be offered in the server list before we tick them ({serverList.Items.Count})");

            form.RelayPeerTickedForTest(0, true);
            form.SyncAllPeerListsForTest();
            form.SyncRelayPeersListForTest();
            Check(form.RelayTickedForTest.Contains(onServer), "ticking them must tick them");
            Check(serverList.Items.Count == 0,
                $"THE BUG: somebody you are connected to must leave the server list, as they leave the list above it (still there: {string.Join(", ", serverList.Items.Cast<object>())})");
            Check(form.ConnectedPeersListForTest.Items.Cast<object>().Any(i => i!.ToString()!.Contains("ED_DT", StringComparison.Ordinal)),
                "and be in Connected peers instead — they have to be somewhere you can untick them");

            // Untick them THERE. The server tick has to go with it, or this machine puts them back.
            var said = new List<string>();
            form.LogForTest.EventTapForTest = line => { lock (said) said.Add(line); };
            try { form.DeselectPeerByUserForTest(onServer); }
            finally { form.LogForTest.EventTapForTest = null; }
            Check(!form.RelayTickedForTest.Contains(onServer),
                "THE BUG: unticking somebody in Connected peers must clear their server tick too");
            Check(said.Any(l => l.Contains("cleared their server tick", StringComparison.Ordinal)),
                $"and say so, because it is two ticks going for one keypress (got: {string.Join(" | ", said)})");

            form.SyncRelayPeersListForTest();
            Check(serverList.Items.Count == 1 && !serverList.GetItemChecked(0),
                "they come back to the server list, unticked, ready to be ticked again");
            form.SyncRelayPeersListForTest();
            form.SyncAllPeerListsForTest();
            Check(!form.RelayTickedForTest.Contains(onServer) && !form.SelectedSendEndpointsForTest().Any(e => e.Equals(relay)),
                "and they must STAY gone — they are still ticking us, and automatic must not undo the untick");

            // The same machine on both routes says so, on both rows.
            form.RelayPeerTickedForTest(0, true);
            var lanSame = new PeerAnnouncement(Guid.NewGuid(), "ED_DT", RemPacket.DefaultPeerDialPort,
                CanSend: true, CanReceive: true, DateTime.UtcNow, IPAddress.Parse("192.168.1.95"));
            form.SelectPeerForTest(lanSame);
            form.SyncAllPeerListsForTest();
            form.UpdateConnectedListLiveStatusForTest();
            var rows = form.ConnectedPeersListForTest.Items.Cast<object>().Select(i => i!.ToString()!).ToList();
            var doubled = rows.Where(r => r.Contains("same machine twice", StringComparison.Ordinal)).ToList();
            Check(doubled.Count == 2,
                $"both rows for one machine must say it is the same machine twice ({doubled.Count} of {rows.Count}: {string.Join(" | ", rows)})");
            Check(doubled.Any(r => r.Contains("on your network", StringComparison.Ordinal))
                && doubled.Any(r => r.Contains("through the server", StringComparison.Ordinal)),
                "and each must name the OTHER way in, so it is obvious which row is which");

            return "somebody you are connected to leaves the server list for Connected peers, unticking them there "
                + "clears the server tick as well and says so, they stay unticked with automatic on, and one machine "
                + "reached both ways says so on both rows";
        }
        finally
        {
            try { form?.Dispose(); } catch { /* teardown */ }
            try { SetAcceptMode(restoreMode); } catch { /* best effort */ }
            CuePlayer.GloballyMuted = restoreMuted;
        }
    }

    /// <summary>
    /// SOMEBODY WHO GOES AWAY MUST LEAVE THE LIST.
    ///
    /// <para>Christopher Wright, issue #31, 2026-09-21: peers discovered on the network never disappear, even with the
    /// other machine switched off, and the only cure was a restart.</para>
    ///
    /// <para>Expiry itself was never broken — a peer is dropped eight seconds after its last announcement. What was
    /// missing is anything to SAY so. The window rebuilt its list only when an announcement arrived describing
    /// something new, and a machine that has been switched off sends nothing; on a two-machine network nobody else is
    /// sending either, so no list was ever asked to rebuild. Expiry is driven by the clock now, from the loop that
    /// announces us, which ticks whether or not anybody else is talking.</para>
    /// </summary>
    private static string? SomebodyWhoGoesAwayLeavesTheList()
    {
        using var discovery = new PeerDiscoveryService("gate");
        var told = 0;
        discovery.PeersChanged += () => Interlocked.Increment(ref told);

        var them = new PeerAnnouncement(Guid.NewGuid(), "ED_DT", RemPacket.DefaultPeerDialPort,
            CanSend: true, CanReceive: true, DateTime.UtcNow, IPAddress.Parse("192.168.1.95"));
        discovery.RecordForTest(them);
        Check(discovery.Peers.Count == 1, $"the peer must be in the list to start with ({discovery.Peers.Count})");
        Check(discovery.GetKnownAddresses(them.InstanceId).Count == 1, "and the address they announced from must be held");

        // Still announcing: nothing goes, and nothing is announced as going.
        var toldBefore = Volatile.Read(ref told);
        // Driven through a turn of the announce loop, which is what runs every second - not the expiry on its own, which
        // stayed green with the loop's call to it deleted (2026-09-24). With no network, the turn announces nothing.
        discovery.AnnounceTickForTest();
        Check(discovery.Peers.Count == 1, "somebody still announcing must not be dropped");
        Check(discovery.Peers.Count == 1 && Volatile.Read(ref told) == toldBefore,
            "and the window must not be told anything, or the list is rebuilt every second and a screen reader is talked over");

        // Now they are switched off. Nothing arrives from anybody; only the clock moves.
        discovery.BackdateForTest(them.InstanceId, TimeSpan.FromSeconds(20));
        toldBefore = Volatile.Read(ref told);
        discovery.AnnounceTickForTest();
        Check(discovery.Peers.Count == 0, $"THE BUG: somebody who has stopped announcing must be dropped by the clock alone, on the loop's next turn ({discovery.Peers.Count} left)");
        Check(Volatile.Read(ref told) == toldBefore + 1,
            $"and the window must be TOLD, exactly once — that is the whole of issue #31 ({Volatile.Read(ref told) - toldBefore} times)");
        Check(discovery.GetKnownAddresses(them.InstanceId).Count == 0,
            "and the addresses they were holding go too, so a dead address is not left allow-listed");

        // And it does not keep saying it.
        toldBefore = Volatile.Read(ref told);
        discovery.AnnounceTickForTest();
        Check(Volatile.Read(ref told) == toldBefore,
            "an empty list must not be reported as changing, over and over, for ever");

        return "a peer still announcing is left alone and reported as nothing; one that has gone quiet is dropped by "
            + "the clock alone, with nobody else sending anything, the window is told exactly once, and the addresses "
            + "it was holding go with it";
    }

    /// <summary>
    /// A SERVER THAT STOPS LISTING ITS PEOPLE LOSES THEM.
    ///
    /// <para>Ed, 2026-09-21, on being shown Christopher's issue: &ldquo;check every single other dialogue like this
    /// where the same problem might happen&rdquo;. This is the one. A member of a group exists only because a member
    /// list said so, and the only place a member was ever removed was on the arrival of a list that left them out. So
    /// a server that went away — crashed, unplugged, off the end of the network — left everybody it had been carrying
    /// in the list for good, and their made-up addresses still routing through it.</para>
    ///
    /// <para>The group already went cold after five seconds without a list. Its people go with it now.</para>
    /// </summary>
    private static string? AServerThatStopsListingItsPeopleLosesThem()
    {
        var relay = new IPEndPoint(IPAddress.Parse("203.0.113.93"), RemPacket.DefaultPort);
        var group = new RelayGroupClient(Guid.NewGuid());
        group.SetIdentity("us", new byte[RelayGroupClient.GroupTagBytes]);
        group.Start((_, _, _) => true);
        try
        {
            group.Connect(relay);
            var them = Guid.NewGuid();
            Feed(group, relay, RosterPacket([(them, "ED_DT", true)], paired: true), RelayInbound.Consumed, "a member list");
            Check(group.Members.Count == 1, $"the member must be there to start with ({group.Members.Count})");
            Check(group.IsInGroup(relay) && group.IsV1Paired(relay), "and the group must be live, with a pair slot too");
            var theirAddress = group.Members[0].Address;
            Check(group.RelayOf(theirAddress) is not null, "and their address must route through the server");

            // A list arriving keeps everything as it is.
            group.TickForTest();
            Check(group.Members.Count == 1 && group.IsInGroup(relay),
                "a group still being listed must not be emptied by the clock");

            // The server goes away. No bye, no error — the lists simply stop.
            group.BackdateRosterForTest(TimeSpan.FromSeconds(10));
            group.TickForTest();
            Check(!group.IsInGroup(relay), "a server whose member lists have stopped must no longer count as a group");
            Check(!group.IsV1Paired(relay), "and must not still claim a pair slot there");
            Check(group.Members.Count == 0,
                $"THE BUG: and the people it was carrying must go with it ({string.Join(", ", group.Members.Select(m => m.Name))})");
            Check(group.RelayOf(theirAddress) is null,
                "and their made-up address must stop routing through it, or audio is still aimed at a server that has gone");
            Check(!group.TryGetMember(theirAddress, out _), "and they must not still be findable by that address");

            // And it comes back: a server restarted, a wifi blip, a laptop lid. Everyone has to come back with it,
            // which only works if the cold group let go of them properly — a member half-remembered is a member who
            // is never listed again, because the roster only files somebody it has not got.
            Feed(group, relay, RosterPacket([(them, "ED_DT", true)], paired: true), RelayInbound.Consumed, "a member list again");
            Check(group.IsInGroup(relay) && group.IsV1Paired(relay), "a server whose lists start again is a group again");
            Check(group.Members.Count == 1 && group.Members[0].Id == them,
                $"THE BUG: and the people on it must come back, not be half-remembered and never listed again ({group.Members.Count} back)");
            Check(group.RelayOf(group.Members[0].Address) is not null, "and route through it again");

            return "while the member lists keep coming nothing is disturbed; once they stop the group goes cold, the "
                + "people it was carrying go with it, and their addresses stop routing through it";
        }
        finally { group.Stop(); }
    }

    /// <summary>
    /// THE SERVER LINE TELLS THE TRUTH.
    ///
    /// <para>Review, 2026-09-23. The line beside the server button counted the ROWS in the server list, and since people
    /// you are connected to left that list (2026-09-21) it said "0 here" while you talked to the only other person there.
    /// And two quite different situations read the same "Connecting..." for ever: a profile with no password, which never
    /// joins anyone because a server groups people by password, and a server that simply isn't answering.</para>
    /// </summary>
    private static string? TheServerLineTellsTheTruth()
    {
        var restoreMuted = CuePlayer.GloballyMuted;
        CuePlayer.GloballyMuted = true;
        var restoreMode = AppConfig.Load().AcceptPeerConnections;
        MainForm? form = null;
        try
        {
            SetAcceptMode(PeerAcceptMode.Manual);   // nothing ticks anybody behind this test
            try { form = new MainForm(null, Profile.NewBlank(), null, null, headless: true); }
            catch (Exception ex) { return MainWindowCouldNotBeBuilt(ex); }

            var said = new List<string>();
            form.LogForTest.EventTapForTest = line => { lock (said) said.Add(line); };
            try
            {
                // No password: the server can never put us with anyone, and the line has to say so rather than wait.
                form.SetProfilePasswordForTest("");
                var relay = new IPEndPoint(IPAddress.Parse("203.0.113.94"), RemPacket.DefaultPort);
                form.ConnectToRelayForTest("remote.example.test", relay);
                form.SyncRelayPeersListForTest();
                Check(form.RelayStatusForTest.Contains("no password", StringComparison.OrdinalIgnoreCase),
                    $"with no password the line must say why nobody will appear, not \"connecting\" for ever ({form.RelayStatusForTest})");
                Check(said.Any(l => l.Contains("relay: status is now", StringComparison.Ordinal) && l.Contains("no password", StringComparison.Ordinal)),
                    $"and the log must record it once, so a report shows what the user was told (got: {string.Join(" | ", said.Where(l => l.Contains("relay:")))})");
                var logged = said.Count(l => l.Contains("relay: status is now", StringComparison.Ordinal));
                form.SyncRelayPeersListForTest();
                form.SyncRelayPeersListForTest();
                Check(said.Count(l => l.Contains("relay: status is now", StringComparison.Ordinal)) == logged,
                    "and only on a change — not a line a second while nothing changes");

                // With a password, a server that has not answered yet is being reached; one that never answers is not.
                form.SetProfilePasswordForTest("garden party");
                form.SyncRelayPeersListForTest();
                Check(form.RelayStatusForTest.StartsWith("Connecting", StringComparison.Ordinal),
                    $"a server not heard from yet, just after connecting, is still being reached ({form.RelayStatusForTest})");
                form.BackdateRelayConnectForTest(MainForm.RelayAnswerGrace + TimeSpan.FromSeconds(1));
                form.SyncRelayPeersListForTest();
                Check(form.RelayStatusForTest.Contains("isn't answering", StringComparison.Ordinal),
                    $"THE BUG: a server that never answers must say so, not \"connecting\" for ever ({form.RelayStatusForTest})");
                Check(said.Any(l => l.Contains("relay: status is now", StringComparison.Ordinal) && l.Contains("isn't answering", StringComparison.Ordinal)),
                    "and that goes in the log too");

                // Now it answers, with two people on our password. Tick one: they leave the server list for Connected
                // peers, and the count must still be two — it is people on the server, not rows in a list.
                var bob = Guid.NewGuid();
                var carol = Guid.NewGuid();
                Feed(form.RelayGroupForTest, relay, RosterPacket([(bob, "Bob", true), (carol, "Carol", true)], paired: false),
                    RelayInbound.Consumed, "a member list with two people");
                form.SyncRelayPeersListForTest();
                Check(form.RelayStatusForTest.Contains("2 here", StringComparison.Ordinal),
                    $"two people on the server must read as two ({form.RelayStatusForTest})");
                form.RelayPeerTickedForTest(form.RelayPeersListForTest.Items.Cast<object>().ToList().FindIndex(i => i.ToString() == "Bob"), true);
                form.SyncAllPeerListsForTest();
                form.SyncRelayPeersListForTest();
                Check(form.RelayPeersListForTest.Items.Count == 1,
                    $"Bob must have left the server list for Connected peers, or this proves nothing ({form.RelayPeersListForTest.Items.Count} rows)");
                Check(form.RelayStatusForTest.Contains("2 here", StringComparison.Ordinal),
                    $"THE BUG: connecting to Bob must not take him out of the count ({form.RelayStatusForTest})");
            }
            finally { form.LogForTest.EventTapForTest = null; }

            return "the server line counts the people on the server, not the rows in its list; with no password it says "
                + "why nobody appears; a server that never answers says so after the grace; each change of state is logged "
                + "once";
        }
        finally
        {
            try { form?.Dispose(); } catch { /* teardown */ }
            try { SetAcceptMode(restoreMode); } catch { /* best effort */ }
            CuePlayer.GloballyMuted = restoreMuted;
        }
    }

    /// <summary>
    /// A SERVER FOUND AT AN ADDRESS KEEPS ITS PORT, AND THE PLUGIN'S LIST SAYS WHICH ROW IS THE SERVER ONE.
    ///
    /// <para>Review, 2026-09-23. Accepting "this address is a server, connect to it as one?" connected to the address
    /// alone, so a server on any port but 47830 was joined where it was not. And the DAW plugin was handed bare names, so
    /// the same machine reached on the network and through a server was two identical rows in its window.</para>
    /// </summary>
    private static string? AServerKeepsItsPortAndThePluginSaysWhichRowIsWhich()
    {
        var onDefault = new IPEndPoint(IPAddress.Parse("203.0.113.95"), RemPacket.DefaultPort);
        var onAnother = new IPEndPoint(IPAddress.Parse("203.0.113.95"), 47833);
        Check(MainForm.RelayEntryFor(onDefault) == "203.0.113.95", "a server on the usual port needs no port written");
        Check(MainForm.RelayEntryFor(onAnother) == "203.0.113.95:47833",
            $"THE BUG: a server on another port must keep it ({MainForm.RelayEntryFor(onAnother)})");
        Check(MainForm.ResolveWithoutLookupForTest(MainForm.RelayEntryFor(onAnother)) is { } back && back.Equals(onAnother),
            "and what is written must connect back to exactly that address and port");

        var restoreMuted = CuePlayer.GloballyMuted;
        CuePlayer.GloballyMuted = true;
        MainForm? form = null;
        try
        {
            try { form = new MainForm(null, Profile.NewBlank(), null, null, headless: true); }
            catch (Exception ex) { return MainWindowCouldNotBeBuilt(ex); }

            var onNetwork = new PeerAnnouncement(Guid.NewGuid(), "ED_DT", RemPacket.DefaultPeerDialPort,
                CanSend: true, CanReceive: true, DateTime.UtcNow, IPAddress.Parse("192.168.1.95"));
            var throughServer = new PeerAnnouncement(Guid.NewGuid(), "ED_DT", RemPacket.DefaultPeerDialPort,
                CanSend: true, CanReceive: true, DateTime.UtcNow, IPAddress.Parse("241.1.2.3"));
            form.SelectPeerForTest(onNetwork);
            form.SelectPeerForTest(throughServer);
            var rows = form.PeerListForPluginsForTest();
            Check(rows.Count == 2, $"both routes must reach the plugin ({rows.Count})");
            var server = rows.Single(r => r.Address.Equals(throughServer.Address)).Name;
            var network = rows.Single(r => r.Address.Equals(onNetwork.Address)).Name;
            Check(server.EndsWith("(on the server)", StringComparison.Ordinal),
                $"THE BUG: the plugin must be told which one is through the server (got \"{server}\")");
            Check(network == "ED_DT", $"and the one on the network keeps its plain name (got \"{network}\")");
            Check(server != network, "so the plugin window never shows two identical rows");

            // The one odd case the old "server as a ticked peer" code still reached: the server's OWN address ticked as a
            // peer while you are also on it. It used to hand the plugin everybody on that server, ticked or not, and the
            // ticked ones twice (review, 2026-09-23). The plugin gets exactly who you ticked now.
            var serverAddress = new IPEndPoint(IPAddress.Parse("203.0.113.98"), RemPacket.DefaultPort);
            form.ConnectToRelayForTest("remote.example.test", serverAddress);
            var ticked = Guid.NewGuid();
            var notTicked = Guid.NewGuid();
            Feed(form.RelayGroupForTest, serverAddress, RosterPacket([(ticked, "Ticked", true), (notTicked, "Not ticked", true)], paired: false),
                RelayInbound.Consumed, "a member list with two people");
            form.SyncRelayPeersListForTest();
            form.RelayPeerTickedForTest(form.RelayPeersListForTest.Items.Cast<object>().ToList().FindIndex(i => i.ToString() == "Ticked"), true);
            form.SelectPeerForTest(new PeerAnnouncement(Guid.NewGuid(), "203.0.113.98", RemPacket.DefaultPeerDialPort,
                CanSend: true, CanReceive: true, DateTime.UtcNow, serverAddress.Address));
            var names = form.PeerListForPluginsForTest().Select(r => r.Name).ToList();
            Check(!names.Any(n => n.StartsWith("Not ticked", StringComparison.Ordinal)),
                $"THE BUG: somebody on the server you have NOT ticked must never reach the plugin ({string.Join(", ", names)})");
            Check(names.Count(n => n.StartsWith("Ticked", StringComparison.Ordinal)) == 1,
                $"and somebody you have ticked reaches it once, not twice ({string.Join(", ", names)})");

            return "a server found at an address is joined on that address's own port; the plugin's peer list marks "
                + "somebody reached through a server, so one machine reached both ways is two different rows";
        }
        finally
        {
            try { form?.Dispose(); } catch { /* teardown */ }
            CuePlayer.GloballyMuted = restoreMuted;
        }
    }

    /// <summary>
    /// ONE COMPUTER IS ONE PERSON ON A SERVER — the app, the service, and every copy of the app on it.
    ///
    /// <para>Review, 2026-09-23; Ed agreed the service should be the same person as the app. The id used to live in each
    /// copy's own settings. The service keeps its settings apart, so it was a different person with the same name, and
    /// everybody had to tick it again whenever it took over. And a copy in a synced folder (RemSound in Dropbox) carried
    /// ONE id to every computer, so two computers would have been the same person and knocked each other off.</para>
    ///
    /// <para>The phone half, same day: a phone or older app the server pairs with the service now gets sound only when the
    /// service accepts people who tick it, like everybody else who ticks it.</para>
    /// </summary>
    private static string? OneComputerIsOnePersonOnAServer()
    {
        // The self-test's throwaway folder covers the computer-wide id as well; prove that first, or this would be
        // deciding who Ed's own computer is.
        var real = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RemSound");
        Check(!string.Equals(Path.GetFullPath(AppConfig.MachineIdentityDirectory), Path.GetFullPath(real), StringComparison.OrdinalIgnoreCase),
            $"a gate run must never use the computer's real server id folder ({AppConfig.MachineIdentityDirectory})");

        var appSettings = AppConfig.UserDataDirectory;
        var elsewhere = Path.Combine(Path.GetTempPath(), "remsound-identity-" + Guid.NewGuid().ToString("N"));
        var serviceSettings = Path.Combine(elsewhere, "service");
        var syncedCopy = Path.Combine(elsewhere, "dropbox-copy");
        Directory.CreateDirectory(serviceSettings);
        Directory.CreateDirectory(syncedCopy);
        try
        {
            var app = AppConfig.LoadOrCreateRelayClientId();
            Check(app != Guid.Empty, "the app must get an id");
            Check(AppConfig.LoadOrCreateRelayClientId() == app, "and the same one every time");
            Check(File.Exists(Path.Combine(AppConfig.MachineIdentityDirectory, AppConfig.MachineIdentityFileName)),
                "and it must be kept for the COMPUTER, not in this copy's settings");

            // The service: settings of its own (as ServiceEntry arranges), and an old id of its own from before — which is
            // exactly how it came to be a different person.
            var stale = Guid.NewGuid();
            AppConfig.SetUserDataDirectoryOverride(serviceSettings);
            File.WriteAllText(Path.Combine(serviceSettings, "global config.json"), $"{{\"RelayClientId\":\"{stale}\"}}");
            var service = AppConfig.LoadOrCreateRelayClientId();
            Check(service == app,
                $"THE BUG: the service must be the SAME person as the app on a server (app {app}, service {service})");
            Check(service != stale, "and an id left in its own settings from before must not win");

            // A copy in a synced folder, carrying the id another computer made: here it is this computer, not that one.
            var otherComputer = Guid.NewGuid();
            AppConfig.SetUserDataDirectoryOverride(syncedCopy);
            File.WriteAllText(Path.Combine(syncedCopy, "global config.json"), $"{{\"RelayClientId\":\"{otherComputer}\"}}");
            Check(AppConfig.LoadOrCreateRelayClientId() == app,
                "THE BUG: a copy whose folder syncs between computers must not carry another computer's id here");
        }
        finally
        {
            AppConfig.SetUserDataDirectoryOverride(appSettings);
            try { Directory.Delete(elsewhere, recursive: true); } catch { /* teardown */ }
        }

        // The real objects agree: the window's server client and the service's.
        var restoreMuted = CuePlayer.GloballyMuted;
        CuePlayer.GloballyMuted = true;
        MainForm? form = null;
        try
        {
            try { form = new MainForm(null, Profile.NewBlank(), null, null, headless: true); }
            catch (Exception ex) { return MainWindowCouldNotBeBuilt(ex); }
            Check(form.RelayGroupForTest.ClientId == AppConfig.LoadOrCreateRelayClientId(),
                "the window must join servers as this computer");
            var said = new List<string>();
            form.LogForTest.EventTapForTest = line => { lock (said) said.Add(line); };
            try { form.ConnectToRelayForTest("remote.example.test", new IPEndPoint(IPAddress.Parse("203.0.113.96"), RemPacket.DefaultPort)); }
            finally { form.LogForTest.EventTapForTest = null; }
            var shortId = form.RelayGroupForTest.ClientId.ToString("N")[..8];
            Check(said.Any(l => l.Contains("connecting to the relay", StringComparison.Ordinal) && l.Contains(shortId, StringComparison.Ordinal)),
                $"and the log must say which id it joined as, so the app's log and the service's can be compared (got: {string.Join(" | ", said.Where(l => l.Contains("relay")))})");
        }
        finally
        {
            try { form?.Dispose(); } catch { /* teardown */ }
            CuePlayer.GloballyMuted = restoreMuted;
        }

        // If the computer's folder cannot be used, the copy's own settings, as before — and steadily the same.
        var blocked = Path.Combine(Path.GetTempPath(), "remsound-identity-blocked-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(blocked, "a file where a folder should be");
        var restoreMachine = AppConfig.MachineIdentityDirectory;
        try
        {
            AppConfig.SetMachineIdentityOverride(Path.Combine(blocked, "machine"));
            var fallback = AppConfig.LoadOrCreateRelayClientId();
            Check(fallback != Guid.Empty && AppConfig.LoadOrCreateRelayClientId() == fallback,
                "when the computer's folder cannot be used, the copy's own id must still work, and stay the same");
        }
        finally
        {
            AppConfig.SetMachineIdentityOverride(restoreMachine);
            try { File.Delete(blocked); } catch { /* teardown */ }
        }

        // The phone paired through the server follows the Accept tick, like anybody else who ticks the service.
        var nobody = Array.Empty<RelayGroupClient.Member>();
        Check(!ServiceNetworkPresence.WhoTheServiceTicks([], nobody, acceptAutomatically: false).PairPartner,
            "THE BUG: with Accept off, a phone the server pairs with the service must get nothing");
        Check(ServiceNetworkPresence.WhoTheServiceTicks([], nobody, acceptAutomatically: true).PairPartner,
            "and with Accept on, it gets the service's sound like anybody else who ticks it");
        Check(ServiceNetworkPresence.WhoTheServiceTicks([], nobody, acceptAutomatically: false, pairTickedInProfile: true).PairPartner,
            "and a profile that ticked the phone-or-older-app row reaches it with Accept off, as it reaches anyone else it names (2026-09-24)");
        var root = FindSourceRoot();
        if (root is not null)
        {
            var source = File.ReadAllText(Path.Combine(root, "src", "RemSound.App", "ServiceNetworkPresence.cs"));
            Check(!source.Contains("pairPartner: true", StringComparison.Ordinal),
                "and nothing in the service may tick the phone regardless");
        }

        return "the app, the service and a copy from a synced folder are one person on a server, whatever their own "
            + "settings held; a gate run never touches the real id; the window's log names the id it joined as; the "
            + "copy's own id still works if the computer's folder can't be used; and the service's phone follows Accept";
    }

    private static void SetAcceptMode(PeerAcceptMode mode)
    {
        var cfg = AppConfig.Load();
        cfg.AcceptPeerConnections = mode;
        cfg.Save();
    }

    /// <summary>
    /// HEARTBEATS THROUGH A RELAY GROUP.
    ///
    /// <para>In a group the relay itself never answers a ping; the people behind it do, from their own member addresses,
    /// and everyone's pongs reach everyone. A member's pong to OUR ping must count as the relay answering; a pong carrying
    /// someone else's timestamp must not count at all, or the round trip shown would be nonsense.</para>
    /// </summary>
    private static string? AuditRelayGroupHeartbeats()
    {
        var relay = new IPEndPoint(IPAddress.Parse("203.0.113.8"), RemPacket.DefaultPort);
        var member = new IPEndPoint(IPAddress.Parse("240.0.0.9"), RemPacket.DefaultPort);
        var pings = new List<byte[]>();
        using var heartbeat = new HeartbeatService();
        heartbeat.SendTransport = (data, length, _) => { lock (pings) pings.Add(data[..length]); return true; };
        heartbeat.RelayOfMember = address => address.Equals(member) ? relay : null;
        heartbeat.SetTrackedPeers([relay]);
        heartbeat.Start();
        Check(WaitUntil(() => { lock (pings) return pings.Count > 0; }, 4000), "the heartbeat must ping the relay");
        byte[] ping;
        lock (pings) ping = pings[^1];
        Check(RemPacket.TryReadHeartbeat(ping.AsSpan(RemPacket.HeaderSize), out _, out var ourTick), "our ping must be readable");

        static byte[] Pong(long tick)
        {
            var packet = new byte[RemPacket.HeaderSize + RemPacket.HeartbeatPayloadSize];
            RemPacket.WriteHeader(packet, RemPacketType.Heartbeat, 0xFFFF, 1);
            RemPacket.WriteHeartbeatPayload(packet.AsSpan(RemPacket.HeaderSize), HeartbeatKind.Pong, tick);
            return packet;
        }

        var theirs = Pong(ourTick + 987_654);
        heartbeat.HandleInjectedPacket(theirs, theirs.Length, member);
        Check(heartbeat.GetAllPeerHealth().Single().AgeOfLastPong is null,
            "a pong answering someone else's ping (another member's timestamp, fanned out by the group) must not count");
        var ours = Pong(ourTick);
        heartbeat.HandleInjectedPacket(ours, ours.Length, member);
        var health = heartbeat.GetAllPeerHealth().Single();
        Check(health.AudioEndpoint.Equals(relay) && health.AgeOfLastPong is not null && health.RttMs is not null,
            "a group member's pong to our own ping must count as the relay answering, with a round trip");
        return "a member's pong to our ping counts for the relay; a pong carrying someone else's timestamp is ignored";
    }

    /// <summary>
    /// THE APP AND THE SEND-ONLY SERVICE BOTH TAKE PART IN RELAY GROUPS.
    ///
    /// <para>Each must route what it sends through its relay group, hand what arrives on its sending socket to the group
    /// first, answer the relay's address check from that socket (the service doing so at all is new: an enforcing relay
    /// would have shut it out), and keep the group told who it sends to and under which password.</para>
    ///
    /// <para>Driven, not read (2026-09-28). This was twenty-two lines of source matched word for word: a harmless rename
    /// broke it and a matching line in dead code passed, on the premise that neither side could be started here. Both can.
    /// The real service host runs with a server in its profile against a stand-in relay on loopback that speaks the
    /// relay's own format and, as the relay does for a group, lists nobody until their address check has come back. The
    /// real window, headless, loads a profile that names a server and goes to another stand-in through its own sending
    /// socket. Only three lines are still read, from the one method a headless window cannot run - <c>Connect</c>, which
    /// takes the real port: the group starting on the socket, the heartbeat counting a member's pong for their relay, and
    /// the hook that hands an address check to the echo driven here.</para>
    /// </summary>
    private static string? AuditAppAndServiceTakePartInRelayGroups()
    {
        var root = FindSourceRoot();
        if (root is null) return Skip("the source tree is not reachable (set REMSOUND_SOURCE_ROOT, as run-tests.ps1 does)");
        string? deviceId;
        try { deviceId = AudioDeviceCatalog.LoadOutputs().FirstOrDefault(o => o.DeviceId is not null)?.DeviceId; }
        catch (Exception ex) { return Skip("could not enumerate outputs: " + ex.Message); }
        if (deviceId is null) return Skip("no usable output device for the service to capture from");

        const string password = "selftest-relay-groups-both";
        var fingerprint = Require(RemSoundCrypto.ForPlainPassword(password).Fingerprint, "a password must have a fingerprint");
        var service = TheServiceTakesPartInItsRelayGroup(deviceId, password, fingerprint);
        var window = TheWindowTakesPartInItsRelayGroup(password, fingerprint);

        // What a headless window cannot run: Connect, which takes the real port. Read from that method's own code - comments
        // and strings taken out, spacing ignored - so a line left in a comment, or in some other method, does not pass.
        var connect = CodeOnly(MethodBodyIn(File.ReadAllText(Path.Combine(root, "src", "RemSound.App", "MainForm.cs")), "private void Connect()"));
        Check(connect.Length > 0, "MainForm's Connect() was not found, so the three lines it must hold would be checked against nothing");
        var missing = new List<string>();
        void Need(string code, string what) { if (!Squeezed(connect).Contains(Squeezed(code), StringComparison.Ordinal)) missing.Add(what); }
        Need("relayGroup.Start(sender.SendRaw);", "Connect must start the relay group on the raw socket - the start this step makes by hand");
        Need("heartbeatService.RelayOfMember = relayGroup.RelayOf;", "Connect's heartbeat must count a member's pong for their relay");
        Need("receiver.OnAddrCheckReceived = OnAddrCheckArrived;", "Connect must hand a relay's address check to the echo this step drives");
        Check(missing.Count == 0, string.Join(" | ", missing));
        return $"{service}; {window}; and Connect starts the group, counts a member's pong and hooks the echo";

        static string Squeezed(string text) => string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
    }

    /// <summary>The service's half: the real host, with a server in its profile, against a stand-in relay.</summary>
    private static string TheServiceTakesPartInItsRelayGroup(string deviceId, string password, byte[] fingerprint)
    {
        using var relay = StandInRelay.OnOnePort(IPAddress.Loopback)[0];
        var tickedInProfile = Guid.NewGuid();
        var ticksUs = Guid.NewGuid();
        var hasNot = Guid.NewGuid();
        relay.Others = [(ticksUs, "Ticked the service", true), (hasNot, "Has not", false)];
        relay.Paired = true;   // and a phone or older app waits in the relay's ordinary pair slots, paired with the service
        var profile = new Profile
        {
            Title = "selftest-relay-groups",
            WasapiSendMode = "devices",
            Password = RemSoundCrypto.Obfuscate(password),
            RelayServer = $"127.0.0.1:{relay.Endpoint.Port}",
            RelayConnectOnStart = true,
            RelayPairPartnerTicked = true,
        };
        profile.SelectedWasapiSendOutputs.Add(deviceId);
        profile.RelayTickedIds.Add(tickedInProfile.ToString("D"));

        var restorePresencePort = ServiceSendHost.PresencePortForTest;
        var restoreAccept = ServiceStore.LoadAcceptRelayConnectionsAutomatically();
        ServiceSendHost.PresencePortForTest = FreeUdpPort();
        var lines = new ConcurrentQueue<string>();
        var host = new ServiceSendHost(() => profile, lines.Enqueue);
        try
        {
            var me = ServiceNetworkPresence.ServiceRelayClientId();

            // 1. Left to its profile, as it is by default: it reaches exactly who the profile names - and the phone the
            // relay pairs with it, because the profile ticked that row.
            ServiceStore.SaveAcceptRelayConnectionsAutomatically(false);
            Check(host.ApplyProfile(profile), $"premise: the service must start sending with a server in its profile (it said: {string.Join(" | ", lines.TakeLast(4))})");
            // Its first hello goes as it starts, not a turn of the group's one-second timer later (measured 1,054 and 1,056 ms
            // before 2026-09-28) - waited for here without turning the timer by hand.
            Check(WaitUntil(() => relay.HellosSince(0).Any(h => h.ClientId == me), 900),
                $"THE FIRST HELLO: the service must say hello to its server as it starts, not a second later ({relay.Describe()})");
            var hello = ServiceHelloAt(relay, host, me, since: 0);
            Check(hello.Name == Environment.MachineName && hello.Tag.AsSpan().SequenceEqual(fingerprint),
                $"THE HELLO: the service must join the group for its password, under this computer's name (it said it was \"{hello.Name}\", "
                + $"tag {Convert.ToHexString(hello.Tag)})");
            Check(hello.Ticked is [var named] && named == tickedInProfile,
                $"and tell the relay exactly who its profile ticked there ({StandInRelay.Describe(hello.Ticked)})");
            Check(WaitUntil(() => relay.Proved(hello.From), 5000),
                $"THE ECHO: the service must send the relay's address check back, from the socket its hello came from ({hello.From}); "
                + "a relay that enforces the check lists nobody who does not, and hears nothing from them");
            var group = Require(host.PresenceForTest.RelayGroupForTest, "the running service must have a relay group");
            Check(WaitUntil(() => group.IsInGroup(relay.Endpoint), 5000),
                "THE INBOUND PATH: what arrives on the service's sending socket must go to its relay group first - the relay's list, "
                + "sent there once the address check came back, must put the service in the group");
            Check(WaitUntil(() => relay.Count(a => a.IsGroupFramed(me, RemPacketType.Audio)) > 0, 5000),
                $"THE ROUTING: once the relay lists it, the service's audio must go to the relay group-framed, with its own id ({relay.Describe()})");
            var framedFrom = relay.IndexOf(a => a.IsGroupFramed(me, RemPacketType.Audio));
            Check(WaitUntil(() => relay.CountSince(framedFrom, a => a.IsOrdinary(RemPacketType.Audio) && a.From.Equals(hello.From)) >= 5, 3000),
                "THE PHONE: with the phone the relay pairs it with ticked in its profile, the service's audio must also go to the relay in "
                + $"ordinary form after it joined the group - the only form a phone reads ({relay.CountSince(framedFrom, a => a.IsOrdinary(RemPacketType.Audio))} such packets)");
            Check(WaitUntil(() => group.Members.Any(m => m.Id == ticksUs && m.TicksUs), 3000),
                $"premise: the relay's list must have reached the service's group ({string.Join(", ", group.Members.Select(m => m.Name))})");
            var ticksNow = StandInRelay.ReadHello(group.HelloForTest(), new IPEndPoint(IPAddress.Loopback, 0))?.Ticked;
            Check(ticksNow is [var stillNamed] && stillNamed == tickedInProfile,
                $"left to its profile, somebody who ticks the service on the relay must not be ticked back ({StandInRelay.Describe(ticksNow)})");

            // A member's pong to the service's own ping, through the relay, counts as the relay answering. Nothing else here
            // answers a ping, so without the member-to-relay mapping the relay stays unheard.
            Check(host.PresenceForTest.PeerHealthSnapshot().Any(h => h.AudioEndpoint.Equals(relay.Endpoint) && h.AgeOfLastPong is null),
                "premise: the service must track the relay, and nothing may have answered its pings yet");
            long tick = 0;
            Check(WaitUntil(() => relay.LatestPingTick(hello.From) is { } t && (tick = t) != 0, 3000), "premise: the service must ping its relay");
            relay.SendAsMember(ticksUs, RemPacketType.Heartbeat, StandInRelay.Pong(tick), hello.From);
            Check(WaitUntil(() => host.PresenceForTest.PeerHealthSnapshot().Any(h => h.AudioEndpoint.Equals(relay.Endpoint) && h.AgeOfLastPong is not null), 3000),
                "THE HEARTBEAT: a group member's pong to the service's own ping, through the relay, must count as the relay answering");

            // 2. Set to accept whoever ticks it: somebody the relay's list says has ticked the service is ticked back the moment
            // the list says so - and nobody who has not. It goes away and comes back to do it, saying goodbye as it goes.
            var byes = relay.Count(a => a.IsBye(me));
            host.Suspend("self-test: accepting whoever ticks it now");
            Check(WaitUntil(() => relay.Count(a => a.IsBye(me)) > byes, 3000),
                "THE GOODBYE: a service that stops must tell its relay at once, so the group sees it leave");
            ServiceStore.SaveAcceptRelayConnectionsAutomatically(true);
            var mark = relay.Mark;
            Check(host.ApplyProfile(profile), "premise: the service must start sending again");
            var again = ServiceHelloAt(relay, host, me, since: mark);
            Check(WaitUntil(() => relay.Proved(again.From), 5000), "THE ECHO: and prove its address again, as the relay forgot it on the goodbye");
            Check(WaitUntil(() => relay.HellosSince(mark).Any(h => h.ClientId == me && h.Ticked?.Contains(ticksUs) == true), 5000),
                "THE LIST CHANGING: set to accept whoever ticks it, the service must tick back somebody the relay's list says has ticked it, "
                + $"and tell the relay at once ({StandInRelay.Describe(relay.HellosSince(mark).LastOrDefault(h => h.ClientId == me)?.Ticked)})");
            var latest = relay.HellosSince(mark).Last(h => h.ClientId == me && h.Ticked?.Contains(ticksUs) == true);
            Check(latest.Ticked!.Length == 2 && latest.Ticked.Contains(tickedInProfile) && !latest.Ticked.Contains(hasNot),
                $"and still the people its profile names, and nobody who has not ticked it ({StandInRelay.Describe(latest.Ticked)})");
            return "the service joins its server's group as this computer on its password, telling it who the profile ticked; echoes the "
                 + "address check from its sending socket; sends group-framed (and in ordinary form to the phone its profile ticked); "
                 + "counts a member's pong for the relay; says goodbye; and, set to, ticks back whoever the relay's list says ticked it";
        }
        finally
        {
            host.Dispose();
            try { ServiceStore.SaveAcceptRelayConnectionsAutomatically(restoreAccept); } catch { /* the run's own store */ }
            ServiceSendHost.PresencePortForTest = restorePresencePort;
        }
    }

    /// <summary>The first hello from <paramref name="me"/> the relay has had since <paramref name="since"/>. A relay group says
    /// its first hello on the next turn of its one-second timer; a turn by hand says the same hello at once.</summary>
    private static StandInRelay.Hello ServiceHelloAt(StandInRelay relay, ServiceSendHost host, Guid me, int since)
    {
        StandInRelay.Hello? hello = null;
        Check(WaitUntil(() =>
            {
                host.PresenceForTest.RelayGroupForTest?.TickForTest();
                return (hello = relay.HellosSince(since).FirstOrDefault(h => h.ClientId == me)) is not null;
            }, 5000),
            $"THE HELLO: the service must say hello to the server its profile names ({relay.Describe()})");
        return hello!;
    }

    /// <summary>The window's half: the real window, headless, loading a profile that names a server, against a stand-in relay
    /// that lists people without waiting for their address check, as the relay's --v2-watch-only does - a headless window never
    /// runs Connect, which is what hooks the echo up (that hook is read from the source; the echo itself is driven here).</summary>
    private static string TheWindowTakesPartInItsRelayGroup(string password, byte[] fingerprint)
    {
        var restoreMuted = CuePlayer.GloballyMuted;
        CuePlayer.GloballyMuted = true;
        using var relay = StandInRelay.OnOnePort(IPAddress.Loopback)[0];
        relay.WatchOnly = true;
        var member = Guid.NewGuid();
        relay.Others = [(member, "Somebody on the server", true)];
        MainForm? form = null;
        try
        {
            var profile = Profile.NewBlank();
            profile.Password = RemSoundCrypto.Obfuscate(password);
            profile.RelayServer = $"127.0.0.1:{relay.Endpoint.Port}";
            profile.RelayConnectOnStart = true;
            profile.RelayTickedIds.Add(member.ToString("D"));
            try { form = new MainForm(null, profile, null, null, headless: true); }
            catch (Exception ex) { return MainWindowCouldNotBeBuilt(ex); }

            // Loading the profile connects to its server and puts back who was ticked there; saving keeps both.
            var saved = form.ApplyThenCaptureForTest(profile);
            Check(relay.Endpoint.Equals(form.RelayGroupForTest.ConnectedRelay),
                $"THE PROFILE: loading a profile that names a server must connect to it (connected to {form.RelayGroupForTest.ConnectedRelay?.ToString() ?? "nothing"})");
            Check(saved.RelayServer == profile.RelayServer && saved.RelayConnectOnStart && saved.RelayTickedIds.SequenceEqual([member.ToString("D")]),
                $"THE SAVE: saving must keep the server, that it connects on start, and who was ticked there ({saved.RelayServer}, "
                + $"{saved.RelayConnectOnStart}, {string.Join(",", saved.RelayTickedIds)})");
            // The password's key, as a running copy works it out before anything arrives; the relay group takes it as its tag.
            Require(typeof(MainForm).GetMethod("RecomputeAudioCrypto", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic),
                "MainForm.RecomputeAudioCrypto not found").Invoke(form, null);

            // What Connect does, and a headless window never runs (it takes the real port): start the group on the sending
            // socket. From here on everything is the window's own.
            var me = form.RelayGroupForTest.ClientId;
            form.RelayGroupForTest.Start(form.SenderForTest.SendRaw);
            StandInRelay.Hello? hello = null;
            Check(WaitUntil(() =>
                {
                    form.RelayGroupForTest.TickForTest();
                    return (hello = relay.HellosSince(0).FirstOrDefault(h => h.ClientId == me)) is not null;
                }, 5000),
                $"THE HELLO: the window must say hello to its server ({relay.Describe()})");
            Check(hello!.From.Port == form.SenderForTest.LocalPortForTest,
                $"from its sending socket (port {form.SenderForTest.LocalPortForTest}), where the relay's replies come back (it came from {hello.From})");
            Check(hello.Tag.AsSpan().SequenceEqual(fingerprint) && hello.Name == Environment.MachineName,
                $"THE PASSWORD: the window's hello must carry its password's fingerprint as the group tag, under this computer's name (tag "
                + $"{Convert.ToHexString(hello.Tag)}, as \"{hello.Name}\")");
            Check(hello.Ticked is [var named] && named == member,
                $"and the person its profile ticked there ({StandInRelay.Describe(hello.Ticked)})");

            // The relay's list comes back to the sending socket, and only the relay group reading it puts the window in the group.
            Check(WaitUntil(() => form.RelayGroupForTest.IsInGroup(relay.Endpoint), 5000),
                "THE INBOUND PATH: what arrives on the window's sending socket must go to its relay group first - the relay's list, "
                + "sent there, must put it in the group");
            var audio = PlainPacket(RemPacketType.Audio, 7, [1, 2, 3, 4, 5]);
            form.SenderForTest.SendVia(audio, audio.Length, relay.Endpoint);
            Check(WaitUntil(() => relay.Count(a => a.IsGroupFramed(me, RemPacketType.Audio)) > 0, 3000),
                $"THE ROUTING: what the window sends to its server must go group-framed, with its own id ({relay.Describe()})");
            var listed = form.RelayGroupForTest.Members.Single(m => m.Id == member);
            Check(relay.Endpoint.Equals(form.ReceiverForTest.RelayOfMember?.Invoke(listed.Address)),
                "THE RECEIVER: the window's receiver must ask the relay group which server a member is behind, to let them in with it");

            // Unticking them in the list tells the relay at once.
            form.SyncRelayPeersListForTest();
            var row = Enumerable.Range(0, form.RelayPeersListForTest.Items.Count)
                .First(i => form.RelayPeersListForTest.Items[i]!.ToString()!.Contains("Somebody on the server", StringComparison.Ordinal));
            var mark = relay.Mark;
            form.RelayPeerTickedForTest(row, false);
            Check(WaitUntil(() => relay.HellosSince(mark).Any(h => h.ClientId == me && h.Ticked is { Length: 0 }), 3000),
                $"THE TICKS: unticking somebody on the server must tell the relay at once ({StandInRelay.Describe(relay.HellosSince(mark).LastOrDefault(h => h.ClientId == me)?.Ticked)})");

            // A relay's address check, as the window's receiver hands it over: sent back from the sending socket, exactly as it came.
            form.AddrCheckArrivedForTest(relay.AddrCheckPacket(), relay.Endpoint);
            Check(WaitUntil(() => relay.Proved(hello.From), 3000),
                "THE ECHO: the window must send a relay's address check back from its sending socket, exactly as it came");

            var byes = relay.Count(a => a.IsBye(me));
            form.DisconnectFromRelayForTest();
            Check(WaitUntil(() => relay.Count(a => a.IsBye(me)) > byes, 3000), "THE GOODBYE: leaving the server must tell it at once");
            return "the window loads a server from its profile and saves it back, says hello from its sending socket with its password's "
                 + "tag and its ticks, is put in the group by what comes back there, sends group-framed, lets its receiver ask who is "
                 + "behind a member, tells the relay of an untick at once, echoes the address check and says goodbye";
        }
        finally
        {
            try { form?.Dispose(); } catch { /* teardown */ }
            CuePlayer.GloballyMuted = restoreMuted;
        }
    }

    /// <summary>The text of a method's body, found by its signature and brace-matched; empty when there is no such method.</summary>
    private static string MethodBodyIn(string source, string signature)
    {
        var at = source.IndexOf(signature, StringComparison.Ordinal);
        if (at < 0) return "";
        var open = source.IndexOf('{', at);
        if (open < 0) return "";
        var depth = 0;
        for (var i = open; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}' && --depth == 0) return source[open..(i + 1)];
        }
        return "";
    }

    /// <summary>
    /// A relay on a loopback address, for a test to talk to: it speaks the relay's own format (server/remsound-relay.py),
    /// written with the relay's own numbers rather than the client's constants, so a client that drifted from the relay
    /// would disagree with this too.
    ///
    /// <para>As the relay does for its groups: a hello from an address that has not proved itself is answered with an address
    /// check - a random cookie, in ordinary framing - and nothing else. Once the cookie comes back from that address the
    /// member list goes to it, listing it and anyone the test adds, in answer to that and every later hello. A goodbye
    /// forgets it, so it must prove itself again. <see cref="WatchOnly"/> lists people without the proof, as the relay's
    /// --v2-watch-only does. It never sends anything unasked, so falling silent is one switch, <see cref="Answering"/>.</para>
    ///
    /// <para>Everything that arrives is kept (the first bytes of it), so a test can say what reached the relay, in which
    /// framing, from whom and from where.</para>
    /// </summary>
    private sealed class StandInRelay : IDisposable
    {
        // The relay's own numbers (remsound-relay.py): header lengths, the lobby's field sizes, and its packet types.
        private const int V1HeaderLen = 12, V2HeaderLen = 28, ClientIdLen = 16, NameBytes = 32, TagBytes = 8, CookieLen = 16;
        private const byte V1 = 1, V2 = 2, TypeHello = 6, TypeRoster = 7, TypeBye = 9, TypeAddrCheck = 10;
        private const byte MemberFlagTicksYou = 0x01, RosterFlagV1Paired = 0x01;
        private static ReadOnlySpan<byte> Magic => "RMND"u8;

        /// <summary>One packet as it arrived: its framing, its type, the sender's id when group-framed, the start of its payload.</summary>
        public sealed record Arrival(byte Version, byte Type, Guid? ClientId, byte[] Payload, IPEndPoint From)
        {
            public bool IsGroupFramed(Guid client, RemPacketType type) => Version == V2 && ClientId == client && Type == (byte)type;
            public bool IsOrdinary(RemPacketType type) => Version == V1 && Type == (byte)type;
            public bool IsBye(Guid client) => Version == V2 && ClientId == client && Type == TypeBye;
        }

        /// <summary>A hello as the relay reads one: whose, their name, their group tag, and who they have ticked (null for no
        /// list at all, which the relay reads as everyone).</summary>
        public sealed record Hello(Guid ClientId, string Name, byte[] Tag, Guid[]? Ticked, IPEndPoint From);

        private readonly UdpClient socket;
        private readonly Thread listener;
        private readonly object gate = new();
        private readonly List<Arrival> arrivals = [];
        private readonly List<Hello> hellos = [];
        private readonly Dictionary<IPEndPoint, Hello> lastHello = new();
        private readonly HashSet<IPEndPoint> proved = [];
        private readonly byte[] cookie = System.Security.Cryptography.RandomNumberGenerator.GetBytes(CookieLen);
        private volatile bool closed;

        public IPEndPoint Endpoint { get; }

        /// <summary>False: hear everything and answer nothing, as a relay that has gone quiet.</summary>
        public volatile bool Answering = true;

        /// <summary>List people without waiting for their address check, as the relay's --v2-watch-only does.</summary>
        public volatile bool WatchOnly;

        /// <summary>Whether the relay says a phone or older app holds a pair slot beside whoever it sends the list to.</summary>
        public volatile bool Paired;

        /// <summary>Others in the group, listed beside whoever the list goes to, and whether each has ticked them.</summary>
        public (Guid Id, string Name, bool TicksYou)[] Others { get; set; } = [];

        private StandInRelay(UdpClient socket)
        {
            this.socket = socket;
            Endpoint = (IPEndPoint)socket.Client.LocalEndPoint!;
            listener = new Thread(Listen) { IsBackground = true, Name = $"gate: stand-in relay {Endpoint}" };
            listener.Start();
        }

        /// <summary>One stand-in on each address, all on one port: a server that moves keeps its port and changes its address.</summary>
        public static StandInRelay[] OnOnePort(params IPAddress[] addresses)
        {
            for (var attempt = 0; ; attempt++)
            {
                var port = FreeUdpPort();
                var bound = new List<UdpClient>();
                try
                {
                    foreach (var address in addresses) bound.Add(new UdpClient(new IPEndPoint(address, port)));
                    return bound.Select(s => new StandInRelay(s)).ToArray();
                }
                catch (SocketException) when (attempt < 20)
                {
                    foreach (var s in bound) s.Dispose();   // taken on one of the addresses: try another port
                }
            }
        }

        private void Listen()
        {
            while (!closed)
            {
                var from = new IPEndPoint(IPAddress.Any, 0);
                byte[] data;
                try { data = socket.Receive(ref from); }
                catch (SocketException) { if (closed) return; continue; }   // the close, or a reset from a port that has gone
                catch (ObjectDisposedException) { return; }
                try { Take(data, from); }
                catch (Exception) { /* a stand-in never takes the test down with it; what it heard is already kept */ }
            }
        }

        private void Take(byte[] data, IPEndPoint from)
        {
            if (data.Length < 6 || !data.AsSpan(0, 4).SequenceEqual(Magic)) return;
            var version = data[4];
            var type = data[5];
            Guid? id = version == V2 && data.Length >= V2HeaderLen ? new Guid(data.AsSpan(V1HeaderLen, ClientIdLen), bigEndian: true) : null;
            var payloadAt = Math.Min(data.Length, version == V2 ? V2HeaderLen : V1HeaderLen);
            var payload = data.AsSpan(payloadAt, Math.Min(data.Length - payloadAt, 128)).ToArray();
            lock (gate) arrivals.Add(new Arrival(version, type, id, payload, from));

            if (version == V1 && type == TypeAddrCheck)
            {
                // The cookie coming home: that address really receives.
                if (data.Length < V1HeaderLen + CookieLen || !data.AsSpan(V1HeaderLen, CookieLen).SequenceEqual(cookie)) return;
                Hello? waiting;
                bool fresh;
                lock (gate) { fresh = proved.Add(from); lastHello.TryGetValue(from, out waiting); }
                // Listed the moment it proves itself, as the relay sends its list again at once when a member is verified.
                if (fresh && Answering && waiting is not null) SendRoster(waiting);
                return;
            }
            if (version == V2 && type == TypeHello && ReadHello(data, from) is { } hello)
            {
                bool isProved;
                lock (gate) { hellos.Add(hello); lastHello[from] = hello; isProved = proved.Contains(from); }
                if (!Answering) return;
                if (WatchOnly || isProved) SendRoster(hello);
                else Send(AddrCheckPacket(), from);
                return;
            }
            if (version == V2 && type == TypeBye)
            {
                lock (gate) { proved.Remove(from); lastHello.Remove(from); }
            }
        }

        /// <summary>Read a hello as the relay does: the name, then the group tag, then (when there is one) a count and that many
        /// ticked ids.</summary>
        public static Hello? ReadHello(byte[] data, IPEndPoint from)
        {
            if (data.Length < V2HeaderLen + NameBytes || data[4] != V2 || data[5] != TypeHello) return null;
            var id = new Guid(data.AsSpan(V1HeaderLen, ClientIdLen), bigEndian: true);
            var body = data.AsSpan(V2HeaderLen);
            var nameField = body[..NameBytes];
            var end = nameField.IndexOf((byte)0);
            var name = System.Text.Encoding.UTF8.GetString(end < 0 ? nameField : nameField[..end]).Trim();
            var tagEnd = NameBytes + TagBytes;
            var tag = body.Length >= tagEnd ? body[NameBytes..tagEnd].ToArray() : [];
            Guid[]? ticked = null;
            if (body.Length > tagEnd)
            {
                var count = body[tagEnd];
                var ids = new List<Guid>();
                for (var i = 0; i < count && tagEnd + 1 + (i + 1) * ClientIdLen <= body.Length; i++)
                    ids.Add(new Guid(body.Slice(tagEnd + 1 + i * ClientIdLen, ClientIdLen), bigEndian: true));
                ticked = ids.ToArray();
            }
            return new Hello(id, name, tag, ticked, from);
        }

        /// <summary>The member list for whoever said this hello: them, the others, and the pair flag.</summary>
        private void SendRoster(Hello to)
        {
            var others = Others;
            var entry = ClientIdLen + NameBytes + 1;
            var packet = new byte[V2HeaderLen + 1 + (1 + others.Length) * entry + 1];
            Magic.CopyTo(packet);
            packet[4] = V2;
            packet[5] = TypeRoster;   // stream, sequence and the relay's own id (all zeros) stay zero
            var at = V2HeaderLen;
            packet[at++] = (byte)(1 + others.Length);
            void Entry(Guid id, string name, bool ticksYou)
            {
                id.TryWriteBytes(packet.AsSpan(at, ClientIdLen), bigEndian: true, out _);
                var encoded = System.Text.Encoding.UTF8.GetBytes(name);
                encoded.AsSpan(0, Math.Min(encoded.Length, NameBytes)).CopyTo(packet.AsSpan(at + ClientIdLen));
                packet[at + ClientIdLen + NameBytes] = ticksYou ? MemberFlagTicksYou : (byte)0;
                at += entry;
            }
            Entry(to.ClientId, to.Name, false);
            foreach (var (id, name, ticksYou) in others) Entry(id, name, ticksYou);
            packet[at] = Paired ? RosterFlagV1Paired : (byte)0;
            Send(packet, to.From);
        }

        /// <summary>This relay's address check: the ordinary header and its cookie.</summary>
        public byte[] AddrCheckPacket()
        {
            var packet = new byte[V1HeaderLen + CookieLen];
            Magic.CopyTo(packet);
            packet[4] = V1;
            packet[5] = TypeAddrCheck;
            cookie.CopyTo(packet, V1HeaderLen);
            return packet;
        }

        /// <summary>A group member's packet as the relay forwards it: group-framed, with that member's id.</summary>
        public void SendAsMember(Guid member, RemPacketType type, byte[] payload, IPEndPoint to)
        {
            var packet = new byte[V2HeaderLen + payload.Length];
            Magic.CopyTo(packet);
            packet[4] = V2;
            packet[5] = (byte)type;
            member.TryWriteBytes(packet.AsSpan(V1HeaderLen, ClientIdLen), bigEndian: true, out _);
            payload.CopyTo(packet, V2HeaderLen);
            Send(packet, to);
        }

        /// <summary>A heartbeat pong's payload answering the ping stamped <paramref name="tick"/>.</summary>
        public static byte[] Pong(long tick)
        {
            var payload = new byte[RemPacket.HeartbeatPayloadSize];
            RemPacket.WriteHeartbeatPayload(payload, HeartbeatKind.Pong, tick);
            return payload;
        }

        public void Send(byte[] packet, IPEndPoint to)
        {
            try { socket.Send(packet, packet.Length, to); } catch (SocketException) { /* UDP */ } catch (ObjectDisposedException) { }
        }

        /// <summary>How many packets have arrived so far: a mark to look from.</summary>
        public int Mark { get { lock (gate) return arrivals.Count; } }

        public int Count(Func<Arrival, bool> match) { lock (gate) return arrivals.Count(match); }

        public int CountSince(int mark, Func<Arrival, bool> match) { lock (gate) return arrivals.Skip(Math.Max(0, mark)).Count(match); }

        /// <summary>Where the first packet like this arrived, or -1.</summary>
        public int IndexOf(Func<Arrival, bool> match) { lock (gate) return arrivals.FindIndex(a => match(a)); }

        /// <summary>The hellos that arrived after the packet at <paramref name="mark"/>.</summary>
        public IReadOnlyList<Hello> HellosSince(int mark)
        {
            lock (gate)
            {
                var since = arrivals.Take(Math.Max(0, mark)).Count(a => a.Version == V2 && a.Type == TypeHello);
                return hellos.Skip(since).ToList();
            }
        }

        public bool Proved(IPEndPoint from) { lock (gate) return proved.Contains(from); }

        /// <summary>The stamp on the latest heartbeat ping from that address, in either framing, or null.</summary>
        public long? LatestPingTick(IPEndPoint from)
        {
            lock (gate)
            {
                for (var i = arrivals.Count - 1; i >= 0; i--)
                {
                    var a = arrivals[i];
                    if (a.Type != (byte)RemPacketType.Heartbeat || !a.From.Equals(from)) continue;
                    if (RemPacket.TryReadHeartbeat(a.Payload, out var kind, out var tick) && kind == HeartbeatKind.Ping) return tick;
                }
                return null;
            }
        }

        /// <summary>What has arrived, in a line, for a failure message.</summary>
        public string Describe()
        {
            lock (gate)
            {
                return $"the relay at {Endpoint} has had {arrivals.Count} packets: "
                    + string.Join(", ", arrivals.GroupBy(a => $"{(a.Version == V2 ? "group" : "ordinary")} type {a.Type}").Select(g => $"{g.Count()} {g.Key}"))
                    + $"; {proved.Count} address(es) proved";
            }
        }

        public static string Describe(Guid[]? ticked) =>
            ticked is null ? "no tick list at all" : ticked.Length == 0 ? "nobody ticked" : $"{ticked.Length} ticked: {string.Join(", ", ticked.Select(t => t.ToString()[..8]))}";

        public void Dispose()
        {
            closed = true;
            socket.Dispose();
            listener.Join(2000);
        }
    }

    /// <summary>One app instance on the relay, wired exactly as MainForm wires itself (sender socket in, relay group,
    /// heartbeat, address-check echo), with a decode-only receiver. groups: false is an app from before relay groups.</summary>
    private sealed class RelayTestApp : IDisposable
    {
        public string Name { get; }
        public AudioSender Sender { get; } = new();
        public AudioReceiver Receiver { get; } = new();
        public HeartbeatService Heartbeat { get; } = new();
        public RelayGroupClient? Group { get; }
        private readonly CancellationTokenSource talking = new();
        /// <summary>Our own sound back from the server, timed as MainForm times it (HEAR MYSELF).</summary>
        public HearMyselfMeter Meter { get; } = new();
        /// <summary>Packets carrying our own id that the server sent back, counted before anything else looks at them: whether
        /// the SERVER is sending our sound back, whatever the client then does with it.</summary>
        public long OwnPacketsBack => Interlocked.Read(ref ownPacketsBack);
        private long ownPacketsBack;
        private IEnumerable<Guid> lastTicked = [];

        /// <summary>Tick people on the relay, exactly as MainForm does it: the relay is told who, our audio goes to the
        /// relay for them, and their audio is let in at the address the relay credits them to. Ticking the phone paired
        /// with us instead opens the relay's own address, which is where a phone's audio comes from.</summary>
        public void Tick(IEnumerable<Guid> memberIds, bool pairPartner = false)
        {
            var wanted = memberIds.ToHashSet();
            lastTicked = wanted;
            var group = Group!;
            group.SetTicked(wanted, pairPartner);
            var members = group.Members.Where(m => wanted.Contains(m.Id)).ToList();
            Sender.SetReceivers(MainForm.SendTargets(members.Select(m => m.Address), group, pairPartner));
            var allowed = members.Select(m => new IPEndPoint(m.Address.Address, 0)).ToList();
            if (pairPartner && group.ConnectedRelay is { } allowRelay) allowed.Add(new IPEndPoint(allowRelay.Address, 0));
            if (group.OwnEchoAddress is { } ownEcho) allowed.Add(new IPEndPoint(ownEcho.Address, 0));   // as MainForm.PushAllowedReceiveSenders
            Receiver.SetAllowedSenders(allowed);
        }

        /// <summary>Unmute or mute ourselves (MainForm's button): the server is asked, then our sound's targets and what we let
        /// in follow, for the people ticked now.</summary>
        public bool HearMyself(bool on)
        {
            var result = Group!.SetHearMyself(on);
            Meter.Reset();
            Tick(lastTicked);
            return result;
        }

        public RelayTestApp(string name, string password, IPEndPoint relay, bool groups)
        {
            Name = name;
            var (key, fingerprint) = RemSoundCrypto.ForPlainPassword(password);
            Sender.AudioKey = key;
            Sender.AudioFingerprint = fingerprint;
            Sender.ConfigureCodec(AudioTransportCodec.Pcm);
            Sender.SetSendRate(SendRate.Standard);
            Sender.SetTightLatency(false);
            // An app that knows nothing of groups pairs through the relay as it always has: it sends to the relay and
            // takes what the relay sends back. One that does know waits for the user to tick somebody (see Tick).
            Sender.SetReceivers(groups ? [] : [relay]);
            Receiver.AudioKey = key;
            Receiver.AudioFingerprint = fingerprint;
            Receiver.SetOutputDevices([]);       // decode only; the gate never opens a device or makes a sound
            Receiver.SetPlaybackEnabled(true);
            Receiver.SetAllowedSenders(groups ? [] : [relay]);
            Heartbeat.SendTransport = Sender.SendVia;
            if (groups)
            {
                Group = new RelayGroupClient(Guid.NewGuid());
                Group.SetIdentity(name, fingerprint);
                Group.Connect(relay);
                Sender.RelayRouter = Group;
                Receiver.RelayOfMember = Group.RelayOf;
                Heartbeat.RelayOfMember = Group.RelayOf;
                Group.Start(Sender.SendRaw);
            }
            Receiver.OnHeartbeatReceived = (buffer, length, remote) => Heartbeat.HandleInjectedPacket(buffer, length, remote);
            Receiver.OnAddrCheckReceived = (packet, length, remote) =>
            {
                Sender.SendVia(packet, length, remote);
            };
            var ownId = new byte[RelayGroupClient.ClientIdSize];
            Group?.ClientId.TryWriteBytes(ownId, bigEndian: true, out _);
            Sender.OnInboundPacket = (buffer, length, remote) =>
            {
                IPEndPoint? fromMember = null;
                if (Group is not null)
                {
                    // Our own SOUND back (audio or format) - not our server pings, which a server-v2.16 always sends back.
                    if (length >= RelayGroupClient.GroupHeaderSize && buffer[4] == RelayGroupClient.GroupVersion
                        && buffer[5] is (byte)RemPacketType.Audio or (byte)RemPacketType.Format
                        && buffer.AsSpan(RemPacket.HeaderSize, RelayGroupClient.ClientIdSize).SequenceEqual(ownId))
                        Interlocked.Increment(ref ownPacketsBack);
                    if (Group.HandleInbound(buffer, ref length, remote, out var member) == RelayInbound.Consumed) return;
                    if (member is not null) remote = fromMember = member;
                }
                if (length < RemPacket.HeaderSize || !RemPacket.TryReadHeader(buffer.AsSpan(0, length), out var type, out var streamId, out var sequence)) return;
                if (type == RemPacketType.Audio && fromMember is not null && fromMember.Equals(Group!.OwnEchoAddress))
                    Meter.NoteArrival(streamId, sequence, MetronomeClock.NowUs());
                if (type == RemPacketType.Heartbeat) Heartbeat.HandleInjectedPacket(buffer, length, remote);
                else Receiver.InjectExternalPacket(buffer, length, remote);
            };
            Sender.StartReceiving();
            Heartbeat.SetTrackedPeers([relay]);
            Heartbeat.Start();
        }

        /// <summary>Send uncompressed audio at this level, paced in real time, until disposed.</summary>
        public void StartTalking(float level)
        {
            Sender.SetPluginSendActive(true);
            var token = talking.Token;
            _ = Task.Run(async () =>
            {
                var block = Block(480, level);
                while (!token.IsCancellationRequested)
                {
                    Sender.SubmitPluginBlock(block);
                    try { await Task.Delay(10, token); } catch (OperationCanceledException) { return; }
                }
            });
        }

        public void Dispose()
        {
            talking.Cancel();
            try { Group?.Stop(); } catch { /* test teardown */ }
            try { Heartbeat.Dispose(); } catch { }
            try { Sender.Dispose(); } catch { }
            try { Receiver.Dispose(); } catch { }
            talking.Dispose();
        }
    }

    private static void Feed(RelayGroupClient client, IPEndPoint relay, byte[] packet, RelayInbound expected, string what)
    {
        var length = packet.Length;
        Check(client.HandleInbound(packet, ref length, relay, out _) == expected, $"{what} must be handled as {expected}");
    }

    private static byte[] PlainPacket(RemPacketType type, ushort streamId, byte[] payload)
    {
        var packet = new byte[RemPacket.HeaderSize + payload.Length];
        RemPacket.WriteHeader(packet, type, streamId, 1);
        payload.CopyTo(packet, RemPacket.HeaderSize);
        return packet;
    }

    private static byte[] IdBytes(Guid id)
    {
        var bytes = new byte[RelayGroupClient.ClientIdSize];
        id.TryWriteBytes(bytes, bigEndian: true, out _);
        return bytes;
    }

    /// <summary>A packet as the relay forwards it: the header at version 2, the sender's id, the payload.</summary>
    private static byte[] GroupPacket(byte type, Guid from, byte[] payload)
    {
        var packet = new byte[RelayGroupClient.GroupHeaderSize + payload.Length];
        RemPacket.WriteHeader(packet, (RemPacketType)type, 0, 0);
        packet[4] = RelayGroupClient.GroupVersion;
        IdBytes(from).CopyTo(packet, RemPacket.HeaderSize);
        payload.CopyTo(packet, RelayGroupClient.GroupHeaderSize);
        return packet;
    }

    /// <summary>A member list as the relay sends it: the count, each member's id and name, then the flags byte. The
    /// relay's own id is all zeros.</summary>
    private static byte[] RosterPacket((Guid Id, string Name)[] members, bool paired)
        => RosterPacket(members.Select(m => (m.Id, m.Name, false)).ToArray(), paired);

    /// <summary>A member list exactly as the relay builds one: each member's id and name, then that member's own flags
    /// byte saying whether they have ticked the person being sent it, then one flags byte for the whole list.</summary>
    private static byte[] RosterPacket((Guid Id, string Name, bool TicksUs)[] members, bool paired)
    {
        const int entry = RelayGroupClient.RosterEntryBytes;
        var payload = new byte[1 + members.Length * entry + 1];
        payload[0] = (byte)members.Length;
        for (var i = 0; i < members.Length; i++)
        {
            IdBytes(members[i].Id).CopyTo(payload, 1 + i * entry);
            RelayGroupClient.EncodeName(members[i].Name, payload.AsSpan(1 + i * entry + RelayGroupClient.ClientIdSize, RelayGroupClient.NameBytes));
            payload[1 + i * entry + entry - 1] = members[i].TicksUs ? RelayGroupClient.RosterMemberFlagTicksUs : (byte)0;
        }
        payload[^1] = paired ? RelayGroupClient.RosterFlagV1Paired : (byte)0;
        return GroupPacket(RelayGroupClient.TypeRoster, Guid.Empty, payload);
    }

    /// <summary>A member list from a relay from before it said who had ticked you: entries one byte shorter.</summary>
    private static byte[] OlderRosterPacket((Guid Id, string Name)[] members, bool paired)
    {
        const int entry = RelayGroupClient.ClientIdSize + RelayGroupClient.NameBytes;
        var payload = new byte[1 + members.Length * entry + 1];
        payload[0] = (byte)members.Length;
        for (var i = 0; i < members.Length; i++)
        {
            IdBytes(members[i].Id).CopyTo(payload, 1 + i * entry);
            RelayGroupClient.EncodeName(members[i].Name, payload.AsSpan(1 + i * entry + RelayGroupClient.ClientIdSize, RelayGroupClient.NameBytes));
        }
        payload[^1] = paired ? RelayGroupClient.RosterFlagV1Paired : (byte)0;
        return GroupPacket(RelayGroupClient.TypeRoster, Guid.Empty, payload);
    }

    /// <summary>py.exe, or a python.exe that is not the Microsoft Store stub (which opens the Store instead of running).</summary>
    private static string? FindPython()
    {
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        var windowsPy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "py.exe");
        foreach (var candidate in dirs.Select(d => Path.Combine(d, "py.exe")).Prepend(windowsPy))
        {
            if (File.Exists(candidate)) return candidate;
        }
        foreach (var dir in dirs)
        {
            var candidate = Path.Combine(dir, "python.exe");
            if (File.Exists(candidate) && !dir.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase)) return candidate;
        }
        return null;
    }

    /// <summary>The relay on loopback, logging to a temp file, with room for every test app on the one address.</summary>
    private static Process StartRelay(string python, string script, int port, string logPath)
    {
        var start = new ProcessStartInfo(python)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (Path.GetFileName(python).Equals("py.exe", StringComparison.OrdinalIgnoreCase)) start.ArgumentList.Add("-3");
        foreach (var arg in new[] { script, "--host", "127.0.0.1", "--port", port.ToString(), "--log-path", logPath, "--max-per-ip", "16" })
            start.ArgumentList.Add(arg);
        var process = Process.Start(start) ?? throw new InvalidOperationException("the relay process did not start");
        process.OutputDataReceived += (_, _) => { };
        process.ErrorDataReceived += (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    private static string ReadShared(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (IOException) { return ""; }
        catch (UnauthorizedAccessException) { return ""; }
    }
    /// <summary>
    /// A PC ALONE ON A SERVER STILL PINGS IT, so a phone waiting there can be paired with it.
    ///
    /// <para>2026-09-24, on Ed's desk: his phone reached the server and waited in a pair slot, and his PC - alone in its
    /// group there - never claimed the slot beside it, so the phone said "unreachable" for ever. Since the server became a
    /// place of its own (2026-09-20) the app pinged it only while somebody on it was ticked; the ping is what claims the
    /// slot. The lock-screen service never lost it. Now the server is pinged as a place for as long as we are on it -
    /// never as a person, so it is no row, no connect sound and no status line, and no audio goes to it for that.</para>
    /// </summary>
    private static string? APcAloneOnAServerStillPingsIt()
    {
        var peer = new IPEndPoint(IPAddress.Parse("192.0.2.10"), RemPacket.DefaultPort);
        var relay = new IPEndPoint(IPAddress.Parse("203.0.113.97"), RemPacket.DefaultPort);

        // The heartbeat: a place is pinged, and never kept as a peer.
        var sent = new List<IPEndPoint>();
        using (var hb = new HeartbeatService { SendTransport = (_, _, to) => { lock (sent) sent.Add(to); return true; } })
        {
            hb.SetTrackedPeers([peer]);
            hb.SetPingOnlyTargets([relay]);
            hb.Start();
            Check(WaitFor(() => { lock (sent) return sent.Contains(relay) && sent.Contains(peer); }, TimeSpan.FromSeconds(3)),
                "a place must be pinged alongside the peers");
            Check(hb.GetAllPeerHealth().All(h => !h.AudioEndpoint.Equals(relay)), "and never kept as a peer: nothing that reacts to peers may see it");
        }
        // Once it is a peer as well: three rounds sent by hand, on a service whose own timer is not running, and counted
        // (2026-09-28: 3.5 s of real rounds counted between two sleeps).
        var rounds = new List<IPEndPoint>();
        using (var hb = new HeartbeatService { SendTransport = (_, _, to) => { lock (rounds) rounds.Add(to); return true; } })
        {
            hb.SetTrackedPeers([peer, relay]);
            hb.SetPingOnlyTargets([relay]);
            for (var i = 0; i < 3; i++) hb.SendPingsForTest();
            int toRelay, toPeer;
            lock (rounds) { toRelay = rounds.Count(e => e.Equals(relay)); toPeer = rounds.Count(e => e.Equals(peer)); }
            Check(toRelay == 3 && toPeer == 3, $"once it is a peer as well, it is pinged once a round, not twice ({toRelay} to it, {toPeer} to the peer, in three rounds)");
        }

        // The window: on a server with nobody ticked, the server is pinged - and gets no audio for it.
        var restoreMuted = CuePlayer.GloballyMuted;
        CuePlayer.GloballyMuted = true;
        MainForm? form = null;
        try
        {
            try { form = new MainForm(null, Profile.NewBlank(), null, null, headless: true); }
            catch (Exception ex) { return MainWindowCouldNotBeBuilt(ex); }
            var pinged = new List<IPEndPoint>();
            var said = new List<string>();
            form.LogForTest.EventTapForTest = line => { lock (said) said.Add(line); };
            var hb = form.StartHeartbeatForTest((_, _, to) => { lock (pinged) pinged.Add(to); return true; });
            form.ConnectToRelayForTest("remote.example.test", relay);
            Check(form.ServerPingTargetsForTest().SequenceEqual([relay]), "on a server, the server must be pinged");
            Check(form.SelectedSendEndpointsForTest().Length == 0, "but with nobody ticked no audio may go to it");
            Check(WaitFor(() => { lock (pinged) return pinged.Contains(relay); }, TimeSpan.FromSeconds(3)),
                "THE BUG: a PC alone on a server must still ping it - that ping is what claims the slot beside a waiting phone");
            Check(hb.GetAllPeerHealth().All(h => !h.AudioEndpoint.Equals(relay)), "and the server must never become a peer for it");
            Check(said.Any(l => l.Contains("heartbeat: pinging the server at 203.0.113.97", StringComparison.Ordinal)),
                "and the log must say the server is being pinged, and why");

            // Once the server pairs a phone with us, the status box's server line says so.
            var roster = RosterPacket(Array.Empty<(Guid Id, string Name)>(), paired: false);
            var len = roster.Length;
            form.RelayGroupForTest.HandleInbound(roster, ref len, relay, out _);
            Check(form.DescribeRelayGroupForTest(relay) == "a group, nobody else here yet", $"alone, the server line says so (got: {form.DescribeRelayGroupForTest(relay)})");
            roster = RosterPacket(Array.Empty<(Guid Id, string Name)>(), paired: true);
            len = roster.Length;
            form.RelayGroupForTest.HandleInbound(roster, ref len, relay, out _);
            Check(form.DescribeRelayGroupForTest(relay) == "a phone or older app paired with us",
                $"THE SLIP: with a phone paired, the server line must not say nobody is here (got: {form.DescribeRelayGroupForTest(relay)})");

            // And a silent run never logs a cue as played.
            Check(MainForm.CueOutcome(enabled: true, sound: null) == "silenced (a silent or headless run)",
                "THE SLIP: in a silent or headless run the log must say a cue was silenced, never that it played");

            form.DisconnectFromRelayForTest();
            Check(hb.PingOnlyTargets.Count == 0, "off the server, it must stop pinging it");
            Thread.Sleep(1200);
            lock (pinged) pinged.Clear();
            Thread.Sleep(2300);
            lock (pinged) Check(!pinged.Contains(relay), "and no ping may reach it after");
            Check(said.Any(l => l.Contains("heartbeat: no longer pinging a server", StringComparison.Ordinal)), "and the log must say so");
            form.LogForTest.EventTapForTest = null;
        }
        finally
        {
            try { form?.Dispose(); } catch { /* teardown */ }
            CuePlayer.GloballyMuted = restoreMuted;
        }
        return "the server is pinged for as long as we are on it with nobody ticked - as a place, never a peer, and with no audio "
            + "sent to it - and a place already a peer is pinged once a round; leaving it stops the pings; the log says both";
    }
}
