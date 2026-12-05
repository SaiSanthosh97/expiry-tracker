using HomeTracker.Platform.Core.Common;
using HomeTracker.Platform.Core.Items;
using HomeTracker.Platform.Core.Medicines;
using HomeTracker.Platform.Core.Relay;
using HomeTracker.Platform.Core.Security;
using HomeTracker.Platform.Core.ShelfLife;
using HomeTracker.Platform.Core.Sync;
using HomeTracker.Platform.Core.Vault;
using HomeTracker.Platform.Storage.Sqlite;
using HomeTracker.Platform.Storage.UseItBefore;

namespace HomeTracker.Platform.UseItBefore.Sync.Tests;

/// <summary>One simulated phone with the Use It Before section, wired like the app.</summary>
internal sealed class Phone : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "uib-phone-" + Guid.NewGuid().ToString("N"));

    public Phone(string name, ManualClock clock, IRelayFactory relay)
    {
        Directory.CreateDirectory(_folder);
        var (ring, _) = KeyRing.CreateNew(new InMemoryKeyVault());
        Session = new VaultSession(Ids.New(), name, ring, DeviceKeyPair.Create(), clock);
        Database = VaultDatabase.Open(Path.Combine(_folder, "vault.db"), ring.DatabaseKey(), [UseItBeforeSchema.Module]);

        Families = new SqliteFamilyRepository(Database);
        ItemRepo = new SqliteItemRepository(Database);
        MedicineRepo = new SqliteMedicineRepository(Database);
        Events = new VaultEvents([]);
        Events.HandlerFailed += ex => throw new InvalidOperationException("Handler failed", ex);
        Items = new ItemService(Session, ItemRepo, new ItemEvaluator(new ShelfLifeCatalog()), Events);
        Medicines = new MedicineService(Session, MedicineRepo, Events);
        FileKeys = new SqliteFileKeyStore(Database);
        Files = new FileVault(Path.Combine(_folder, "files"));
        Photos = new ItemPhotos(Session, ItemRepo, Files, FileKeys);
        Sync = new FamilySync(
            Session, Families, [.. ItemSync.Handlers(ItemRepo, Photos), .. MedicineSync.Handlers(MedicineRepo)],
            new SqliteSyncStore(Database), new SqliteSettings(Database), relay, Events, files: [Photos], incomingFolder: Path.Combine(_folder, "incoming"));
        Events.Add(Sync);
        Sync.Failed += ex => Failures.Add(ex);
    }

    public VaultSession Session { get; }

    public VaultDatabase Database { get; }

    public SqliteFamilyRepository Families { get; }

    public SqliteItemRepository ItemRepo { get; }

    public SqliteMedicineRepository MedicineRepo { get; }

    public VaultEvents Events { get; }

    public ItemService Items { get; }

    public SqliteFileKeyStore FileKeys { get; }

    public FileVault Files { get; }

    public ItemPhotos Photos { get; }

    public MedicineService Medicines { get; }

    public FamilySync Sync { get; }

    public List<Exception> Failures { get; } = [];

    public string Id => Session.MemberId;

    public Task SyncAsync() => Sync.SyncAllAsync();

    public void Dispose()
    {
        Database.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
