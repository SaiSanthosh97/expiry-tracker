using System.Globalization;
using HomeTracker.Platform.Core.Items;
using HomeTracker.Platform.Storage.Sqlite;
using static HomeTracker.Platform.Storage.Sqlite.SqlHelpers;

namespace HomeTracker.Platform.Storage.UseItBefore;

public sealed class SqliteItemRepository(VaultDatabase db) : IItemRepository
{
    public Task<TrackedItem?> GetAsync(string id, CancellationToken cancellationToken = default) =>
        db.UseAsync(c => c.Query("SELECT json FROM tracked_items WHERE id = $id", Read, ("$id", id)).FirstOrDefault(), cancellationToken);

    public Task<IReadOnlyList<TrackedItem>> ItemsAsync(string familyId, bool includeClosed = false, CancellationToken cancellationToken = default) =>
        db.UseAsync<IReadOnlyList<TrackedItem>>(
            c => c.Query(
                $"SELECT json FROM tracked_items WHERE family_id = $f AND is_deleted = 0{(includeClosed ? "" : " AND is_closed = 0")}",
                Read,
                ("$f", familyId)),
            cancellationToken);

    public Task<IReadOnlyList<TrackedItem>> AllOpenAsync(CancellationToken cancellationToken = default) =>
        db.UseAsync<IReadOnlyList<TrackedItem>>(
            c => c.Query("SELECT json FROM tracked_items WHERE is_deleted = 0 AND is_closed = 0", Read),
            cancellationToken);

    public Task<IReadOnlyList<TrackedItem>> WithBarcodeAsync(string familyId, string barcode, CancellationToken cancellationToken = default) =>
        db.UseAsync<IReadOnlyList<TrackedItem>>(
            c => c.Query(
                "SELECT json FROM tracked_items WHERE family_id = $f AND barcode = $b AND is_deleted = 0 ORDER BY updated_at DESC",
                Read,
                ("$f", familyId), ("$b", barcode)),
            cancellationToken);

    public Task SaveAsync(TrackedItem item, CancellationToken cancellationToken = default) =>
        db.UseAsync(c => c.Run(
            """
            INSERT INTO tracked_items (id, family_id, barcode, is_closed, updated_at, version, is_deleted, json)
            VALUES ($id, $f, $b, $closed, $at, $v, $del, $json)
            ON CONFLICT (id) DO UPDATE SET barcode = $b, is_closed = $closed, updated_at = $at, version = $v, is_deleted = $del, json = $json
            """,
            null,
            ("$id", item.Id), ("$f", item.FamilyId), ("$b", item.Barcode), ("$closed", Bool(item.IsClosed)),
            ("$at", item.UpdatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)),
            ("$v", item.Version.ToString()), ("$del", Bool(item.IsDeleted)), ("$json", ToJson(item))), cancellationToken);

    private static TrackedItem Read(Microsoft.Data.Sqlite.SqliteDataReader r) => FromJson<TrackedItem>(r.GetString(0));
}
