using HomeTracker.Platform.Core.Common;
using HomeTracker.Platform.Core.Families;
using HomeTracker.Platform.Core.Items;
using HomeTracker.Platform.Core.Medicines;
using HomeTracker.Platform.Core.Sync;
using HomeTracker.Platform.Lists.Sync.Tests;
using HomeTracker.Platform.UseItBefore.Sync.Tests;

namespace HomeTracker.Platform.Migration.UseItBefore.Tests;

/// <summary>
/// Use It Before updating to this app on a family's phones. Asha's and Ravi's phones shared the home "Our home" in
/// Use It Before (each has the home's key and the same items); each phone updates on its own.
/// </summary>
public sealed class HomeUpgradeTests : IDisposable
{
    private static readonly byte[] HomeKey = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 7, 7, 7, 0xFF, 0xD9];
    private const string PhotoName = "0123456789abcdef0123456789abcdef.jpg";

    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 6, 3, 30, 0, TimeSpan.Zero));
    private readonly InMemoryRelay _relay;
    private readonly List<IDisposable> _disposables = [];

    public HomeUpgradeTests() => _relay = new InMemoryRelay(_clock);

    private DateOnly Today => DateOnly.FromDateTime(_clock.UtcNow.LocalDateTime);

    /// <summary>A phone's Use It Before folder: the shared home, two items (one with a photo on this phone only if asked), a medicine and a dose.</summary>
    private OldUseItBefore OldPhone(bool withPhoto)
    {
        var old = Track(new OldUseItBefore());
        old.Home("home1", "Our home", HomeKey);
        old.Item("item-ketchup", "home1", "Tomato ketchup", Today.AddDays(2), 1_765_000_000_000, PhotoName, withPhoto ? Jpeg : null);
        old.Item("item-rice", "home1", "Basmati rice", Today.AddDays(200), 1_765_000_100_000);
        old.Medicine("med1", "home1", 1_765_000_200_000);
        old.Dose("med1", "home1", new DateTime(2026, 12, 5, 9, 0, 0), status: 0, 1_765_000_300_000);
        return old;
    }

    private async Task<Phone> UpdateAsync(string name, OldUseItBefore old)
    {
        var phone = Track(new Phone(name, _clock, _relay));
        var import = new UseItBeforeImport(phone.Sync, phone.Session, phone.ItemRepo, phone.Photos, phone.MedicineRepo, phone.Events);
        await import.RunAsync(old.DatabasePath, old.PhotosFolder, currentHomeId: "home1");
        return phone;
    }

    private static async Task Rounds(params Phone[] phones)
    {
        for (var i = 0; i < 4; i++)
        {
            foreach (var phone in phones)
            {
                await phone.SyncAsync();
            }
        }
    }

    private static string Group => FamilySync.GroupIdForHome("home1");

    [Fact]
    public async Task Two_phones_updating_at_the_same_time_end_up_in_one_group_with_everything()
    {
        // Both update before either has synced: each starts the group on its own.
        var asha = await UpdateAsync("Asha", OldPhone(withPhoto: true));
        var ravi = await UpdateAsync("Ravi", OldPhone(withPhoto: false));
        await Rounds(asha, ravi);

        foreach (var phone in new[] { asha, ravi })
        {
            var group = (await phone.Families.GetAsync(Group))!;
            Assert.Equal("Our home", group.Name);
            Assert.Equal(2, group.ActiveMembers.Count());
            Assert.True(group.IsAdmin(asha.Id) && group.IsAdmin(ravi.Id)); // everyone in a home was equal
            Assert.Equal(["Basmati rice", "Tomato ketchup"], (await phone.Items.OpenAsync(Group)).Select(e => e.Item.Name).Order());
            Assert.Single(await phone.Medicines.MedicinesAsync(Group));
            Assert.NotNull(await phone.MedicineRepo.GetDoseAsync(DoseEvent.IdFor("med1", new DateTime(2026, 12, 5, 9, 0, 0))));
        }

        // The photo was only on Asha's phone: it reaches Ravi's.
        var ketchup = (await ravi.ItemRepo.GetAsync("item-ketchup"))!;
        Assert.Equal(Jpeg, await ravi.Photos.ReadAsync(ketchup));

        // And the group syncs as usual afterwards.
        await ravi.Items.SaveAsync(new TrackedItem { Id = TrackedItem.NewId(), FamilyId = Group, Name = "Paneer", CategoryId = "packaged-food", AddedDate = Today, PrintedExpiry = Today.AddDays(3) });
        await Rounds(ravi, asha);
        Assert.Contains(await asha.Items.OpenAsync(Group), e => e.Item.Name == "Paneer");
        Assert.Empty(asha.Failures.Concat(ravi.Failures));
    }

    [Fact]
    public async Task A_phone_that_updates_days_later_still_finds_the_group()
    {
        var asha = await UpdateAsync("Asha", OldPhone(withPhoto: true));
        await Rounds(asha);
        _clock.Advance(TimeSpan.FromDays(5)); // the relay has long forgotten Asha's announcement

        var ravi = await UpdateAsync("Ravi", OldPhone(withPhoto: false));
        await Rounds(ravi, asha);

        Assert.True((await asha.Families.GetAsync(Group))!.IsActiveMember(ravi.Id));
        Assert.True((await ravi.Families.GetAsync(Group))!.IsActiveMember(asha.Id));
        Assert.Equal(Jpeg, await ravi.Photos.ReadAsync((await ravi.ItemRepo.GetAsync("item-ketchup"))!));
    }

    [Fact]
    public async Task The_same_versions_on_every_phone_so_nothing_fights()
    {
        var asha = await UpdateAsync("Asha", OldPhone(withPhoto: true));
        var ravi = await UpdateAsync("Ravi", OldPhone(withPhoto: false));
        await Rounds(asha, ravi);

        var onAsha = (await asha.ItemRepo.GetAsync("item-rice"))!;
        var onRavi = (await ravi.ItemRepo.GetAsync("item-rice"))!;
        Assert.Equal(onAsha.Version, onRavi.Version);
        Assert.Equal(UseItBeforeImport.VersionOf(1_765_000_100_000), onAsha.Version);

        // A later edit is newer than anything imported, and wins everywhere.
        await asha.Items.CloseAsync("item-rice", ClosedReason.UsedUp);
        await Rounds(asha, ravi);
        Assert.True((await ravi.ItemRepo.GetAsync("item-rice"))!.IsClosed);
    }

    [Fact]
    public async Task After_someone_is_removed_the_homes_key_no_longer_lets_anyone_in()
    {
        var asha = await UpdateAsync("Asha", OldPhone(withPhoto: true));
        var ravi = await UpdateAsync("Ravi", OldPhone(withPhoto: false));
        await Rounds(asha, ravi);

        await asha.Sync.RemoveMemberAsync(Group, ravi.Id);

        // Ravi reinstalls and updates again with his old Use It Before folder: a new phone identity, the home's key.
        var raviAgain = await UpdateAsync("Ravi again", OldPhone(withPhoto: false));
        await Rounds(raviAgain, asha);
        Assert.Null((await asha.Families.GetAsync(Group))!.Find(raviAgain.Id));
    }

    [Fact]
    public async Task A_home_never_shared_becomes_a_group_of_its_own()
    {
        var old = Track(new OldUseItBefore());
        old.Home("solo", "My flat", key: null);
        old.Item("item-milk", "solo", "Milk", Today.AddDays(1), 1_765_000_000_000);
        old.Item("item-old", null, "From before homes", Today.AddDays(9), 1_765_000_000_000); // goes to the open home
        var phone = Track(new Phone("Meera", _clock, _relay));
        var report = await new UseItBeforeImport(phone.Sync, phone.Session, phone.ItemRepo, phone.Photos, phone.MedicineRepo, phone.Events)
            .RunAsync(old.DatabasePath, old.PhotosFolder, currentHomeId: "solo");

        Assert.Equal(1, report.Groups);
        Assert.Equal(2, report.Items);
        var group = (await phone.Families.GetAsync(FamilySync.GroupIdForHome("solo")))!;
        Assert.Equal("My flat", group.Name);
        Assert.Equal([GroupSections.Food, GroupSections.Medicines], group.Sections);
        Assert.Equal(2, (await phone.Items.OpenAsync(group.Id)).Count);
    }

    [Fact]
    public async Task Running_it_twice_changes_nothing()
    {
        var old = OldPhone(withPhoto: true);
        var phone = Track(new Phone("Asha", _clock, _relay));
        var import = new UseItBeforeImport(phone.Sync, phone.Session, phone.ItemRepo, phone.Photos, phone.MedicineRepo, phone.Events);
        await import.RunAsync(old.DatabasePath, old.PhotosFolder, "home1");
        await import.RunAsync(old.DatabasePath, old.PhotosFolder, "home1");

        Assert.Single(await phone.Families.ListAsync());
        Assert.Equal(2, (await phone.Items.OpenAsync(Group)).Count);
        Assert.Equal(Jpeg, await phone.Photos.ReadAsync((await phone.ItemRepo.GetAsync("item-ketchup"))!));
    }

    private T Track<T>(T disposable)
        where T : IDisposable
    {
        _disposables.Add(disposable);
        return disposable;
    }

    public void Dispose()
    {
        foreach (var d in _disposables)
        {
            d.Dispose();
        }
    }
}
