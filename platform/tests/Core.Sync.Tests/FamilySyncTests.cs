using HomeTracker.Platform.Core.Common;
using HomeTracker.Platform.Core.Families;
using HomeTracker.Platform.Core.Security;
using static HomeTracker.Platform.Storage.Sqlite.SqlHelpers;

namespace HomeTracker.Platform.Core.Sync.Tests;

/// <summary>
/// End-to-end sync between simulated phones (Asha = creator/admin, Ravi, Meera) through a relay that forgets like
/// ntfy.sh. Ported from Family Lists onto a test-only notes section; the tests about months, bills and expenses
/// come back with the lists section in phase 2.
/// </summary>
public sealed class FamilySyncTests : IDisposable
{
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.Zero));
    private readonly InMemoryRelay _relay;
    private readonly List<Phone> _phones = [];

    /// <summary>Small file pieces and a low size limit, so tests exercise splitting without megabytes of data.</summary>
    private readonly SyncOptions _options = new() { ChunkSize = 1_000, MaxSyncedFileSize = 20_000 };

    public FamilySyncTests() => _relay = new InMemoryRelay(_clock);

    private Phone NewPhone(string name)
    {
        var phone = new Phone(name, _clock, _relay, _options);
        _phones.Add(phone);
        return phone;
    }

    /// <summary>Asha creates the group; Ravi joins in person (QR); both fully synced.</summary>
    private async Task<(Phone Asha, Phone Ravi, Family Group)> GroupOfTwoAsync()
    {
        var asha = NewPhone("Asha");
        var ravi = NewPhone("Ravi");
        var group = await asha.Sync.CreateFamilyAsync("Our home");
        await asha.SyncAsync();

        var qr = InviteCodec.Encode(await asha.Sync.CreateInPersonInviteAsync(group.Id));
        await ravi.Sync.JoinInPersonAsync((InPersonInvite)InviteCodec.Decode(qr, _clock.UtcNow)!);
        await Rounds(asha, ravi);
        return (asha, ravi, group);
    }

    private static async Task<List<Note>> ThreeNotesAsync(Phone phone, string groupId) =>
    [
        await phone.Notes.AddAsync(groupId, "Milk"),
        await phone.Notes.AddAsync(groupId, "Basmati rice 5kg"),
        await phone.Notes.AddAsync(groupId, "Bananas"),
    ];

    private static readonly string[] Three = ["Milk", "Basmati rice 5kg", "Bananas"];

    /// <summary>Lets every phone sync a few times, the way background sync would over half an hour.</summary>
    private static async Task Rounds(params Phone[] phones)
    {
        for (var i = 0; i < 3; i++)
        {
            foreach (var phone in phones)
            {
                await phone.SyncAsync();
            }
        }
    }

    private static byte[] RandomBytes(int length)
    {
        var bytes = new byte[length];
        Random.Shared.NextBytes(bytes);
        return bytes;
    }

    // ------------------------------------------------------------------ records

    [Fact]
    public async Task In_person_join_then_records_reach_the_other_phone()
    {
        var (asha, ravi, group) = await GroupOfTwoAsync();
        Assert.True(FamilySync.Admitted((await ravi.Families.GetAsync(group.Id))!));
        Assert.Contains("Ravi joined Our home", asha.Notices);

        await ThreeNotesAsync(asha, group.Id);
        await Rounds(asha, ravi);

        Assert.Equal(Three, await ravi.Notes.TextsAsync(group.Id));
        Assert.Empty(asha.Failures.Concat(ravi.Failures));
    }

    [Fact]
    public async Task Edits_and_deletions_flow_both_ways()
    {
        var (asha, ravi, group) = await GroupOfTwoAsync();
        var notes = await ThreeNotesAsync(asha, group.Id);
        await Rounds(asha, ravi);

        await ravi.Notes.EditAsync(notes[0].Id, "Milk 2L");
        await ravi.Sync.FlushAsync(group.Id);
        await asha.SyncAsync();
        Assert.Equal("Milk 2L", (await asha.Notes.GetAsync(notes[0].Id))!.Text);

        await asha.Notes.DeleteAsync(notes[2].Id);
        await Rounds(asha, ravi);
        Assert.Equal(["Milk 2L", "Basmati rice 5kg"], await ravi.Notes.TextsAsync(group.Id));
    }

    [Fact]
    public async Task Concurrent_edits_of_one_record_settle_the_same_way_on_both_phones()
    {
        var (asha, ravi, group) = await GroupOfTwoAsync();
        var milk = (await ThreeNotesAsync(asha, group.Id))[0];
        await Rounds(asha, ravi);

        await asha.Notes.EditAsync(milk.Id, "Milk ×2");
        _clock.Advance(TimeSpan.FromSeconds(5));
        await ravi.Notes.EditAsync(milk.Id, "Milk ×3"); // later edit wins
        await Rounds(asha, ravi);

        Assert.Equal("Milk ×3", (await asha.Notes.GetAsync(milk.Id))!.Text);
        Assert.Equal("Milk ×3", (await ravi.Notes.GetAsync(milk.Id))!.Text);
    }

    // ------------------------------------------------------------------ joining

    [Fact]
    public async Task A_remote_join_into_a_big_family_fits_in_one_relay_message()
    {
        // Found with the real ntfy.sh: the approval (group record with every member's keys) was over the ~3.8 KB
        // message limit already with two long-named members, so it was never sent.
        var (asha, ravi, group) = await GroupOfTwoAsync();
        foreach (var name in new[] { "Meenakshi Sundaram", "Venkata Lakshmi Narasimha", "Grandma Saraswathi Devi", "Uncle Ramakrishna Prasad" })
        {
            var phone = NewPhone(name);
            await phone.Sync.JoinInPersonAsync((InPersonInvite)InviteCodec.Decode(InviteCodec.Encode(await asha.Sync.CreateInPersonInviteAsync(group.Id)), _clock.UtcNow)!);
            await Rounds(asha, phone);
        }

        var cousin = NewPhone("Cousin Subrahmanyam Iyer");
        var invite = (RemoteInvite)InviteCodec.Decode(InviteCodec.Encode(await asha.Sync.CreateRemoteInviteAsync(group.Id)), _clock.UtcNow)!;
        await cousin.Sync.RequestRemoteJoinAsync(invite);
        await asha.SyncAsync();
        await asha.Sync.ApproveJoinAsync(group.Id, Assert.Single(await asha.Sync.PendingJoinsAsync(group.Id)).Member.MemberId);

        Assert.Equal(JoinOutcome.Joined, await cousin.Sync.CheckJoinAsync(invite.InviteId));
        Assert.Equal(7, (await cousin.Families.GetAsync(group.Id))!.ActiveMembers.Count());

        // Removing someone sends the new key to everyone else, with the whole member list: that must fit too.
        await Rounds(asha, ravi, cousin);
        await asha.Sync.RemoveMemberAsync(group.Id, ravi.Id);
        await ThreeNotesAsync(asha, group.Id);
        await Rounds(asha, cousin, ravi);
        Assert.Equal(Three, await cousin.Notes.TextsAsync(group.Id));
        Assert.Empty(asha.Failures.Concat(ravi.Failures).Concat(cousin.Failures));
    }

    [Fact]
    public async Task Approving_again_after_the_connection_dropped_still_lets_them_in()
    {
        var (asha, _, group) = await GroupOfTwoAsync();
        var meera = NewPhone("Meera");
        var invite = (RemoteInvite)InviteCodec.Decode(InviteCodec.Encode(await asha.Sync.CreateRemoteInviteAsync(group.Id)), _clock.UtcNow)!;
        await meera.Sync.RequestRemoteJoinAsync(invite);
        await asha.SyncAsync();
        var memberId = Assert.Single(await asha.Sync.PendingJoinsAsync(group.Id)).Member.MemberId;

        _relay.Offline = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => asha.Sync.ApproveJoinAsync(group.Id, memberId));
        _relay.Offline = false;
        Assert.Equal(JoinOutcome.Waiting, await meera.Sync.CheckJoinAsync(invite.InviteId));

        await asha.Sync.ApproveJoinAsync(group.Id, memberId);
        Assert.Equal(JoinOutcome.Joined, await meera.Sync.CheckJoinAsync(invite.InviteId));
        Assert.Empty(await asha.Sync.PendingJoinsAsync(group.Id));
    }

    [Fact]
    public async Task Remote_invite_needs_approval_and_both_phones_show_the_same_safety_code()
    {
        var (asha, ravi, group) = await GroupOfTwoAsync();
        await ThreeNotesAsync(asha, group.Id);
        await Rounds(asha, ravi);

        var meera = NewPhone("Meera");
        var text = InviteCodec.ShareText(await asha.Sync.CreateRemoteInviteAsync(group.Id));
        var invite = (RemoteInvite)InviteCodec.Decode(text, _clock.UtcNow)!;
        var meerasCode = await meera.Sync.RequestRemoteJoinAsync(invite);

        await meera.SyncAsync();
        Assert.Equal(JoinOutcome.Waiting, await meera.Sync.CheckJoinAsync(invite.InviteId));
        Assert.Null(await meera.Families.GetAsync(group.Id)); // nothing without approval

        await asha.SyncAsync();
        var pending = Assert.Single(await asha.Sync.PendingJoinsAsync(group.Id));
        Assert.Equal(meerasCode, pending.SafetyCode);
        Assert.Equal("Meera", pending.Member.DisplayName);

        await asha.Sync.ApproveJoinAsync(group.Id, pending.Member.MemberId);
        await Rounds(meera, asha, ravi, meera);

        Assert.Contains("You joined Our home", meera.Notices);
        Assert.Equal(Three, await meera.Notes.TextsAsync(group.Id));
        Assert.Equal(3, (await ravi.Families.GetAsync(group.Id))!.ActiveMembers.Count());
    }

    [Fact]
    public async Task A_rejected_or_forged_remote_join_gets_nothing()
    {
        var (asha, _, group) = await GroupOfTwoAsync();
        var stranger = NewPhone("Stranger");
        var invite = await asha.Sync.CreateRemoteInviteAsync(group.Id);

        var forged = invite with { JoinSecret = InviteCodec.NewJoinSecret() };
        await stranger.Sync.RequestRemoteJoinAsync(forged);
        await asha.SyncAsync();
        Assert.Empty(await asha.Sync.PendingJoinsAsync(group.Id));

        await stranger.Sync.RequestRemoteJoinAsync(invite);
        await asha.SyncAsync();
        var pending = Assert.Single(await asha.Sync.PendingJoinsAsync(group.Id));
        await asha.Sync.RejectJoinAsync(group.Id, pending.Member.MemberId);
        Assert.Equal(JoinOutcome.Rejected, await stranger.Sync.CheckJoinAsync(invite.InviteId));
        Assert.Null(await stranger.Families.GetAsync(group.Id));
    }

    // ------------------------------------------------------------------ members and groups

    [Fact]
    public async Task Removing_a_member_rotates_keys_and_the_removed_phone_gets_nothing_new()
    {
        var (asha, ravi, group) = await GroupOfTwoAsync();
        var meera = NewPhone("Meera");
        await meera.Sync.JoinInPersonAsync(await asha.Sync.CreateInPersonInviteAsync(group.Id));
        await Rounds(meera, asha, ravi, meera);

        await asha.Sync.RemoveMemberAsync(group.Id, ravi.Id);
        await Rounds(asha, ravi, meera);
        Assert.True(await ravi.Sync.IsRemovedAsync(group.Id));
        Assert.Contains(ravi.Notices, n => n.StartsWith("You were removed", StringComparison.Ordinal));
        Assert.Equal(2, (await meera.Families.GetAsync(group.Id))!.KeyEpoch);

        var secret = await asha.Notes.AddAsync(group.Id, "Birthday surprise");
        await Rounds(asha, ravi, meera);
        Assert.NotNull(await meera.Notes.GetAsync(secret.Id));
        Assert.Null(await ravi.Notes.GetAsync(secret.Id));
    }

    [Fact]
    public async Task Two_groups_on_one_phone_stay_separate()
    {
        var (asha, ravi, home) = await GroupOfTwoAsync();
        var parents = await ravi.Sync.CreateFamilyAsync("Parents' house");
        var bp = await ravi.Notes.AddAsync(parents.Id, "BP tablets");
        await asha.Notes.AddAsync(home.Id, "Chores");
        await Rounds(asha, ravi);

        Assert.Equal(2, (await ravi.Families.ListAsync()).Count);
        Assert.Null(await asha.Families.GetAsync(parents.Id));
        Assert.Null(await asha.Notes.GetAsync(bp.Id));
        Assert.Equal(["Chores"], await ravi.Notes.TextsAsync(home.Id));
        Assert.Equal(["BP tablets"], await ravi.Notes.TextsAsync(parents.Id));
    }

    [Fact]
    public async Task Leaving_wipes_the_phone_and_the_admin_rotates_the_key()
    {
        var (asha, ravi, group) = await GroupOfTwoAsync();
        await ThreeNotesAsync(asha, group.Id);
        await Rounds(asha, ravi);

        await ravi.Sync.LeaveFamilyAsync(group.Id);
        Assert.Null(await ravi.Families.GetAsync(group.Id));
        Assert.Empty(await ravi.Notes.ListAsync(group.Id)); // the section's own table is emptied too

        await asha.SyncAsync();
        var ashasGroup = (await asha.Families.GetAsync(group.Id))!;
        Assert.False(ashasGroup.IsActiveMember(ravi.Id));
        Assert.Equal(2, ashasGroup.KeyEpoch);
    }

    [Fact]
    public async Task A_record_pointing_into_another_group_is_refused()
    {
        var (_, ravi, home) = await GroupOfTwoAsync();
        var office = await ravi.Sync.CreateFamilyAsync("Office");
        var snacks = await ravi.Notes.AddAsync(office.Id, "Snacks");

        // A member of "Our home" only tries to overwrite Ravi's office note through the home group.
        var sneaky = new Note { Id = snacks.Id, FamilyId = home.Id, Text = "Sneaky", Version = new HybridTimestamp(9_999_999_999_999, 0, "x") };
        Assert.False(await ravi.Notes.ApplyAsync(home.Id, sneaky.Id, ToJson(sneaky)));
        Assert.Equal("Snacks", (await ravi.Notes.GetAsync(snacks.Id))!.Text);
    }

    [Fact]
    public async Task The_admins_choice_of_sections_and_ai_reaches_every_phone()
    {
        var (asha, ravi, group) = await GroupOfTwoAsync();
        var mine = (await asha.Families.GetAsync(group.Id))!;
        mine.SetSections([GroupSections.Lists, GroupSections.Expenses], asha.Id);
        mine.SetAiReading(true, asha.Id);
        await SaveGroupAsync(asha, mine);
        await Rounds(asha, ravi);

        var theirs = (await ravi.Families.GetAsync(group.Id))!;
        Assert.True(theirs.AiReading);
        Assert.Equal([GroupSections.Lists, GroupSections.Expenses], theirs.Sections);
    }

    [Fact]
    public async Task A_member_who_is_not_an_admin_cannot_switch_on_ai_not_even_while_leaving()
    {
        var (asha, ravi, group) = await GroupOfTwoAsync();

        // Ravi's phone (not an admin) writes the group record with AI on, bypassing the app's checks.
        var forged = (await ravi.Families.GetAsync(group.Id))!;
        forged.AiReading = true;
        await SaveGroupAsync(ravi, forged);
        await Rounds(ravi, asha);
        Assert.False((await asha.Families.GetAsync(group.Id))!.AiReading);

        // A member leaving may change only their own "removed" mark: not the AI setting on the way out.
        var leaving = (await ravi.Families.GetAsync(group.Id))!;
        leaving.Find(ravi.Id)!.RemovedAt = _clock.UtcNow;
        leaving.AiReading = true;
        leaving.Sections = [GroupSections.Travel];
        await SaveGroupAsync(ravi, leaving);
        await Rounds(ravi, asha);

        var ashas = (await asha.Families.GetAsync(group.Id))!;
        Assert.False(ashas.AiReading);
        Assert.Null(ashas.Sections);
        Assert.True(ashas.IsActiveMember(ravi.Id)); // the whole forged change was refused
    }

    /// <summary>Saves a changed group record on a phone and hands it to sync, the way the app's group screen does.</summary>
    private static async Task SaveGroupAsync(Phone phone, Family group)
    {
        phone.Session.Stamp(group);
        await phone.Families.SaveAsync(group);
        await phone.Events.PublishAsync(new Vault.VaultChange(group.Id, Vault.RecordTypes.Family, group.Id));
    }

    // ------------------------------------------------------------------ the relay's habits

    [Fact]
    public async Task A_phone_away_longer_than_the_relay_keeps_messages_catches_up_from_the_group()
    {
        var (asha, ravi, group) = await GroupOfTwoAsync();
        await ThreeNotesAsync(asha, group.Id);
        await asha.SyncAsync();

        _clock.Advance(TimeSpan.FromDays(2)); // Ravi's phone was off; the relay has forgotten everything

        await ravi.SyncAsync(); // "I was away" → state request
        await asha.SyncAsync(); // answers with everything it holds
        await ravi.SyncAsync(); // gets it

        Assert.Equal(Three, await ravi.Notes.TextsAsync(group.Id));
    }

    [Fact]
    public async Task Two_messages_the_relay_returns_in_the_wrong_order_are_both_applied()
    {
        // Found with the real ntfy.sh: a big message and a small one sent in the same second came back small-first,
        // and the big one was then thrown away as a "replay".
        var (asha, ravi, group) = await GroupOfTwoAsync();
        var notes = await ThreeNotesAsync(asha, group.Id);
        await Rounds(asha, ravi);

        await asha.Notes.EditAsync(notes[0].Id, "Milk 2L");
        await asha.Sync.FlushAsync(group.Id);
        await asha.Notes.EditAsync(notes[1].Id, "Basmati rice 10kg");
        await asha.Sync.FlushAsync(group.Id);
        _relay.SwapLastTwo(group.RelayTopic);
        await ravi.SyncAsync();

        Assert.Equal(["Milk 2L", "Basmati rice 10kg", "Bananas"], await ravi.Notes.TextsAsync(group.Id));

        // Each message is still accepted only once.
        var both = _relay.All(group.RelayTopic).TakeLast(2).ToList();
        await ravi.Notes.EditAsync(notes[0].Id, "Milk 1L");
        foreach (var message in both)
        {
            await _relay.PublishAsync(group.RelayTopic, message.Text);
        }

        await ravi.SyncAsync();
        Assert.Equal("Milk 1L", (await ravi.Notes.GetAsync(notes[0].Id))!.Text);
        Assert.Empty(asha.Failures.Concat(ravi.Failures));
    }

    [Fact]
    public async Task Forged_replayed_and_foreign_messages_are_ignored()
    {
        var (asha, ravi, group) = await GroupOfTwoAsync();
        await ThreeNotesAsync(asha, group.Id);
        await asha.SyncAsync();

        var attacker = DeviceKeyPair.Create();
        var fake = Envelope.Create(group.Id, "attacker", 1, HybridTimestamp.Zero, Kinds.Changes, new ChangesBody([]));
        await _relay.PublishAsync(group.RelayTopic, WireCodec.Encode(fake, AeadBox.NewKey(), 1, attacker));
        await _relay.PublishAsync(group.RelayTopic, "hello");

        var genuine = _relay.All(group.RelayTopic).First(m => m.Text.StartsWith("fl2.", StringComparison.Ordinal));
        await ravi.SyncAsync();
        var before = await ravi.Notes.TextsAsync(group.Id);
        await _relay.PublishAsync(group.RelayTopic, genuine.Text);
        await ravi.SyncAsync();

        Assert.Equal(before, await ravi.Notes.TextsAsync(group.Id));
        Assert.Empty(ravi.Failures);
    }

    [Fact]
    public async Task Offline_changes_wait_in_the_outbox_and_go_out_when_back_online()
    {
        var (asha, ravi, group) = await GroupOfTwoAsync();
        _relay.Offline = true;
        var chores = await asha.Notes.AddAsync(group.Id, "Chores");
        var report = await asha.Sync.SyncFamilyAsync(group.Id);
        Assert.NotEmpty(report.Errors);
        Assert.True(await asha.Sync.PendingCountAsync(group.Id) > 0);

        _relay.Offline = false;
        await Rounds(asha, ravi);
        Assert.Equal(0, await asha.Sync.PendingCountAsync(group.Id));
        Assert.NotNull(await ravi.Notes.GetAsync(chores.Id));
    }

    // ------------------------------------------------------------------ files (from Travel Vault)

    [Fact]
    public async Task A_file_added_on_one_phone_arrives_on_the_other_in_pieces_and_intact()
    {
        var (asha, ravi, group) = await GroupOfTwoAsync();
        var pdf = RandomBytes(3_500); // four pieces of 1,000 bytes
        var ticket = await asha.Notes.AddAsync(group.Id, "Train ticket", pdf);
        await Rounds(asha, ravi);

        Assert.Equal(pdf, await ravi.Notes.FileAsync(ticket.FileId!));
        Assert.False(Directory.Exists(Path.Combine(ravi.IncomingFolder, group.Id, ticket.FileId!))); // pieces cleaned up
        Assert.Empty(asha.Failures.Concat(ravi.Failures));
    }

    [Fact]
    public async Task A_phone_that_missed_a_file_asks_for_it_and_another_phone_sends_it_again()
    {
        var (asha, ravi, group) = await GroupOfTwoAsync();
        var pdf = RandomBytes(2_500);
        var ticket = await asha.Notes.AddAsync(group.Id, "Hotel booking", pdf);
        await asha.SyncAsync(); // the note and its file go out

        _clock.Advance(TimeSpan.FromHours(4)); // the relay keeps the note's message (12 h) but not the file (3 h)
        await ravi.SyncAsync(); // gets the note, can't download the pieces, asks for the file
        Assert.NotNull(await ravi.Notes.GetAsync(ticket.Id));
        Assert.Null(await ravi.Notes.FileAsync(ticket.FileId!));

        await asha.SyncAsync(); // answers
        await ravi.SyncAsync();
        Assert.Equal(pdf, await ravi.Notes.FileAsync(ticket.FileId!));

        // A third phone that joins later asks too, and gets it from whoever has it.
        var meera = NewPhone("Meera");
        await meera.Sync.JoinInPersonAsync(await asha.Sync.CreateInPersonInviteAsync(group.Id));
        _clock.Advance(TimeSpan.FromMinutes(15)); // past the "already sent it" pause
        await Rounds(meera, asha, ravi, meera);
        Assert.Equal(pdf, await meera.Notes.FileAsync(ticket.FileId!));
        Assert.Empty(asha.Failures.Concat(ravi.Failures).Concat(meera.Failures));
    }

    [Fact]
    public async Task A_file_over_the_size_limit_stays_on_the_phone_that_added_it()
    {
        var (asha, ravi, group) = await GroupOfTwoAsync();
        var video = await asha.Notes.AddAsync(group.Id, "Wedding video", RandomBytes(25_000));
        await Rounds(asha, ravi);

        Assert.NotNull(await ravi.Notes.GetAsync(video.Id)); // the note travels
        Assert.Null(await ravi.Notes.FileAsync(video.FileId!)); // the file doesn't
        Assert.Empty(asha.Failures.Concat(ravi.Failures));
    }

    [Fact]
    public async Task File_pieces_from_outside_the_group_are_never_stored()
    {
        var (asha, ravi, group) = await GroupOfTwoAsync();
        var note = await asha.Notes.AddAsync(group.Id, "Visa scan", RandomBytes(1_500));
        await Rounds(asha, ravi);
        var genuine = (await ravi.Notes.FileAsync(note.FileId!))!;

        // An outsider (no group key, not a member) sends "pieces" of the same file: they don't verify, so nothing changes.
        var attacker = DeviceKeyPair.Create();
        var fake = Envelope.Create(group.Id, "attacker", 1, HybridTimestamp.Zero, Kinds.FileChunk, new FileChunkBody(note.FileId!, 0, 1, 3, new string('0', 64)));
        await _relay.PublishFileAsync(group.RelayTopic, [1, 2, 3], WireCodec.Encode(fake, AeadBox.NewKey(), group.KeyEpoch, attacker));
        await ravi.SyncAsync();

        Assert.Equal(genuine, await ravi.Notes.FileAsync(note.FileId!));
        Assert.Empty(ravi.Failures);
    }

    public void Dispose()
    {
        foreach (var phone in _phones)
        {
            phone.Dispose();
        }
    }
}

