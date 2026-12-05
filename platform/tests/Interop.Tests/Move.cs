using System.Text.Json;
using HomeTracker.Platform.Core.Security;
using HomeTracker.Platform.Core.Sync;
using HomeTracker.Platform.Core.Travel;
using HomeTracker.Platform.Travel.Sync.Tests;
using Pl = HomeTracker.Platform;
using Tv = TravelVault;

namespace HomeTracker.Platform.Interop.Tests;

/// <summary>
/// What the hand-over does for a Travel Vault phone (in the app it comes from Travel Vault's last release): the group
/// with its keys, this phone's identity and message numbering there, the signed changes it holds, the documents,
/// travellers and trips, and the files.
/// </summary>
internal static class Move
{
    public static async Task FromTravelVaultAsync(TvPhone from, Phone to, string familyId)
    {
        var tvFamily = (await from.Families.GetAsync(familyId))!;
        var keys = new Dictionary<int, byte[]>();
        foreach (var (epoch, wrapped) in await from.Families.GetAllKeysAsync(familyId))
        {
            keys[epoch] = from.Session.KeyRing.Unprotect(wrapped, $"family/{familyId}/{epoch}")!;
        }

        var (signing, agreement) = from.Session.DeviceKeys.ExportPrivate();
        var settings = new Tv.Storage.Sqlite.SqliteSettings(from.Database);
        var seq = long.Parse(await settings.GetAsync($"family.{familyId}.seq") ?? "0", System.Globalization.CultureInfo.InvariantCulture);
        var changes = (await new Tv.Storage.Sqlite.SqliteSyncStore(from.Database).ListChangesAsync(familyId))
            .Select(c => Convert<Pl.Core.Sync.SignedChange>(c))
            .ToList();

        await to.Sync.ImportGroupAsync(new GroupImport(
            Convert<Pl.Core.Families.Family>(tvFamily),
            keys,
            SyncDialect.TravelVault,
            new GroupIdentity(from.Session.MemberId, from.Session.DisplayName, signing, agreement),
            seq,
            changes));

        var handlers = TravelSync.Handlers(
            to.Session, to.Documents, new Storage.Travel.SqliteTravelerRepository(to.Database), new Storage.Travel.SqliteTripRepository(to.Database),
            new Storage.Travel.SqliteSharedDocuments(to.Database), to.Files).ToDictionary(h => h.Type);
        foreach (var traveler in await new Tv.Storage.Sqlite.SqliteTravelerRepository(from.Database).ListAsync(familyId, includeDeleted: true))
        {
            await handlers["trv"].ApplyAsync(familyId, traveler.Id, TvJson(traveler));
        }

        foreach (var trip in await new Tv.Storage.Sqlite.SqliteTripRepository(from.Database).ListAsync(familyId))
        {
            await handlers["trip"].ApplyAsync(familyId, trip.Id, TvJson(trip));
        }

        foreach (var doc in (await from.Documents.ListAsync(familyId)).Concat(await from.Documents.ListDeletedAsync(familyId)))
        {
            await handlers["doc"].ApplyAsync(familyId, doc.Id, TvJson(doc));
            foreach (var file in doc.Files)
            {
                if (await from.DocumentService.ReadLocalFileAsync(familyId, file.Id) is { } content)
                {
                    await to.Files.StoreAsync(familyId, file.Id, content);
                }
            }
        }

        await to.Search.ReindexFamilyAsync(familyId);
    }

    private static string TvJson<T>(T value) => JsonSerializer.Serialize(value, Tv.Core.Common.JsonDefaults.Options);

    private static T Convert<T>(object value) =>
        JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, value.GetType(), Tv.Core.Common.JsonDefaults.Options), Pl.Core.Common.JsonDefaults.Options)!;
}
