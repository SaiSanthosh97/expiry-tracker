using HomeTracker.Platform.Core.Common;
using HomeTracker.Platform.Core.ExpiryEngine;
using HomeTracker.Platform.Core.Families;
using HomeTracker.Platform.Core.Items;
using HomeTracker.Platform.Core.Medicines;
using HomeTracker.Platform.Core.ShelfLife;
using HomeTracker.Platform.Core.Sync;
using HomeTracker.Platform.Lists.Sync.Tests;
using RecordTypes = HomeTracker.Platform.Core.Vault.RecordTypes;

namespace HomeTracker.Platform.UseItBefore.Sync.Tests;

/// <summary>Use It Before's items, medicines and doses between two phones (Asha = admin, Ravi) on the shared sync.</summary>
public sealed class UseItBeforeSyncTests : IDisposable
{
    // 08:00 in India on 22 November (dose times below are local wall-clock times on the test machine).
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 11, 22, 2, 30, 0, TimeSpan.Zero));
    private readonly InMemoryRelay _relay;
    private readonly List<Phone> _phones = [];

    public UseItBeforeSyncTests() => _relay = new InMemoryRelay(_clock);

    private async Task<(Phone Asha, Phone Ravi, Family Group)> GroupOfTwoAsync()
    {
        var asha = New("Asha");
        var ravi = New("Ravi");
        var group = await asha.Sync.CreateFamilyAsync("Our home");
        await asha.SyncAsync();
        var qr = InviteCodec.Encode(await asha.Sync.CreateInPersonInviteAsync(group.Id));
        await ravi.Sync.JoinInPersonAsync((InPersonInvite)InviteCodec.Decode(qr, _clock.UtcNow)!);
        await Rounds(asha, ravi);
        return (asha, ravi, group);

        Phone New(string name)
        {
            var phone = new Phone(name, _clock, _relay);
            _phones.Add(phone);
            return phone;
        }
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

    private static TrackedItem Ketchup(string groupId, DateOnly today) => new()
    {
        Id = TrackedItem.NewId(),
        FamilyId = groupId,
        Name = "Tomato ketchup",
        CategoryId = "sauces",
        AddedDate = today,
        PrintedExpiry = today.AddDays(2),
        Barcode = "8901030865084",
    };

    private static Medicine Amlodipine(string groupId, string? ringsOn) => new()
    {
        Id = Medicine.NewId(),
        FamilyId = groupId,
        Person = "Appa",
        Name = "Amlodipine 5 mg",
        Schedule = DoseSchedule.DailyAt(new TimeOnly(9, 0), new TimeOnly(21, 0)),
        StartDate = new DateOnly(2026, 11, 1),
        Stock = 10,
        ReminderMemberId = ringsOn,
    };

    [Fact]
    public async Task An_item_and_its_photo_reach_the_group_and_closing_it_comes_back()
    {
        var (asha, ravi, group) = await GroupOfTwoAsync();
        byte[] jpeg = [0xFF, 0xD8, 1, 2, 3, 4, 5, 0xFF, 0xD9];
        var photoId = await asha.Photos.KeepAsync(group.Id, jpeg);
        var item = await asha.Items.SaveAsync(Ketchup(group.Id, asha.Items.Today) with { PhotoId = photoId, PhotoSize = jpeg.Length });
        await Rounds(asha, ravi);

        var onRavi = Assert.Single(await ravi.Items.OpenAsync(group.Id));
        Assert.Equal("Tomato ketchup", onRavi.Item.Name);
        Assert.Equal("Asha", onRavi.Item.AddedBy);
        Assert.Equal(ExpiryState.UseSoon, onRavi.Status.State);
        Assert.Equal(jpeg, await ravi.Photos.ReadAsync(onRavi.Item));
        Assert.Equal(item.Id, (await ravi.Items.LastWithBarcodeAsync(group.Id, "8901030865084"))?.Id);

        await ravi.Items.CloseAsync(item.Id, ClosedReason.UsedUp);
        await Rounds(asha, ravi);

        Assert.Empty(await asha.Items.OpenAsync(group.Id));
        Assert.Empty(asha.Failures.Concat(ravi.Failures));
    }

    [Fact]
    public async Task A_phone_that_missed_the_photo_asks_for_it_again()
    {
        var (asha, ravi, group) = await GroupOfTwoAsync();
        byte[] jpeg = [0xFF, 0xD8, 9, 8, 7, 0xFF, 0xD9];
        await asha.Items.SaveAsync(Ketchup(group.Id, asha.Items.Today) with { PhotoId = await asha.Photos.KeepAsync(group.Id, jpeg), PhotoSize = jpeg.Length });
        await asha.SyncAsync();
        _clock.Advance(TimeSpan.FromHours(13)); // the relay forgot the photo before Ravi's phone came online
        await Rounds(asha, ravi);
        _clock.Advance(TimeSpan.FromHours(1));
        await Rounds(asha, ravi);

        var onRavi = Assert.Single(await ravi.Items.OpenAsync(group.Id));
        Assert.Equal(jpeg, await ravi.Photos.ReadAsync(onRavi.Item));
    }

    [Fact]
    public async Task Pulling_to_refresh_asks_for_a_missing_photo_again_straight_away()
    {
        var (asha, ravi, group) = await GroupOfTwoAsync();
        byte[] jpeg = [0xFF, 0xD8, 4, 4, 4, 0xFF, 0xD9];
        await asha.Items.SaveAsync(Ketchup(group.Id, asha.Items.Today) with { PhotoId = await asha.Photos.KeepAsync(group.Id, jpeg), PhotoSize = jpeg.Length });
        await asha.SyncAsync();
        _clock.Advance(TimeSpan.FromHours(4)); // the relay keeps files 3 hours: the photo is gone, the item isn't
        await ravi.SyncAsync();                // gets the item, asks for the photo
        await asha.SyncAsync();                // sends it again...
        _clock.Advance(TimeSpan.FromHours(4)); // ...but Ravi's phone is off until that copy is gone too
        await Rounds(ravi, asha);
        var item = Assert.Single(await ravi.Items.OpenAsync(group.Id)).Item;
        Assert.Null(await ravi.Photos.ReadAsync(item)); // asked 4 hours ago: an ordinary sync waits before asking again

        await ravi.Sync.SyncAllAsync(askForMissingFilesNow: true);
        await asha.SyncAsync();
        await ravi.SyncAsync();
        Assert.Equal(jpeg, await ravi.Photos.ReadAsync(item));
    }

    [Fact]
    public async Task Clean_up_removes_unused_item_photos_but_never_another_sections_files()
    {
        var (asha, _, group) = await GroupOfTwoAsync();
        var kept = await asha.Items.SaveAsync(Ketchup(group.Id, asha.Items.Today) with { PhotoId = await asha.Photos.KeepAsync(group.Id, [1, 2]), PhotoSize = 2 });
        var abandoned = await asha.Photos.KeepAsync(group.Id, [3, 4]); // taken on the Add screen, never saved
        var thrown = await asha.Items.SaveAsync(Ketchup(group.Id, asha.Items.Today) with { PhotoId = await asha.Photos.KeepAsync(group.Id, [5, 6]), PhotoSize = 2 });
        await asha.Items.CloseAsync(thrown.Id, ClosedReason.ThrownAway);

        // A bill photo's key in the same table (another label).
        var billPhoto = Ids.New();
        await asha.FileKeys.SaveAsync(billPhoto, group.Id, asha.Session.KeyRing.Protect([7, 7], "photo/" + billPhoto), _clock.UtcNow);

        _clock.Advance(TimeSpan.FromMinutes(10));
        await asha.Photos.CleanUpAsync(group.Id, keepClosedFor: TimeSpan.FromMinutes(5));

        Assert.NotNull(await asha.Photos.ReadAsync(kept));
        Assert.False(await asha.Photos.HasAsync(abandoned));
        Assert.False(await asha.Photos.HasAsync(thrown.PhotoId!));
        Assert.NotNull(await asha.FileKeys.GetAsync(billPhoto));
    }

    [Fact]
    public void Medicine_pack_items_belong_to_the_medicines_section()
    {
        var catalog = new ShelfLifeCatalog();
        Assert.Equal(GroupSections.Medicines, ItemSections.Of(catalog.All.First(c => c.Group == CategoryGroup.Medicine)));
        Assert.Equal(GroupSections.Food, ItemSections.Of(catalog.All.First(c => c.Group == CategoryGroup.Food)));
        Assert.Equal(GroupSections.Food, ItemSections.Of(null));
    }

    [Fact]
    public async Task A_medicine_rings_only_on_the_chosen_phone_and_a_taken_dose_shows_everywhere()
    {
        var (asha, ravi, group) = await GroupOfTwoAsync();
        var med = await asha.Medicines.SaveAsync(Amlodipine(group.Id, ringsOn: ravi.Id));
        await Rounds(asha, ravi);

        Assert.Single(await ravi.Medicines.MineAsync());
        Assert.Empty(await asha.Medicines.MineAsync());

        var nine = ravi.Medicines.Now.Date.AddHours(9);
        await ravi.Medicines.RecordAsync((await ravi.Medicines.GetAsync(med.Id))!, nine, DoseStatus.Taken);
        await Rounds(asha, ravi);

        var slot = (await asha.Medicines.TodayAsync(group.Id)).Single(s => s.ScheduledAt == nine);
        Assert.Equal(DoseState.Taken, slot.State);
        Assert.Equal("Ravi", slot.Event!.By);
        Assert.Equal(9, (await asha.Medicines.GetAsync(med.Id))!.Stock); // stock went down once, on both phones
        Assert.Equal(9, (await ravi.Medicines.GetAsync(med.Id))!.Stock);

        // Marking the same dose taken again (on the other phone) doesn't lower the stock twice.
        await asha.Medicines.RecordAsync((await asha.Medicines.GetAsync(med.Id))!, nine, DoseStatus.Taken);
        await Rounds(asha, ravi);
        Assert.Equal(9, (await ravi.Medicines.GetAsync(med.Id))!.Stock);
        Assert.Empty(asha.Failures.Concat(ravi.Failures));
    }

    [Fact]
    public async Task Later_then_taken_ends_as_taken_on_both_phones()
    {
        var (asha, ravi, group) = await GroupOfTwoAsync();
        var med = await asha.Medicines.SaveAsync(Amlodipine(group.Id, ringsOn: null));
        await Rounds(asha, ravi);
        var nine = asha.Medicines.Now.Date.AddHours(9);

        await asha.Medicines.RecordAsync(med, nine, DoseStatus.Later, nine.AddMinutes(15));
        _clock.Advance(TimeSpan.FromMinutes(1));
        await ravi.Medicines.RecordAsync(med, nine, DoseStatus.Taken);
        await Rounds(asha, ravi);

        Assert.Equal(DoseStatus.Taken, (await asha.MedicineRepo.GetDoseAsync(DoseEvent.IdFor(med.Id, nine)))!.Status);
        Assert.Equal(DoseStatus.Taken, (await ravi.MedicineRepo.GetDoseAsync(DoseEvent.IdFor(med.Id, nine)))!.Status);
    }

    [Fact]
    public async Task Records_pointing_into_another_group_or_at_another_dose_are_refused()
    {
        var (asha, ravi, home) = await GroupOfTwoAsync();
        var office = await ravi.Sync.CreateFamilyAsync("Office");
        var officeMed = await ravi.Medicines.SaveAsync(Amlodipine(office.Id, ringsOn: null));
        var officeItem = await ravi.Items.SaveAsync(Ketchup(office.Id, ravi.Items.Today));
        await Rounds(asha, ravi);

        var future = new HybridTimestamp(9_999_999_999_999, 0, "x");
        var items = ItemSync.Handlers(ravi.ItemRepo).ToDictionary(h => h.Type);
        var meds = MedicineSync.Handlers(ravi.MedicineRepo).ToDictionary(h => h.Type);
        string Json<T>(T value) => System.Text.Json.JsonSerializer.Serialize(value, JsonDefaults.Options);

        // A member of "Our home" only tries to overwrite Ravi's office item and medicine through the home group.
        var item = officeItem with { FamilyId = home.Id, Name = "Sneaky", Version = future };
        Assert.False(await items[RecordTypes.TrackedItem].ApplyAsync(home.Id, item.Id, Json(item)));
        var med = officeMed with { FamilyId = home.Id, Name = "Sneaky", Version = future };
        Assert.False(await meds[RecordTypes.Medicine].ApplyAsync(home.Id, med.Id, Json(med)));

        // ...or to record a dose of the office medicine.
        var at = ravi.Medicines.Now.Date.AddHours(9);
        var dose = new DoseEvent(DoseEvent.IdFor(officeMed.Id, at), officeMed.Id, home.Id, at, DoseStatus.Skipped, _clock.UtcNow) { Version = future };
        Assert.False(await meds[RecordTypes.Dose].ApplyAsync(home.Id, dose.Id, Json(dose)));

        // A dose record whose id doesn't match its medicine and time can't overwrite another dose.
        var homeMed = await asha.Medicines.SaveAsync(Amlodipine(home.Id, ringsOn: null));
        var mismatched = new DoseEvent(DoseEvent.IdFor(homeMed.Id, at.AddHours(12)), homeMed.Id, home.Id, at, DoseStatus.Skipped, _clock.UtcNow) { Version = future };
        Assert.False(await meds[RecordTypes.Dose].ApplyAsync(home.Id, mismatched.Id, Json(mismatched)));

        Assert.Equal("Tomato ketchup", (await ravi.Items.GetAsync(officeItem.Id))!.Item.Name);
        Assert.Equal("Amlodipine 5 mg", (await ravi.Medicines.GetAsync(officeMed.Id))!.Name);
        Assert.Empty(await ravi.MedicineRepo.DosesAsync(null, at.AddDays(-1)));
    }

    [Fact]
    public async Task Leaving_the_group_removes_its_items_and_medicines_from_the_phone()
    {
        var (asha, ravi, group) = await GroupOfTwoAsync();
        var med = await asha.Medicines.SaveAsync(Amlodipine(group.Id, ringsOn: null));
        await asha.Items.SaveAsync(Ketchup(group.Id, asha.Items.Today));
        await asha.Medicines.RecordAsync(med, asha.Medicines.Now.Date.AddHours(9), DoseStatus.Taken);
        await Rounds(asha, ravi);
        Assert.Single(await ravi.Items.OpenAsync(group.Id));

        await ravi.Sync.LeaveFamilyAsync(group.Id);

        Assert.Empty(await ravi.ItemRepo.AllOpenAsync());
        Assert.Empty(await ravi.MedicineRepo.MedicinesAsync(null, includeDeleted: true));
        Assert.Empty(await ravi.MedicineRepo.DosesAsync(null, DateTime.MinValue));
    }

    public void Dispose()
    {
        foreach (var phone in _phones)
        {
            phone.Dispose();
        }
    }
}