public class WireCodecTests
{
    [Fact]
    public void Envelopes_round_trip_and_are_padded_to_buckets()
    {
        using var keys = DeviceKeyPair.Create();
        var groupKey = AeadBox.NewKey();
        var small = Envelope.Create("grp", "me", 1, HybridTimestamp.Zero, Kinds.CheckIn, new CheckInBody("Asha"));
        var bigger = Envelope.Create("grp", "me", 2, HybridTimestamp.Zero, Kinds.CheckIn, new CheckInBody("Asha with a longer name"));

        var a = WireCodec.Encode(small, groupKey, 3, keys);
        var b = WireCodec.Encode(bigger, groupKey, 3, keys);

        Assert.Equal(a.Length, b.Length); // same bucket: sizes don't reveal content
        Assert.StartsWith("fl2.", a, StringComparison.Ordinal); // Family Lists' format, kept so moved and unmoved phones still talk
        Assert.Equal(3, WireCodec.EpochOf(a));
        var decoded = WireCodec.Decode(a, "grp", groupKey)!.Value;
        Assert.Equal("Asha", decoded.Envelope.BodyAs<CheckInBody>()!.Name);
        Assert.True(Signatures.Verify(keys.Public.Signing, decoded.Box, decoded.Signature));
        Assert.Null(WireCodec.Decode(a, "other-group", groupKey));
        Assert.Null(WireCodec.Decode(a, "grp", AeadBox.NewKey()));
    }

