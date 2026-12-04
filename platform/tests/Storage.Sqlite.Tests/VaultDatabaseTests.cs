using System.Text;
using HomeTracker.Platform.Core.Common;
using HomeTracker.Platform.Core.Families;
using HomeTracker.Platform.Core.Security;
using static HomeTracker.Platform.Storage.Sqlite.SqlHelpers;

namespace HomeTracker.Platform.Storage.Sqlite.Tests;

public sealed class VaultDatabaseTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ht-db-" + Guid.NewGuid().ToString("N"));
    private readonly byte[] _key = AeadBox.NewKey();

    public VaultDatabaseTests() => Directory.CreateDirectory(_folder);

    private string DbPath => Path.Combine(_folder, "vault.db");

    /// <summary>A section's tables, the way the lists, Use It Before and travel sections will bring theirs.</summary>
    private static readonly SchemaModule Things = new(
        "things",
        ["CREATE TABLE things (id TEXT PRIMARY KEY, family_id TEXT NOT NULL, name TEXT NOT NULL);"],
        ["things"]);

    /// <summary>The same section after an update added a column.</summary>
    private static readonly SchemaModule ThingsV2 = Things with
    {
        Steps = [.. Things.Steps, "ALTER TABLE things ADD COLUMN note TEXT;"],
    };

    private static Task AddThingAsync(VaultDatabase db, string familyId, string name) =>
        db.UseAsync(c => c.Run("INSERT INTO things (id, family_id, name) VALUES ($id, $f, $n)", null, ("$id", Ids.New()), ("$f", familyId), ("$n", name)));

    private static Task<List<string>> ThingsAsync(VaultDatabase db, string familyId) =>
        db.UseAsync(c => c.Query("SELECT name FROM things WHERE family_id = $f ORDER BY name", r => r.GetString(0), ("$f", familyId)));

    [Fact]
    public async Task Database_file_is_encrypted_on_disk()
    {
        using (var db = VaultDatabase.Open(DbPath, _key, [Things]))
        {
            await AddThingAsync(db, "grp", "SECRET-THING-12345");
        }

        var text = Encoding.ASCII.GetString(await File.ReadAllBytesAsync(DbPath));
        Assert.DoesNotContain("SQLite format 3", text);
        Assert.DoesNotContain("SECRET-THING", text);
    }

    [Fact]
    public async Task Wrong_key_is_rejected_and_right_key_reopens()
    {
        using (var db = VaultDatabase.Open(DbPath, _key, [Things]))
        {
            await AddThingAsync(db, "grp", "Milk");
        }

        Assert.Throws<WrongKeyException>(() => VaultDatabase.Open(DbPath, AeadBox.NewKey(), [Things]));
        using var reopened = VaultDatabase.Open(DbPath, _key, [Things]);
        Assert.Equal(["Milk"], await ThingsAsync(reopened, "grp"));
    }

    [Fact]
    public async Task A_section_added_later_gets_its_tables_and_an_update_to_it_runs_once()
    {
        using (var db = VaultDatabase.Open(DbPath, _key))
        {
            await new SqliteSettings(db).SetAsync("a", "1"); // an older app: only the core's tables
        }

        using (var db = VaultDatabase.Open(DbPath, _key, [Things]))
        {
            Assert.Equal(1, await db.UseAsync(c => Migrations.Version(c, "things")));
            await AddThingAsync(db, "grp", "Milk");
        }

        using (var db = VaultDatabase.Open(DbPath, _key, [ThingsV2]))
        {
            Assert.Equal(2, await db.UseAsync(c => Migrations.Version(c, "things")));
            await db.UseAsync(c => c.Run("UPDATE things SET note = 'fridge'"));
        }

        using var again = VaultDatabase.Open(DbPath, _key, [ThingsV2]); // nothing left to run: no "duplicate column"
        Assert.Equal(["Milk"], await ThingsAsync(again, "grp"));
        Assert.Equal("1", await new SqliteSettings(again).GetAsync("a"));
        Assert.Equal(1, await again.UseAsync(c => Migrations.Version(c, "core")));
    }

    [Fact]
    public void Two_sections_with_the_same_name_or_an_unsafe_table_name_are_refused()
    {
        Assert.Throws<ArgumentException>(() => VaultDatabase.Open(DbPath, _key, [Things, ThingsV2]));
        Assert.Throws<ArgumentException>(() => VaultDatabase.Open(DbPath, _key, [Things with { Name = "x", GroupTables = ["things; DROP TABLE settings"] }]));
        Assert.Throws<ArgumentException>(() => VaultDatabase.Open(DbPath, _key, [Things with { Name = "core" }]));
    }

    [Fact]
    public async Task Group_keys_round_trip_and_leaving_a_group_removes_everything_of_it_in_every_section()
    {
        using var db = VaultDatabase.Open(DbPath, _key, [Things]);
        var families = new SqliteFamilyRepository(db);
        using var device = DeviceKeyPair.Create();
        var group = Family.Create("Our home", new Member
        {
            MemberId = "me",
            DisplayName = "Me",
            SigningPublicKey = device.Public.Signing,
            AgreementPublicKey = device.Public.Agreement,
        }, Now);
        await families.SaveAsync(group);
        await families.SaveKeyAsync(group.Id, 1, [1, 2, 3]);
        await AddThingAsync(db, group.Id, "Milk");
        await AddThingAsync(db, "another-group", "Rice");
        await new SqliteFileKeyStore(db).SaveAsync("fv1", group.Id, [9], Now);

        var loaded = (await families.GetAsync(group.Id))!;
        Assert.Equal((group.RelayTopic, "INR"), (loaded.RelayTopic, loaded.Currency));
        Assert.Equal(device.Public.Signing, loaded.Members[0].SigningPublicKey);
        Assert.Equal([1, 2, 3], await families.GetKeyAsync(group.Id, 1));
        Assert.Equal(["things", "file_keys", "family_keys"], db.GroupTables);

        await families.DeleteEverythingAsync(group.Id);
        Assert.Null(await families.GetAsync(group.Id));
        Assert.Null(await families.GetKeyAsync(group.Id, 1));
        Assert.Empty(await ThingsAsync(db, group.Id));
        Assert.Null(await new SqliteFileKeyStore(db).GetAsync("fv1"));
        Assert.Equal(["Rice"], await ThingsAsync(db, "another-group"));
    }

    [Fact]
    public async Task Settings_and_file_keys()
    {
        using var db = VaultDatabase.Open(DbPath, _key);
        var settings = new SqliteSettings(db);
        await settings.SetAsync("a", "1");
        Assert.Equal("1", await settings.GetAsync("a"));
        await settings.SetAsync("a", null);
        Assert.Null(await settings.GetAsync("a"));

        var keys = new SqliteFileKeyStore(db);
        await keys.SaveAsync("fv1", "grp", [9], Now);
        Assert.Contains("fv1", await keys.PresentAsync("grp"));
        Assert.Equal([9], await keys.GetAsync("fv1"));
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
            // WAL files can linger briefly on Windows; temp folder cleanup is best effort.
        }
    }
}
