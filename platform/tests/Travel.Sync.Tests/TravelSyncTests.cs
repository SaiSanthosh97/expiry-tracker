using System.Text;
using HomeTracker.Platform.Core.Common;
using HomeTracker.Platform.Core.Documents;
using HomeTracker.Platform.Core.Families;
using HomeTracker.Platform.Core.Sync;
using HomeTracker.Platform.Core.Travel;
using HomeTracker.Platform.Lists.Sync.Tests;
using RecordTypes = HomeTracker.Platform.Core.Vault.RecordTypes;

namespace HomeTracker.Platform.Travel.Sync.Tests;

/// <summary>The Travel section between phones (Travel Vault's sync tests, on the shared sync). Mom = admin, Dad.</summary>
public sealed class TravelSyncTests : IDisposable
{
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 11, 17, 9, 0, 0, TimeSpan.Zero));
    private readonly InMemoryRelay _relay;
    private readonly List<Phone> _phones = [];

    public TravelSyncTests() => _relay = new InMemoryRelay(_clock);

    private Phone NewPhone(string name, SyncOptions? options = null)
    {
        var phone = new Phone(name, _clock, _relay, options);
        _phones.Add(phone);
        return phone;
    }

    private async Task<(Phone Mom, Phone Dad, Family Family)> FamilyOfTwoAsync(SyncOptions? options = null)
    {
        var mom = NewPhone("Mom", options);
        var dad = NewPhone("Dad", options);
        var family = await mom.Sync.CreateFamilyAsync("Sharma Family");
        await mom.SyncAsync();
        var qr = InviteCodec.Encode(await mom.Sync.CreateInPersonInviteAsync(family.Id));
        await dad.Sync.JoinInPersonAsync((InPersonInvite)InviteCodec.Decode(qr, _clock.UtcNow)!);
        await Rounds(mom, dad);
        return (mom, dad, family);
    }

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

    [Fact]
    public async Task Documents_and_their_files_reach_the_other_phone()
    {
        var (mom, dad, family) = await FamilyOfTwoAsync();
        var ticket = await mom.ImportAsync(family.Id, "flight-eticket-domestic.txt");
        await Rounds(mom, dad);

        var received = await dad.DocumentService.GetAsync(ticket.Id);
        Assert.Equal("X7KQ2P", received!.Pnr);
        var file = await dad.DocumentService.OpenFileAsync(ticket.Id);
        Assert.Equal(FileAvailability.Present, file.Availability);
        Assert.Equal(await File.ReadAllBytesAsync(Path.Combine("samples", "flight-eticket-domestic.txt")), file.Content);
        Assert.Single(await dad.Search.SearchAsync(family.Id, "priya"));
        Assert.NotEmpty(await dad.Travelers.ListAsync(family.Id)); // the passengers came too
        Assert.Empty(mom.Failures.Concat(dad.Failures));
    }

    [Fact]
    public async Task Edits_flow_back_and_the_newer_version_wins()
    {
        var (mom, dad, family) = await FamilyOfTwoAsync();
        var ticket = await mom.ImportAsync(family.Id, "train-europe.txt");
        await Rounds(mom, dad);

        var onDad = (await dad.DocumentService.GetAsync(ticket.Id))!;
        onDad.Title = "Paris with the kids";
        await dad.DocumentService.UpdateAsync(onDad, [TravelDocument.Fields.Title]);
        await Rounds(dad, mom);
        Assert.Equal("Paris with the kids", (await mom.DocumentService.GetAsync(ticket.Id))!.Title);

        await mom.DocumentService.DeleteAsync(ticket.Id);
        await Rounds(mom, dad);
        Assert.True((await dad.DocumentService.GetAsync(ticket.Id))!.IsDeleted);
    }

    [Fact]
    public async Task A_phone_away_longer_than_the_relay_keeps_messages_catches_up_from_family()
    {
        var (mom, dad, family) = await FamilyOfTwoAsync();
        var ticket = await mom.ImportAsync(family.Id, "bus-ticket.txt");
        await mom.SyncAsync();
        _clock.Advance(TimeSpan.FromDays(2)); // Dad's phone was off; the relay has forgotten everything

        for (var i = 0; i < 3; i++)
        {
            await dad.SyncAsync();
            await mom.SyncAsync();
        }

        await dad.SyncAsync();
        Assert.NotNull(await dad.DocumentService.GetAsync(ticket.Id));
        Assert.Equal(FileAvailability.Present, (await dad.DocumentService.OpenFileAsync(ticket.Id)).Availability);
    }

    [Fact]
    public async Task Private_documents_never_leave_the_phone_and_withdrawing_one_removes_family_copies()
    {
        var (mom, dad, family) = await FamilyOfTwoAsync();
        var shared = await mom.ImportAsync(family.Id, "event-ticket.txt");
        await Rounds(mom, dad);
        var fileId = shared.Files.Single().Id;
        Assert.True(await dad.Files.HasAsync(fileId));

        await mom.DocumentService.SetVisibilityAsync(shared.Id, Visibility.Private);
        await Rounds(mom, dad);
        var withdrawn = (await dad.DocumentService.GetAsync(shared.Id))!;
        Assert.True(withdrawn.IsDeleted);
        Assert.Null(withdrawn.Pnr);                        // the tombstone carries no details
        Assert.False(await dad.Files.HasAsync(fileId));    // and the file is gone from Dad's phone
        Assert.False((await mom.DocumentService.GetAsync(shared.Id))!.IsDeleted);

        var passport = await mom.ImportAsync(family.Id, "passport-mrz.txt");
        await mom.DocumentService.SetVisibilityAsync(passport.Id, Visibility.Private);
        await Rounds(mom, dad);
        var onDad = await dad.DocumentService.GetAsync(passport.Id);
        Assert.True(onDad is null || (onDad.IsDeleted && onDad.Identity is null));
        Assert.False(await dad.Files.HasAsync(passport.Files.Single().Id));
    }

    [Fact]
    public async Task A_private_documents_file_is_never_sent_even_when_asked()
    {
        var (mom, _, family) = await FamilyOfTwoAsync();
        var passport = await mom.ImportAsync(family.Id, "passport-mrz.txt");
        await mom.DocumentService.SetVisibilityAsync(passport.Id, Visibility.Private);

        // Sync reads a file only through the section; for a private document there's nothing to read.
        Assert.Null(await mom.Files.ReadAsync(family.Id, passport.Files.Single().Id));
    }

    [Fact]
    public async Task Nobody_else_may_change_my_private_document_or_move_records_between_groups()
    {
        var (mom, dad, family) = await FamilyOfTwoAsync();
        var passport = await mom.ImportAsync(family.Id, "passport-mrz.txt");
        await mom.DocumentService.SetVisibilityAsync(passport.Id, Visibility.Private);
        var office = await mom.Sync.CreateFamilyAsync("Office");
        var officeTicket = await mom.ImportAsync(office.Id, "bus-ticket.txt");

        var handlers = TravelSync.Handlers(mom.Session, mom.Documents, new Storage.Travel.SqliteTravelerRepository(mom.Database),
            new Storage.Travel.SqliteTripRepository(mom.Database), new Storage.Travel.SqliteSharedDocuments(mom.Database), mom.Files).ToDictionary(h => h.Type);
        var future = new HybridTimestamp(9_999_999_999_999, 0, "x");

        var changed = (await mom.DocumentService.GetAsync(passport.Id))!;
        changed.Visibility = Visibility.Family;
        changed.Title = "Taken over";
        changed.Version = future;
        Assert.False(await handlers[RecordTypes.Document].ApplyAsync(family.Id, changed.Id, TravelSync.Write(changed)));

        var moved = (await mom.DocumentService.GetAsync(officeTicket.Id))!;
        var json = TravelSync.Write(moved).Replace(office.Id, family.Id);
        Assert.False(await handlers[RecordTypes.Document].ApplyAsync(family.Id, moved.Id, json));
        Assert.Equal(office.Id, (await mom.DocumentService.GetAsync(officeTicket.Id))!.FamilyId);
        Assert.Empty(dad.Failures);
    }

    [Fact]
    public async Task Large_files_travel_in_chunks_and_are_verified()
    {
        var (mom, dad, family) = await FamilyOfTwoAsync(new SyncOptions { ChunkSize = 300 });
        var text = File.ReadAllText(Path.Combine("samples", "hotel-booking.txt")) + "\n" + new string('x', 1500);
        var ticket = await mom.ImportAsync(family.Id, text);
        await Rounds(mom, dad);

        var opened = await dad.DocumentService.OpenFileAsync(ticket.Id);
        Assert.Equal(FileAvailability.Present, opened.Availability);
        Assert.Equal(Encoding.UTF8.GetBytes(text), opened.Content);
    }

    [Fact]
    public async Task Viewing_a_missing_file_asks_family_immediately()
    {
        var (mom, dad, family) = await FamilyOfTwoAsync();
        var ticket = await mom.ImportAsync(family.Id, "flight-connecting-international.txt");
        await mom.SyncAsync();
        _clock.Advance(TimeSpan.FromHours(4)); // file attachments expired; the document message is still there
        await dad.SyncAsync();
        Assert.Equal(FileAvailability.Requested, (await dad.DocumentService.OpenFileAsync(ticket.Id)).Availability);

        await mom.SyncAsync();
        await dad.SyncAsync();
        Assert.Equal(FileAvailability.Present, (await dad.DocumentService.OpenFileAsync(ticket.Id)).Availability);
    }

    [Fact]
    public async Task Leaving_removes_the_groups_travel_documents_and_files_from_the_phone()
    {
        var (mom, dad, family) = await FamilyOfTwoAsync();
        var ticket = await mom.ImportAsync(family.Id, "event-ticket.txt");
        await Rounds(mom, dad);
        Assert.True(await dad.Files.HasAsync(ticket.Files.Single().Id));

        await dad.Sync.LeaveFamilyAsync(family.Id);
        Assert.Empty(await dad.DocumentService.ListAsync(family.Id));
        Assert.Empty(await dad.Travelers.ListAsync(family.Id));
        Assert.Empty(await dad.Search.SearchAsync(family.Id, "ticket"));
        Assert.False(await dad.Files.HasAsync(ticket.Files.Single().Id));
    }

    [Fact]
    public async Task Offline_changes_wait_in_the_outbox_and_go_out_when_back_online()
    {
        var (mom, dad, family) = await FamilyOfTwoAsync();
        _relay.Offline = true;
        var ticket = await mom.ImportAsync(family.Id, "train-india-style.txt");
        var report = await mom.Sync.SyncFamilyAsync(family.Id);
        Assert.NotEmpty(report.Errors);

        _relay.Offline = false;
        await Rounds(mom, dad);
        Assert.Equal(0, await mom.Sync.PendingCountAsync(family.Id));
        Assert.NotNull(await dad.DocumentService.GetAsync(ticket.Id));
    }

    public void Dispose()
    {
        foreach (var phone in _phones)
        {
            phone.Dispose();
        }
    }
}
