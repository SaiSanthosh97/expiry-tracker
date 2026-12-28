using HomeTracker.Core.Security;

namespace HomeTracker.Core.Households.Tests;

/// <summary>Several phones and a relay that keeps every message, in memory.</summary>
public class HomeMembershipTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 9, 0, 0, TimeSpan.FromHours(5.5));

    private sealed record Message(string Topic, string From, RekeyBody Body);

    private sealed class Phone(string id, Home home)
    {
        public string Id => id;
        public DeviceKeyPair Keys { get; } = DeviceKeyPair.Create();
        public Home Home { get; set; } = home;
        public HomeChannels Channels { get; set; } = new();
        public List<FamilyDevice> Known { get; } = [];
        public int LastOutcomes { get; set; }

        public void Remove(string deviceId, List<Message> relay)
        {
            Channels = HomeMembership.Remove(Channels, deviceId, Now);
            SendPending(relay);
        }

        public void SendPending(List<Message> relay)
        {
            while (Channels.Pending is { } pending)
            {
                var keys = HomeMembership.KeysFor(Home, pending, Known, Id);
                relay.Add(new(Home.Topic!, Id, HomeMembership.Sign(Home.Id, Home.Topic!, pending.At, pending.Devices, keys, Keys)));
                (Home, Channels) = HomeMembership.Complete(Home, Channels, null, Now);
            }
        }

        /// <summary>Reads the current channel and the retired ones until nothing changes.</summary>
        public RekeyOutcome Sync(List<Message> relay)
        {
            var last = RekeyOutcome.Ignored;
            for (var changed = true; changed && Home.IsShared;)
            {
                changed = false;
                SendPending(relay);
                foreach (var m in relay.Where(m => m.From != Id && (m.Topic == Home.Topic || Channels.Retired.Any(r => r.Topic == m.Topic))).ToList())
                {
                    var result = HomeMembership.Read(Home, Channels, m.Topic, m.From, HomeMembership.KeysFromText(Known.FirstOrDefault(d => d.DeviceId == m.From)?.Keys), m.Body, Id, Keys, null, Now);
                    if (result.Outcome != RekeyOutcome.Ignored)
                    {
                        (last, Home, Channels) = result;
                        changed = true;
                        break;
                    }
                }
            }

            return last;
        }
    }

    private static Phone[] Family(params string[] ids)
    {
        var home = Home.CreateLocal("Home", Now).StartSharing();
        var phones = ids.Select(id => new Phone(id, home)).ToArray();
        foreach (var phone in phones)
        {
            phone.Known.AddRange(phones.Where(p => p != phone).Select(p => new FamilyDevice(home.Id, p.Id, p.Id, Now, Keys: HomeMembership.KeysToText(p.Keys.Public))));
        }

        return phones;
    }

    [Fact]
    public void The_others_move_to_a_new_key_the_removed_phone_cannot_open()
    {
        var phones = Family("a", "b", "c", "x");
        var (a, b, c, x) = (phones[0], phones[1], phones[2], phones[3]);
        var relay = new List<Message>();
        var old = a.Home;

        a.Remove("x", relay);

        Assert.Equal(RekeyOutcome.Followed, b.Sync(relay));
        Assert.Equal(RekeyOutcome.Followed, c.Sync(relay));
        Assert.Equal(RekeyOutcome.Removed, x.Sync(relay));
        Assert.NotEqual(old.Topic, a.Home.Topic);
        Assert.All([b, c], p => Assert.Equal((a.Home.Topic, Convert.ToHexString(a.Home.Key!)), (p.Home.Topic, Convert.ToHexString(p.Home.Key!))));
        Assert.Equal(a.Home.Id, x.Home.Id);
        Assert.False(x.Home.IsShared);
        Assert.DoesNotContain(relay[0].Body.Keys, k => k.To == "x");
        Assert.All(relay[0].Body.Keys, k => Assert.Null(x.Keys.OpenSealed(Convert.FromBase64String(k.Box), $"rekey/{old.Id}/{old.Topic}/{k.To}")));
    }

    [Fact]
    public void Two_removals_at_the_same_moment_end_in_one_home_without_both()
    {
        // Which change wins depends on random names, so try it several times.
        for (var i = 0; i < 12; i++)
        {
            var phones = Family("a", "b", "c", "x", "y");
            var (a, b, c, x, y) = (phones[0], phones[1], phones[2], phones[3], phones[4]);
            var relay = new List<Message>();
            a.Remove("x", relay);
            b.Remove("y", relay);

            for (var round = 0; round < 4; round++)
            {
                foreach (var p in i % 2 == 0 ? phones : phones.Reverse())
                {
                    p.Sync(relay);
                }
            }

            Assert.Equal(a.Home.Topic, b.Home.Topic);
            Assert.Equal(a.Home.Topic, c.Home.Topic);
            Assert.NotEqual(a.Home.Topic, x.Home.Topic);
            Assert.NotEqual(a.Home.Topic, y.Home.Topic);
            Assert.All([a, b, c], p => Assert.Equal(["x", "y"], p.Channels.Removed.Order()));
        }
    }

    [Fact]
    public void A_removed_phone_cannot_lead_the_others_away()
    {
        var phones = Family("a", "b", "x");
        var (a, b, x) = (phones[0], phones[1], phones[2]);
        var relay = new List<Message>();
        a.Remove("x", relay);
        b.Sync(relay);
        var topic = b.Home.Topic;

        // x still knows the old key and channel and announces its own change there, until one would win by name.
        for (var i = 0; i < 20; i++)
        {
            x.Channels = new();
            var pending = HomeMembership.Remove(new(), "a", Now).Pending!;
            relay.Add(new(x.Home.Topic!, "x", HomeMembership.Sign(x.Home.Id, x.Home.Topic!, Now, pending.Devices, HomeMembership.KeysFor(x.Home, pending, x.Known, "x"), x.Keys)));
        }

        b.Sync(relay);
        Assert.Equal(topic, b.Home.Topic);

        // Nor in somebody else's name.
        var forged = HomeMembership.Remove(new(), "a", Now).Pending!;
        relay.Add(new(x.Home.Topic!, "a", HomeMembership.Sign(x.Home.Id, x.Home.Topic!, Now, ["b"], HomeMembership.KeysFor(x.Home, forged, x.Known, "x"), x.Keys)));
        b.Sync(relay);
        Assert.Equal(topic, b.Home.Topic);
    }

    [Fact]
    public void A_phone_that_missed_the_change_is_shown_the_way_but_a_removed_one_is_not()
    {
        var phones = Family("a", "b", "c", "x");
        var (a, b, c, x) = (phones[0], phones[1], phones[2], phones[3]);
        var lost = new List<Message>();
        a.Remove("x", lost);
        b.Sync(lost);
        b.Remove("nobody", lost); // the key changes once more
        a.Sync(lost);

        // The relay has forgotten those messages; c asks on the channel it knows and a answers.
        var retired = a.Channels.Retired.Single(r => r.Topic == c.Home.Topic);
        var answer = HomeMembership.CatchUp(a.Home, a.Channels, retired, a.Known.Single(d => d.DeviceId == "c"), a.Keys);
        Assert.Equal(RekeyOutcome.Followed, c.Sync([new(retired.Topic, "a", answer!)]));
        Assert.Equal(a.Home.Topic, c.Home.Topic);
        Assert.Null(HomeMembership.CatchUp(a.Home, a.Channels, retired, a.Known.Single(d => d.DeviceId == "x"), a.Keys));
    }

    [Fact]
    public void A_removal_waits_for_internet_and_a_second_one_follows_it()
    {
        var a = Family("a", "b", "x", "y")[0];
        a.Channels = HomeMembership.Remove(HomeMembership.Remove(HomeMembership.Remove(a.Channels, "x", Now), "y", Now), "x", Now);

        Assert.Equal(["x"], a.Channels.Pending!.Devices);
        Assert.Equal(["y"], a.Channels.Waiting);
        var first = a.Home;
        (a.Home, a.Channels) = HomeMembership.Complete(a.Home, a.Channels, "id", Now);
        Assert.Equal(["y"], a.Channels.Pending!.Devices);
        Assert.Equal((first.Topic, "id"), (a.Channels.Retired[0].Topic, a.Channels.Retired[0].Since));
        Assert.DoesNotContain("x", HomeMembership.Heard(a.Channels, "x").Removed); // invited again
        Assert.Empty(HomeMembership.Prune(a.Channels, Now.AddDays(61)).Retired);
    }

    [Fact]
    public void Broken_public_keys_are_refused()
    {
        var text = HomeMembership.KeysToText(DeviceKeyPair.Create().Public);
        Assert.NotNull(HomeMembership.KeysFromText(text));
        Assert.All(new[] { null, "", "a.b", "x", text[..50] }, t => Assert.Null(HomeMembership.KeysFromText(t)));
    }
}
