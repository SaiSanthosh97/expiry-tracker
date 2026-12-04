using HomeTracker.Platform.Core.Common;
using HomeTracker.Platform.Core.Relay;
using HomeTracker.Platform.Core.Security;
using HomeTracker.Platform.Core.Vault;
using HomeTracker.Platform.Storage.Sqlite;

namespace HomeTracker.Platform.Core.Sync.Tests;

/// <summary>One simulated phone: its own encrypted database, file folders, keys and services, wired like the app.</summary>
internal sealed class Phone : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ht-phone-" + Guid.NewGuid().ToString("N"));

    public Phone(string name, ManualClock clock, IRelayFactory relay, SyncOptions? options = null)
    {
        Name = name;
        Directory.CreateDirectory(_folder);
        var (ring, _) = KeyRing.CreateNew(new InMemoryKeyVault());
        Session = new VaultSession(Ids.New(), name, ring, DeviceKeyPair.Create(), clock);
        Database = VaultDatabase.Open(Path.Combine(_folder, "vault.db"), ring.DatabaseKey(), [NotesSection.Schema]);

        Families = new SqliteFamilyRepository(Database);
        Events = new VaultEvents([]);
        Events.HandlerFailed += ex => throw new InvalidOperationException("Handler failed", ex);
        Notes = new NotesSection(Database, Session, Events, FilesFolder);
        Sync = new FamilySync(
            Session, Families, [Notes], new SqliteSyncStore(Database), new SqliteSettings(Database), relay, Events, options,
            files: [Notes], incomingFolder: IncomingFolder);
        Sync.DeleteGroupRecords = (_, _) =>
        {
            if (Directory.Exists(FilesFolder))
            {
                Directory.Delete(FilesFolder, recursive: true);
            }

            return Task.CompletedTask;
        };
        Events.Add(Sync);
        Sync.Notice += (_, message) => Notices.Add(message);
        Sync.Failed += ex => Failures.Add(ex);
    }

    public string Name { get; }

    public VaultSession Session { get; }

    public VaultDatabase Database { get; }

    public SqliteFamilyRepository Families { get; }

    public VaultEvents Events { get; }

    public NotesSection Notes { get; }

    public FamilySync Sync { get; }

    public List<string> Notices { get; } = [];

    public List<Exception> Failures { get; } = [];

    public string Id => Session.MemberId;

    public string FilesFolder => Path.Combine(_folder, "files");

    public string IncomingFolder => Path.Combine(_folder, "incoming");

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
