using System.Text.Json;
using HomeTracker.Platform.Core.Common;
using HomeTracker.Platform.Core.Vault;

namespace HomeTracker.Platform.Core.Items;

/// <summary>Sync handler for items: last writer wins, an item never moves to another group. Photos travel as files (<see cref="ItemPhotos"/>).</summary>
public static class ItemSync
{
    /// <param name="photos">When given, a photo this phone has goes out right after its item (once), instead of waiting to be asked.</param>
    public static IEnumerable<ISyncedRecords> Handlers(IItemRepository repo, ItemPhotos? photos = null) => [new Items(repo, photos)];

    private sealed class Items(IItemRepository repo, ItemPhotos? photos) : ISyncedRecords
    {
        public string Type => RecordTypes.TrackedItem;

        public async Task<SyncedRecord?> LoadAsync(string id, CancellationToken ct = default)
        {
            if (await repo.GetAsync(id, ct) is not { } item)
            {
                return null;
            }

            IReadOnlyList<string>? newFiles = item.PhotoId is { } photo && photos is not null && await photos.HasAsync(photo, ct) ? [photo] : null;
            return new SyncedRecord(item.FamilyId, JsonSerializer.Serialize(item, JsonDefaults.Options), item.Version, newFiles);
        }

        public async Task<bool> ApplyAsync(string familyId, string id, string payload, CancellationToken ct = default)
        {
            TrackedItem? incoming;
            try
            {
                incoming = JsonSerializer.Deserialize<TrackedItem>(payload, JsonDefaults.Options);
            }
            catch (JsonException)
            {
                return false;
            }

            if (incoming is null || incoming.Id != id || incoming.FamilyId != familyId
                || string.IsNullOrWhiteSpace(incoming.Name) || incoming.Name.Length > ItemService.MaxNameLength
                || incoming.CategoryId is not { Length: > 0 and <= 60 } || incoming.Quantity is < 1 or > 9999
                || incoming.Barcode is { Length: > 20 } || incoming.AddedBy is { Length: > 80 }
                || (incoming.PhotoId is not null && (!ItemPhotos.IsValidId(incoming.PhotoId) || incoming.PhotoSize is <= 0 or > ItemPhotos.MaxSize)))
            {
                return false;
            }

            var local = await repo.GetAsync(id, ct);
            if (local is not null && (local.FamilyId != familyId || !Versioning.Wins(incoming, local)))
            {
                return false;
            }

            // The photo is a file on the phone that took it: keep this phone's own, never another phone's file name.
            await repo.SaveAsync(incoming, ct);
            return true;
        }
    }
}
