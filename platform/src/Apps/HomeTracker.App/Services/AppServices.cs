using HomeTracker.Platform.Core.Bills;
using HomeTracker.Platform.Core.Items;
using HomeTracker.Platform.Core.Medicines;
using HomeTracker.Platform.Core.ShelfLife;
using HomeTracker.Platform.Core.Lists;
using HomeTracker.Platform.Core.Relay;
using HomeTracker.Platform.Core.Security;
using HomeTracker.Platform.Core.Sync;
using HomeTracker.Platform.Core.Vault;
using HomeTracker.Platform.Device.Vision;
using HomeTracker.Platform.Storage.Lists;
using HomeTracker.Platform.Storage.Sqlite;
using HomeTracker.Platform.Storage.UseItBefore;

namespace HomeTracker.App.Services;

/// <summary>
/// Composition root for the open database: builds every component on top of the session, exactly as the tests wire
/// them (tests/HomeTracker.Platform.Core.Sync.Tests/Phone.cs). Created when the data opens, disposed when it closes.
/// </summary>
public sealed class AppServices : IDisposable
{
    private const string ClaudeKeySetting = "claude.apiKey";

    public AppServices(OpenedVault vault, HttpClient http, IVaultChangeHandler uiHandler)
    {
        Vault = vault;
        var db = vault.Database;
        Families = new SqliteFamilyRepository(db);
        Settings = new SqliteSettings(db);
        ListRepository = new SqliteListRepository(db);
        BillRepository = new SqliteBillRepository(db);
        Identity = new DeviceIdentityStore(Settings, vault.Session.KeyRing);
        Events = new VaultEvents([]);

        Lists = new ListService(Session, ListRepository, Events);
        var photos = new FileVault(vault.FilesFolder);
        Bills = new BillService(Session, BillRepository, ListRepository, Lists, Events, photos, new SqliteFileKeyStore(db));
        Spending = new SpendingService(ListRepository, BillRepository);

        // Use It Before: items (food and medicine packs) with their photos, and medicines.
        ItemRepository = new SqliteItemRepository(db);
        MedicineRepository = new SqliteMedicineRepository(db);
        Catalog = new ShelfLifeCatalog();
        Items = new ItemService(Session, ItemRepository, new ItemEvaluator(Catalog), Events);
        ItemPhotos = new ItemPhotos(Session, ItemRepository, photos, new SqliteFileKeyStore(db));
        Medicines = new MedicineService(Session, MedicineRepository, Events);
        TextRecognizer = new MlKitTextRecognizer();
        BarcodeScanner = new MlKitBarcodeScanner();
        PdfRasterizer = new AndroidPdfRasterizer();

        Sync = new FamilySync(
            Session, Families,
            [
                .. ListSync.Handlers(ListRepository), .. BillSync.Handlers(BillRepository, ListRepository),
                .. ItemSync.Handlers(ItemRepository, ItemPhotos), .. MedicineSync.Handlers(MedicineRepository),
            ],
            new SqliteSyncStore(db), Settings, new NtfyRelayFactory(http, "HomeTracker"), Events,
            files: [ItemPhotos], incomingFolder: vault.IncomingFolder);
        Sync.DeleteGroupRecords = (groupId, _) =>
        {
            photos.DeleteFamily(groupId);
            return Task.CompletedTask;
        };
        Sync.Failed += ex => Android.Util.Log.Warn("HomeTracker", $"Sync problem: {ex.GetType().Name}: {ex.Message}");

        Events.Add(Sync);     // signs and queues local changes
        Events.Add(uiHandler); // refreshes screens, sends soon
    }

    public OpenedVault Vault { get; }

    public VaultSession Session => Vault.Session;

    public SqliteFamilyRepository Families { get; }

    public SqliteSettings Settings { get; }

    public SqliteListRepository ListRepository { get; }

    public SqliteBillRepository BillRepository { get; }

    public SqliteItemRepository ItemRepository { get; }

    public SqliteMedicineRepository MedicineRepository { get; }

    public ShelfLifeCatalog Catalog { get; }

    public ItemService Items { get; }

    public ItemPhotos ItemPhotos { get; }

    public MedicineService Medicines { get; }

    public DeviceIdentityStore Identity { get; }

    public VaultEvents Events { get; }

    public ListService Lists { get; }

    public BillService Bills { get; }

    public SpendingService Spending { get; }

    public MlKitTextRecognizer TextRecognizer { get; }

    public MlKitBarcodeScanner BarcodeScanner { get; }

    public AndroidPdfRasterizer PdfRasterizer { get; }

    public FamilySync Sync { get; }

    /// <summary>The person's Anthropic API key, encrypted with this phone's key ring; null when none is set.</summary>
    public async Task<string?> ClaudeKeyAsync() =>
        await Settings.GetAsync(ClaudeKeySetting) is { } stored
        && Session.KeyRing.Unprotect(Convert.FromBase64String(stored), ClaudeKeySetting) is { } plain
            ? System.Text.Encoding.UTF8.GetString(plain)
            : null;

    public Task SetClaudeKeyAsync(string? key) =>
        Settings.SetAsync(ClaudeKeySetting, string.IsNullOrWhiteSpace(key)
            ? null
            : Convert.ToBase64String(Session.KeyRing.Protect(System.Text.Encoding.UTF8.GetBytes(key.Trim()), ClaudeKeySetting)));

    public void Dispose() => Vault.Dispose();
}
