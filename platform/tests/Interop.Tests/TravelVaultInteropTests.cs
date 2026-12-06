using HomeTracker.Platform.Lists.Sync.Tests;
using HomeTracker.Platform.Travel.Sync.Tests;
using Phone = HomeTracker.Platform.Travel.Sync.Tests.Phone;
using Pl = HomeTracker.Platform;
using Tv = TravelVault;

namespace HomeTracker.Platform.Interop.Tests;

/// <summary>
/// A Travel Vault family where one phone moves to this app while the others still run Travel Vault (the real
/// Travel Vault code). Nobody joins again, and both sides keep syncing in both directions.
/// </summary>
public sealed class TravelVaultInteropTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 11, 17, 9, 0, 0, TimeSpan.Zero);

    // Both apps' phones read the same time.
    private readonly Pl.Core.Common.ManualClock _clock = new(Start);
    private readonly Tv.Core.Common.ManualClock _tvClock = new(Start);
    private readonly InMemoryRelay _relay;
    private readonly TvRelay _tvRelay;
    private readonly List<IDisposable> _phones = [];

    public TravelVaultInteropTests()
    {
        _relay = new InMemoryRelay(_clock);
        _tvRelay = new TvRelay(_relay);
    }

    private void Advance(TimeSpan by)
    {
        _clock.Advance(by);
        _tvClock.Advance(by);
    }

    private TvPhone TravelVaultPhone(string name)
    {
        var phone = new TvPhone(name, _tvClock, _tvRelay);
        _phones.Add(phone);
        return phone;
    }

    private Phone NewAppPhone(string name)
    {
        var phone = new Phone(name, _clock, _relay);
        _phones.Add(phone);
        return phone;
    }

    /// <summary>Mom (admin) and Dad on Travel Vault, Mom with a ticket; then Dad's phone moves to this app.</summary>
    private async Task<(TvPhone Mom, TvPhone DadBefore, Phone Dad, string FamilyId, Tv.Core.Documents.TravelDocument Ticket)> DadMovesAsync()
    {
        var mom = TravelVaultPhone("Mom");
        var dadBefore = TravelVaultPhone("Dad");
        var family = await mom.Sync.CreateFamilyAsync("Sharma Family");
        await mom.SyncAsync();
        var qr = Tv.Core.Families.InviteCodec.Encode(await mom.Sync.CreateInPersonInviteAsync(family.Id));
        await dadBefore.Sync.JoinInPersonAsync((Tv.Core.Families.InPersonInvite)Tv.Core.Families.InviteCodec.Decode(qr, _tvClock.UtcNow)!);
        for (var i = 0; i < 3; i++)
        {
            await mom.SyncAsync();
            await dadBefore.SyncAsync();
        }

        var ticket = await mom.ImportAsync(family.Id, "flight-eticket-domestic.txt");
        for (var i = 0; i < 3; i++)
        {
            await mom.SyncAsync();
            await dadBefore.SyncAsync();
        }

        Assert.NotNull(await dadBefore.DocumentService.GetAsync(ticket.Id));

        var dad = NewAppPhone("Dad (new app)");
        await Move.FromTravelVaultAsync(dadBefore, dad, family.Id);
        return (mom, dadBefore, dad, family.Id, ticket);
    }

    private static async Task Rounds(TvPhone tv, Phone moved)
    {
        for (var i = 0; i < 3; i++)
        {
            await tv.SyncAsync();
            await moved.SyncAsync();
        }
    }

    [Fact]
    public async Task The_moved_phone_has_everything_and_keeps_syncing_with_travel_vault_both_ways()
    {
        var (mom, _, dad, familyId, ticket) = await DadMovesAsync();

        // Carried over: the ticket with its file, the passengers, and searchable.
        Assert.Equal("X7KQ2P", (await dad.DocumentService.GetAsync(ticket.Id))!.Pnr);
        Assert.Equal(Pl.Core.Travel.FileAvailability.Present, (await dad.DocumentService.OpenFileAsync(ticket.Id)).Availability);
        Assert.Single(await dad.Search.SearchAsync(familyId, "priya"));

        // Travel Vault → moved phone, with the file.
        var bus = await mom.ImportAsync(familyId, "bus-ticket.txt");
        await Rounds(mom, dad);
        Assert.NotNull(await dad.DocumentService.GetAsync(bus.Id));
        Assert.Equal(Pl.Core.Travel.FileAvailability.Present, (await dad.DocumentService.OpenFileAsync(bus.Id)).Availability);

        // Moved phone → Travel Vault: an edit and a new ticket with its file.
        var onDad = (await dad.DocumentService.GetAsync(ticket.Id))!;
        onDad.Title = "Goa with the kids";
        await dad.DocumentService.UpdateAsync(onDad, [Pl.Core.Documents.TravelDocument.Fields.Title]);
        var train = await dad.ImportAsync(familyId, "train-india-style.txt");
        await Rounds(mom, dad);
        Assert.Equal("Goa with the kids", (await mom.DocumentService.GetAsync(ticket.Id))!.Title);
        Assert.NotNull(await mom.DocumentService.GetAsync(train.Id));
        Assert.Equal(Tv.Core.Vault.FileAvailability.Present, (await mom.DocumentService.OpenFileAsync(train.Id)).Availability);

        // The moved phone is still Dad in the group (same member, same keys): nobody joined again.
        var group = (await mom.Families.GetAsync(familyId))!;
        Assert.Equal(2, group.ActiveMembers.Count());
        Assert.Empty(mom.Failures.Concat(dad.Failures));
    }

    [Fact]
    public async Task A_key_rotation_by_a_travel_vault_admin_reaches_the_moved_phone()
    {
        var (mom, _, dad, familyId, _) = await DadMovesAsync();
        var grandpa = TravelVaultPhone("Grandpa");
        var qr = Tv.Core.Families.InviteCodec.Encode(await mom.Sync.CreateInPersonInviteAsync(familyId));
        await grandpa.Sync.JoinInPersonAsync((Tv.Core.Families.InPersonInvite)Tv.Core.Families.InviteCodec.Decode(qr, _tvClock.UtcNow)!);
        for (var i = 0; i < 3; i++)
        {
            await mom.SyncAsync();
            await grandpa.SyncAsync();
            await dad.SyncAsync();
        }

        await mom.Sync.RemoveMemberAsync(familyId, grandpa.Session.MemberId);
        await Rounds(mom, dad);
        Assert.Equal(2, (await dad.Families.GetAsync(familyId))!.KeyEpoch); // the new key, sealed to Dad in Travel Vault's dialect

        var hotel = await mom.ImportAsync(familyId, "hotel-booking.txt");
        await Rounds(mom, dad);
        Assert.NotNull(await dad.DocumentService.GetAsync(hotel.Id));
    }

    [Fact]
    public async Task A_moved_admin_can_still_invite_a_travel_vault_phone()
    {
        // Mom (the admin) moves; Aunt still has Travel Vault and joins with Mom's QR code.
        var momBefore = TravelVaultPhone("Mom");
        var family = await momBefore.Sync.CreateFamilyAsync("Sharma Family");
        await momBefore.SyncAsync();
        var mom = NewAppPhone("Mom (new app)");
        await Move.FromTravelVaultAsync(momBefore, mom, family.Id);

        var invite = await mom.Sync.CreateInPersonInviteAsync(family.Id);
        var qr = Pl.Core.Families.InviteCodec.Encode(invite);
        Assert.StartsWith("tv1:q:", qr); // Travel Vault can read it

        var aunt = TravelVaultPhone("Aunt");
        await aunt.Sync.JoinInPersonAsync((Tv.Core.Families.InPersonInvite)Tv.Core.Families.InviteCodec.Decode(qr, _tvClock.UtcNow)!);
        await Rounds(aunt, mom);
        Assert.True(Tv.Core.Sync.FamilySync.Admitted((await aunt.Families.GetAsync(family.Id))!));

        var ticket = await aunt.ImportAsync(family.Id, "event-ticket.txt");
        await Rounds(aunt, mom);
        Assert.NotNull(await mom.DocumentService.GetAsync(ticket.Id));
    }

    [Fact]
    public async Task A_travel_vault_phone_leaving_keeps_the_groups_sections()
    {
        var momBefore = TravelVaultPhone("Mom");
        var dad = TravelVaultPhone("Dad");
        var family = await momBefore.Sync.CreateFamilyAsync("Sharma Family");
        await momBefore.SyncAsync();
        var qr = Tv.Core.Families.InviteCodec.Encode(await momBefore.Sync.CreateInPersonInviteAsync(family.Id));
        await dad.Sync.JoinInPersonAsync((Tv.Core.Families.InPersonInvite)Tv.Core.Families.InviteCodec.Decode(qr, _tvClock.UtcNow)!);
        for (var i = 0; i < 3; i++)
        {
            await momBefore.SyncAsync();
            await dad.SyncAsync();
        }

        var mom = NewAppPhone("Mom (new app)");
        await Move.FromTravelVaultAsync(momBefore, mom, family.Id);
        var group = (await mom.Families.GetAsync(family.Id))!;
        group.SetSections([Pl.Core.Families.GroupSections.Travel], mom.Session.MemberIdIn(family.Id));
        mom.Session.Stamp(group);
        await mom.Families.SaveAsync(group);
        await mom.Events.PublishAsync(new Pl.Core.Vault.VaultChange(family.Id, Pl.Core.Vault.RecordTypes.Family, family.Id));
        await Rounds(dad, mom);

        // Travel Vault doesn't know sections: its "I'm leaving" record has none, and must not reset them.
        await dad.Sync.LeaveFamilyAsync(family.Id);
        await mom.SyncAsync();
        var after = (await mom.Families.GetAsync(family.Id))!;
        Assert.False(after.IsActiveMember(dad.Session.MemberId));
        Assert.Equal([Pl.Core.Families.GroupSections.Travel], after.Sections);
    }

    [Fact]
    public async Task A_bundle_opens_only_with_the_one_time_key_it_was_sealed_to_and_only_as_the_app_asked()
    {
        var dad = TravelVaultPhone("Dad");
        var family = await dad.Sync.CreateFamilyAsync("Sharma Family");
        var export = new Tv.Core.Handover.HandoverExport(
            dad.Session, dad.Families, new Tv.Storage.Sqlite.SqliteSettings(dad.Database), new Tv.Storage.Sqlite.SqliteSyncStore(dad.Database),
            dad.Documents, new Tv.Storage.Sqlite.SqliteTravelerRepository(dad.Database), new Tv.Storage.Sqlite.SqliteTripRepository(dad.Database), dad.DocumentService);
        using var mine = Pl.Core.Security.DeviceKeyPair.Create();
        using var someoneElse = Pl.Core.Security.DeviceKeyPair.Create();
        var sealedBundle = await export.ExportSealedAsync(mine.Public.Agreement, family.Id);

        Assert.Null(Pl.Migration.Handover.HandoverImport.Open(sealedBundle, someoneElse, Pl.Core.Security.SyncDialect.TravelVault));
        Assert.Null(Pl.Migration.Handover.HandoverImport.Open(sealedBundle, mine, Pl.Core.Security.SyncDialect.FamilyLists));

        var zip = Pl.Migration.Handover.HandoverImport.Open(sealedBundle, mine, Pl.Core.Security.SyncDialect.TravelVault)!;
        var moved = NewAppPhone("Dad (new app)");
        var import = new Pl.Migration.Handover.HandoverImport(moved.Sync, [], [], moved.Events);
        await Assert.ThrowsAsync<InvalidDataException>(() => import.RunAsync(zip, "familylists")); // asked Family Lists, got Travel Vault
        Assert.Empty(await moved.Families.ListAsync());
    }

    [Fact]
    public async Task A_private_passport_comes_over_and_stays_on_the_phone()
    {
        var (mom, dadBefore, _, familyId, _) = await DadMovesAsync();
        var passport = await dadBefore.ImportAsync(familyId, "passport-mrz.txt");
        await dadBefore.DocumentService.SetVisibilityAsync(passport.Id, Tv.Core.Documents.Visibility.Private);

        var dad = NewAppPhone("Dad (new app, again)");
        await Move.FromTravelVaultAsync(dadBefore, dad, familyId);
        var onDad = (await dad.DocumentService.GetAsync(passport.Id))!;
        Assert.Equal(Pl.Core.Documents.Visibility.Private, onDad.Visibility);
        Assert.Equal(Pl.Core.Travel.FileAvailability.Present, (await dad.DocumentService.OpenFileAsync(passport.Id)).Availability);

        await Rounds(mom, dad);
        Assert.Null(await mom.DocumentService.GetAsync(passport.Id)); // never sent
    }

    [Fact]
    public async Task A_group_this_phone_was_removed_from_does_not_come_over()
    {
        var mom = TravelVaultPhone("Mom");
        var dadBefore = TravelVaultPhone("Dad");
        var family = await mom.Sync.CreateFamilyAsync("Sharma Family");
        await mom.SyncAsync();
        var qr = Tv.Core.Families.InviteCodec.Encode(await mom.Sync.CreateInPersonInviteAsync(family.Id));
        await dadBefore.Sync.JoinInPersonAsync((Tv.Core.Families.InPersonInvite)Tv.Core.Families.InviteCodec.Decode(qr, _tvClock.UtcNow)!);
        for (var i = 0; i < 3; i++)
        {
            await mom.SyncAsync();
            await dadBefore.SyncAsync();
        }

        await mom.Sync.RemoveMemberAsync(family.Id, dadBefore.Session.MemberId);
        await dadBefore.SyncAsync();
        Assert.True(await dadBefore.Sync.IsRemovedAsync(family.Id));

        var dad = NewAppPhone("Dad (new app)");
        var report = await Move.FromTravelVaultAsync(dadBefore, dad, family.Id);
        Assert.Equal(0, report.Groups);
        Assert.Empty(await dad.Families.ListAsync());
    }

    public void Dispose()
    {
        foreach (var phone in _phones)
        {
            phone.Dispose();
        }
    }
}
