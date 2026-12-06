using HomeTracker.Platform.Core.Security;
using HomeTracker.Platform.Core.Travel;
using HomeTracker.Platform.Migration.Handover;
using HomeTracker.Platform.Travel.Sync.Tests;
using Tv = TravelVault;

namespace HomeTracker.Platform.Interop.Tests;

/// <summary>
/// The real hand-over, as the apps do it: Travel Vault's last release exports everything sealed to this app's one-time
/// key; this app opens it and imports it through the same checks sync uses.
/// </summary>
internal static class Move
{
    public static async Task<HandoverReport> FromTravelVaultAsync(TvPhone from, Phone to, string currentFamilyId)
    {
        var export = new Tv.Core.Handover.HandoverExport(
            from.Session, from.Families, new Tv.Storage.Sqlite.SqliteSettings(from.Database), new Tv.Storage.Sqlite.SqliteSyncStore(from.Database),
            from.Documents, new Tv.Storage.Sqlite.SqliteTravelerRepository(from.Database), new Tv.Storage.Sqlite.SqliteTripRepository(from.Database),
            from.DocumentService);
        using var oneTimeKey = DeviceKeyPair.Create();
        var sealedBundle = await export.ExportSealedAsync(oneTimeKey.Public.Agreement, currentFamilyId);

        var zip = HandoverImport.Open(sealedBundle, oneTimeKey, SyncDialect.TravelVault) ?? throw new InvalidOperationException("The bundle didn't open.");
        var handlers = TravelSync.Handlers(
            to.Session, to.Documents, new Storage.Travel.SqliteTravelerRepository(to.Database), new Storage.Travel.SqliteTripRepository(to.Database),
            new Storage.Travel.SqliteSharedDocuments(to.Database), to.Files);
        return await new HandoverImport(to.Sync, handlers, [to.Files], to.Events).RunAsync(zip, "travelvault");
    }
}
