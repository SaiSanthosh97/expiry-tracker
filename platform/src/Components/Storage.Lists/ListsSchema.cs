using HomeTracker.Platform.Storage.Sqlite;

namespace HomeTracker.Platform.Storage.Lists;

/// <summary>
/// The lists section's tables (from Family Lists): lists, months, items, bills and bill lines. Each record is one
/// JSON document (the same JSON sync sends) plus the columns needed for lookups. Never edit a released step: add one.
/// </summary>
public static class ListsSchema
{
    public static readonly SchemaModule Module = new(
        "lists",
        [
            """
            CREATE TABLE lists (
                id TEXT PRIMARY KEY, family_id TEXT NOT NULL, version TEXT NOT NULL, is_deleted INTEGER NOT NULL, json TEXT NOT NULL);
            CREATE INDEX ix_lists_family ON lists (family_id, is_deleted);

            CREATE TABLE months (
                id TEXT PRIMARY KEY, family_id TEXT NOT NULL, list_id TEXT NOT NULL, period TEXT NOT NULL,
                version TEXT NOT NULL, is_deleted INTEGER NOT NULL, json TEXT NOT NULL);
            CREATE INDEX ix_months_list ON months (list_id, is_deleted, period);

            CREATE TABLE items (
                id TEXT PRIMARY KEY, family_id TEXT NOT NULL, list_id TEXT NOT NULL, month_id TEXT,
                position INTEGER NOT NULL, created_at TEXT NOT NULL,
                version TEXT NOT NULL, is_deleted INTEGER NOT NULL, json TEXT NOT NULL);
            CREATE INDEX ix_items_list ON items (list_id, month_id, is_deleted);

            CREATE TABLE bills (
                id TEXT PRIMARY KEY, family_id TEXT NOT NULL, list_id TEXT NOT NULL, month_id TEXT NOT NULL, created_at TEXT NOT NULL,
                version TEXT NOT NULL, is_deleted INTEGER NOT NULL, json TEXT NOT NULL);
            CREATE INDEX ix_bills_month ON bills (month_id, is_deleted);
            CREATE INDEX ix_bills_list ON bills (list_id, is_deleted);

            CREATE TABLE bill_lines (
                id TEXT PRIMARY KEY, family_id TEXT NOT NULL, bill_id TEXT NOT NULL, position INTEGER NOT NULL,
                version TEXT NOT NULL, is_deleted INTEGER NOT NULL, json TEXT NOT NULL);
            CREATE INDEX ix_bill_lines_bill ON bill_lines (bill_id, is_deleted, position);
            """,
        ],
        ["bill_lines", "bills", "items", "months", "lists"]);
}