    [Fact]
    public void Signed_changes_detect_any_modification()
    {
        using var author = DeviceKeyPair.Create();
        var change = SignedChange.Create("itm", "i1", "grp", new HybridTimestamp(5, 0, "me"), "me", "{\"name\":\"Milk\"}", author);
        Assert.True(change.Verify(author.Public.Signing));
        Assert.False((change with { Payload = "{\"name\":\"HACKED\"}" }).Verify(author.Public.Signing));
        Assert.False((change with { Author = "someone" }).Verify(author.Public.Signing));
    }

    [Fact]
    public void Batches_stay_within_the_relay_limit()
    {
        using var keys = DeviceKeyPair.Create();
        var groupKey = AeadBox.NewKey();
        var changes = Enumerable.Range(0, 60)
            .Select(i => SignedChange.Create("itm", Ids.New(), "grp", new HybridTimestamp(i, 0, "me"), "me", Convert.ToBase64String(AeadBox.NewKey()) + i, keys))
            .ToList();
        var batches = WireCodec.Batch(changes, b => WireCodec.Fits(Envelope.Create("grp", "me", 1, HybridTimestamp.Zero, Kinds.Changes, new ChangesBody([.. b])), groupKey, keys));
        Assert.True(batches.Count > 1);
        Assert.Equal(60, batches.Sum(b => b.Count));
        foreach (var batch in batches)
        {
            var text = WireCodec.Encode(Envelope.Create("grp", "me", 1, HybridTimestamp.Zero, Kinds.Changes, new ChangesBody([.. batch])), groupKey, 1, keys);
            Assert.True(text.Length <= WireCodec.MaxTextLength);
        }
    }

    [Fact]
    public void A_long_note_and_a_file_piece_message_each_fit_in_one_relay_message()
    {
        using var keys = DeviceKeyPair.Create();
        var note = new Note { Id = Ids.New(), FamilyId = Ids.New(), Text = new string('x', 600), FileId = Ids.New(), FileSize = 1, Version = new HybridTimestamp(1, 0, Ids.New()) };
        var change = SignedChange.Create("note", note.Id, note.FamilyId, note.Version, Ids.New(), ToJson(note), keys);
        Assert.True(WireCodec.Fits(Envelope.Create("grp", "me", 1, HybridTimestamp.Zero, Kinds.Changes, new ChangesBody([change])), AeadBox.NewKey(), keys));

        var piece = new FileChunkBody(Ids.New(), 31, 32, 25 * 1024 * 1024, new string('a', 64));
        Assert.True(WireCodec.Fits(Envelope.Create("grp", "me", 1, HybridTimestamp.Zero, Kinds.FileChunk, piece), AeadBox.NewKey(), keys));
    }
}
