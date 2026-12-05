using System.Text;
using HomeTracker.Platform.Core.Common;
using HomeTracker.Platform.Core.Documents;
using HomeTracker.Platform.Core.Parsing;
using HomeTracker.Platform.Core.Relay;
using HomeTracker.Platform.Core.Search;
using HomeTracker.Platform.Core.Security;
using HomeTracker.Platform.Core.Sync;
using HomeTracker.Platform.Core.Travel;
using HomeTracker.Platform.Core.Vault;
using HomeTracker.Platform.Core.Vision;
using HomeTracker.Platform.Storage.Sqlite;
using HomeTracker.Platform.Storage.Travel;

namespace HomeTracker.Platform.Travel.Sync.Tests;

/// <summary>One simulated phone with the Travel section, wired like the app.</summary>
internal sealed class Phone : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "travel-phone-" + Guid.NewGuid().ToString("N"));

    public Phone(string name, ManualClock clock, IRelayFactory relay, SyncOptions? options = null)
    {
        Directory.CreateDirectory(_folder);
        var (ring, _) = KeyRing.CreateNew(new InMemoryKeyVault());
        Session = new VaultSession(Ids.New(), name, ring, DeviceKeyPair.Create(), clock);
        Database = VaultDatabase.Open(Path.Combine(_folder, "vault.db"), ring.DatabaseKey(), [TravelSchema.Module]);

        Documents = new SqliteDocumentRepository(Database);
        var travelerRepo = new SqliteTravelerRepository(Database);
        var trips = new SqliteTripRepository(Database);
        Families = new SqliteFamilyRepository(Database);
        var fileKeys = new SqliteFileKeyStore(Database);
        var vault = new FileVault(Path.Combine(_folder, "files"));
        Files = new TravelFiles(Session, Documents, vault, fileKeys);
        Search = new SearchService(new SqliteSearchIndex(Database), Documents, travelerRepo);
        Events = new VaultEvents([Search]);
        Events.HandlerFailed += ex => throw new InvalidOperationException("Handler failed", ex);

        Travelers = new TravelerService(Session, travelerRepo, Events);
        var requester = new DeferredRequester();
        DocumentService = new DocumentService(Session, Documents, vault, fileKeys, requester, Events);
        Import = new ImportService(Session, new ContentExtractor(new NoOcr(), new NoBarcodes(), new NoPages()), Documents, travelerRepo, vault, fileKeys, Travelers, Events);
        Sync = new FamilySync(
            Session, Families, TravelSync.Handlers(Session, Documents, travelerRepo, trips, new SqliteSharedDocuments(Database), Files),
            new SqliteSyncStore(Database), new SqliteSettings(Database), relay, Events, options, files: [Files], incomingFolder: Path.Combine(_folder, "incoming"));
        Sync.DeleteGroupRecords = (groupId, _) =>
        {
            vault.DeleteFamily(groupId);
            return Task.CompletedTask;
        };
        requester.Target = Sync;
        Events.Add(Sync);
        Sync.Notice += (_, message) => Notices.Add(message);
        Sync.Failed += ex => Failures.Add(ex);
    }

    public VaultSession Session { get; }

    public VaultDatabase Database { get; }

    public SqliteDocumentRepository Documents { get; }

    public SqliteFamilyRepository Families { get; }

    public TravelFiles Files { get; }

    public SearchService Search { get; }

    public VaultEvents Events { get; }

    public TravelerService Travelers { get; }

    public DocumentService DocumentService { get; }

    public ImportService Import { get; }

    public FamilySync Sync { get; }

    public List<string> Notices { get; } = [];

    public List<Exception> Failures { get; } = [];

    public string Id => Session.MemberId;

    public async Task<TravelDocument> ImportAsync(string familyId, string sampleOrText)
    {
        var bytes = File.Exists(Path.Combine("samples", sampleOrText))
            ? await File.ReadAllBytesAsync(Path.Combine("samples", sampleOrText))
            : Encoding.UTF8.GetBytes(sampleOrText);
        var result = await Import.PrepareAsync(familyId, bytes, null);
        return await Import.SaveAsync(result.Draft ?? throw new InvalidOperationException(result.Status.ToString()));
    }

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

    private sealed class DeferredRequester : IFileRequester
    {
        public IFileRequester? Target { get; set; }

        public Task RequestFileAsync(string familyId, string fileId, CancellationToken cancellationToken = default) =>
            Target?.RequestFileAsync(familyId, fileId, cancellationToken) ?? Task.CompletedTask;
    }

    private sealed class NoOcr : ITextRecognizer
    {
        public Task<string> ReadTextAsync(byte[] image, CancellationToken cancellationToken = default) => Task.FromResult("");
    }

    private sealed class NoBarcodes : IBarcodeScanner
    {
        public Task<IReadOnlyList<Barcode>> ScanAsync(byte[] image, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<Barcode>>([]);
    }

    private sealed class NoPages : IPdfRasterizer
    {
        public Task<IReadOnlyList<byte[]>> RenderPagesAsync(byte[] pdf, int maxPages, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<byte[]>>([]);

        public int PageCount(byte[] pdf) => 0;
    }
}
