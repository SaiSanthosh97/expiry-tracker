using HomeTracker.Core.Backup;
using HomeTracker.Core.Households;
using HomeTracker.Core.Items;
using HomeTracker.Core.Medicines;
using HomeTracker.Core.ShelfLife;
using HomeTracker.Storage.Sqlite;

namespace HomeTracker.Core.Backup.Tests;

public sealed class BackupTests : IAsyncDisposable
{
    private const string Password = "a good password";
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 9, 0, 0, TimeSpan.FromHours(5.5));
    private static readonly string Photo = new string('a', 32) + ".jpg";
    private readonly List<Phone> _phones = [];

    private sealed class Phone
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"uib-{Guid.NewGuid():N}.db3");
        public SqliteHomeRepository Homes { get; }
        public SqliteItemRepository Items { get; }
        public SqliteMedicineRepository Medicines { get; }
        public Dictionary<string, byte[]> Photos { get; } = [];
        public BackupService Backup { get; }

        public Phone()
        {
            Homes = new(Path);
            Items = new(Path);
            Medicines = new(Path);
            Backup = new(Homes, Items, Medicines);
        }
    }

    private Phone NewPhone()
    {
        var phone = new Phone();
        _phones.Add(phone);
        return phone;
    }

    private static TrackedItem Item(string id, string homeId, string name, DateTimeOffset at, string? photo = null) => new()
    {
        Id = id, HomeId = homeId, Name = name, CategoryId = "sweets", AddedDate = new DateOnly(2026, 12, 20), PrintedExpiry = new DateOnly(2027, 2, 1),
        ShelfLifeFromAdded = ShelfLifeDuration.Days(7), UpdatedAt = at, PhotoPath = photo, AddedBy = "Ravi",
    };

    private async Task<(MemoryStream File, Home Home)> MakeAsync()
    {
        var old = NewPhone();
        var home = Home.CreateLocal("Amma's house", Now).StartSharing();
        await old.Homes.SaveHomeAsync(home);
        await old.Homes.SaveDeviceAsync(new FamilyDevice(home.Id, "asha", "Asha", Now, Keys: "k"));
        await old.Items.SaveAsync(Item("1", home.Id, "Laddu", Now, Photo));
        await old.Items.SaveAsync(Item("2", home.Id, "Milk", Now) with { IsDeleted = true });
        await old.Medicines.SaveMedicineAsync(new Medicine { Id = "m", HomeId = home.Id, Person = "Appa", Name = "Amlodipine", Schedule = DoseSchedule.DailyAt(new TimeOnly(9, 0)), StartDate = new DateOnly(2026, 12, 1), UpdatedAt = Now });
        await old.Medicines.SaveEventAsync(new DoseEvent("d", "m", home.Id, new DateTime(2026, 12, 2, 9, 0, 0), DoseStatus.Taken, Now));
        old.Photos[Photo] = [1, 2, 3];
        var file = new MemoryStream();
        await old.Backup.ExportAsync(file, Password, new DeviceIdentity("old-phone", "Ravi"), Now, name => Task.FromResult(old.Photos.GetValueOrDefault(name)), iterations: 1000);
        file.Position = 0;
        return (file, home);
    }

    private static Task<RestoreResult> RestoreAsync(Phone phone, OpenedBackup backup) =>
        phone.Backup.ImportAsync(backup, (name, content) => { phone.Photos[name] = content; return Task.CompletedTask; });

    [Fact]
    public async Task A_new_phone_gets_homes_items_medicines_and_photos_back()
    {
        var (file, home) = await MakeAsync();
        var phone = NewPhone();
        using var backup = await BackupFormat.OpenAsync(file, Password);

        var result = await RestoreAsync(phone, backup);

        Assert.Equal("old-phone", backup.Manifest.Device.DeviceId);
        Assert.Equal(1, result.Items);
        var restored = Assert.Single(await phone.Homes.GetHomesAsync());
        Assert.Equal(home.Key, restored.Key);
        Assert.Equal(home.Topic, restored.Topic);
        Assert.Equal("k", Assert.Single(await phone.Homes.GetDevicesAsync(home.Id)).Keys);
        var items = (await phone.Items.GetEverythingAsync()).ToDictionary(i => i.Id);
        Assert.Equal(Item("1", home.Id, "Laddu", Now, Photo), items["1"]);
        Assert.True(items["2"].IsDeleted);
        Assert.Equal([1, 2, 3], phone.Photos[Photo]);
        Assert.Equal("Appa", Assert.Single(await phone.Medicines.GetMedicinesAsync()).Person);
        Assert.Single(await phone.Medicines.GetEventsAsync(new DateTime(2026, 12, 1)));
    }

    [Fact]
    public async Task Restoring_never_undoes_newer_changes_or_a_newer_key()
    {
        var (file, home) = await MakeAsync();
        var phone = NewPhone();
        var newer = home.StartSharing();
        await phone.Homes.SaveHomeAsync(newer);
        await phone.Items.SaveAsync(Item("1", home.Id, "Laddu (big box)", Now.AddHours(1)));
        using var backup = await BackupFormat.OpenAsync(file, Password);

        var result = await RestoreAsync(phone, backup);

        Assert.Empty(result.Homes);
        Assert.Equal(newer.Topic, Assert.Single(await phone.Homes.GetHomesAsync()).Topic);
        Assert.Equal("Laddu (big box)", (await phone.Items.GetAsync("1"))!.Name);
    }

    [Fact]
    public async Task Another_password_or_file_is_refused()
    {
        var (file, _) = await MakeAsync();
        await Assert.ThrowsAsync<WrongBackupPasswordException>(() => BackupFormat.OpenAsync(file, "another password"));
        await Assert.ThrowsAsync<InvalidDataException>(() => BackupFormat.OpenAsync(new MemoryStream([1, 2, 3]), Password));
        Assert.DoesNotContain("Laddu", System.Text.Encoding.Latin1.GetString(file.ToArray()));
    }

    /// <summary>The app keeps key changes as JSON between runs, and sends them as messages.</summary>
    [Fact]
    public void Key_changes_survive_being_stored_and_sent()
    {
        var home = Home.CreateLocal("Home", Now).StartSharing();
        using var mine = HomeTracker.Core.Security.DeviceKeyPair.Create();
        using var theirs = HomeTracker.Core.Security.DeviceKeyPair.Create();
        FamilyDevice Phone(string id, HomeTracker.Core.Security.DeviceKeyPair keys) => new(home.Id, id, id, Now, Keys: HomeMembership.KeysToText(keys.Public));
        static T Again<T>(T value) => System.Text.Json.JsonSerializer.Deserialize<T>(System.Text.Json.JsonSerializer.Serialize(value, HomeTracker.Core.Sync.SyncCodec.Json), HomeTracker.Core.Sync.SyncCodec.Json)!;

        var channels = Again(HomeMembership.Remove(HomeMembership.Remove(new(), "x", Now), "y", Now));
        var pending = channels.Pending!;
        // A big family needs several messages, each complete in itself.
        var devices = Enumerable.Range(0, 24).Select(i => Phone("other" + i, mine)).Append(Phone("b", theirs)).ToList();
        var messages = HomeTracker.Core.Sync.SyncCodec.Pack(HomeMembership.KeysFor(home, pending, devices, "a"),
            some => HomeTracker.Core.Sync.SyncCodec.Encode(HomeTracker.Core.Sync.SyncCodec.Create("rekey", "a", "A", Now, HomeMembership.Sign(home.Id, home.Topic!, pending.At, pending.Devices, some, mine)), home.Key!, home.Id), 3800);
        Assert.True(messages.Count > 1);
        var (moved, after) = HomeMembership.Complete(home, channels, "id", Now);
        after = Again(after);
        Assert.Equal((home.Topic, "id"), (after.Retired[0].Topic, after.Retired[0].Since));
        Assert.Equal(home.Key, after.Retired[0].Key);
        Assert.Equal(["y"], after.Pending!.Devices);

        var results = messages.Select(m => HomeTracker.Core.Sync.SyncCodec.Decode(m, home.Key!, home.Id)!.BodyAs<RekeyBody>()!)
            .Select(body => HomeMembership.Read(home, new(), home.Topic!, "a", mine.Public, body, "b", theirs, "m", Now)).ToList();
        var followed = Assert.Single(results, r => r.Outcome == RekeyOutcome.Followed);
        Assert.Equal((moved.Topic, Convert.ToHexString(moved.Key!)), (followed.Home.Topic, Convert.ToHexString(followed.Home.Key!)));
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var phone in _phones)
        {
            await phone.Homes.DisposeAsync();
            await phone.Items.DisposeAsync();
            await phone.Medicines.DisposeAsync();
            File.Delete(phone.Path);
        }
    }
}
