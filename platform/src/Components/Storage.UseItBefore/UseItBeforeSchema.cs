using HomeTracker.Platform.Storage.Sqlite;

namespace HomeTracker.Platform.Storage.UseItBefore;

/// <summary>
/// The Use It Before section's tables: items (food and medicine packs), medicines and dose records. Each record is
/// one JSON document (the same JSON sync sends) plus the columns needed for lookups. Never edit a released step: add one.
/// </summary>
public static class UseItBeforeSchema
{
    public static readonly SchemaModule Module = new(
        "useitbefore",
        [
            """
            CREATE TABLE tracked_items (
                id TEXT PRIMARY KEY, family_id TEXT NOT NULL, barcode TEXT, is_closed INTEGER NOT NULL, updated_at TEXT NOT NULL,
                version TEXT NOT NULL, is_deleted INTEGER NOT NULL, json TEXT NOT NULL);
            CREATE INDEX ix_tracked_items_family ON tracked_items (family_id, is_deleted, is_closed);
            CREATE INDEX ix_tracked_items_barcode ON tracked_items (family_id, barcode);

            CREATE TABLE medicines (
                id TEXT PRIMARY KEY, family_id TEXT NOT NULL, version TEXT NOT NULL, is_deleted INTEGER NOT NULL, json TEXT NOT NULL);
            CREATE INDEX ix_medicines_family ON medicines (family_id, is_deleted);

            CREATE TABLE doses (
                id TEXT PRIMARY KEY, family_id TEXT NOT NULL, medicine_id TEXT NOT NULL, scheduled_at TEXT NOT NULL,
                version TEXT NOT NULL, json TEXT NOT NULL);
            CREATE INDEX ix_doses_time ON doses (scheduled_at);
            CREATE INDEX ix_doses_family ON doses (family_id, scheduled_at);
            """,
        ],
        ["doses", "medicines", "tracked_items"]);
}
