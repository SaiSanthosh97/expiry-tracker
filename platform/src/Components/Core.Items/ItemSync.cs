using System.Text.Json;
using HomeTracker.Platform.Core.Common;
using HomeTracker.Platform.Core.Vault;

namespace HomeTracker.Platform.Core.Items;

/// <summary>Sync handler for items: last writer wins, an item never moves to another group.</summary>
public static class ItemSync
{
    public static IEnumerable<ISyncedRecords> Handlers(IItemRepository repo) => [new Items(repo)];

    private sealed class Items(IItemRepository repo) : ISyncedRecords
    {
        public string Type => RecordTypes.TrackedItem;

        public async Task<SyncedRecord?> LoadAsync(string id, CancellationToken ct = default) =>
            await repo.GetAsync(id, ct) is { } item
                ? new SyncedRecord(item.FamilyId, JsonSerializer.Serialize(item, JsonDefaults.Options), item.Version)
                : null;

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
                || incoming.Barcode is { Length: > 20 } || incoming.AddedBy is { Length: > 80 })
            {
                return false;
            }

            var local = await repo.GetAsync(id, ct);
            if (local is not null && (local.FamilyId != familyId || !Versioning.Wins(incoming, local)))
            {
                return false;
            }

            // The photo is a file on the phone that took it: keep this phone's own, never another phone's file name.
            await repo.SaveAsync(incoming with { PhotoPath = local?.PhotoPath }, ct);
            return true;
        }
    }
}
