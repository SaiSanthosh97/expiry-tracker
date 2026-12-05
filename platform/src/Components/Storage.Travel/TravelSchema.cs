using HomeTracker.Platform.Storage.Sqlite;

namespace HomeTracker.Platform.Storage.Travel;

/// <summary>
/// The Travel section's tables (Travel Vault's, unchanged): travellers, documents with their files' hashes, trips, and
/// the full-text search index; plus which documents this phone has shared, so making one private withdraws it.
/// Each record is one JSON document (the same JSON sync sends) plus lookup columns. Never edit a released step: add one.
/// </summary>
public static class TravelSchema
{
    public static readonly SchemaModule Module = new(
        "travel",
        [
            """
            CREATE TABLE travelers (
                id TEXT PRIMARY KEY, family_id TEXT NOT NULL, version TEXT NOT NULL, is_deleted INTEGER NOT NULL, json TEXT NOT NULL);
            CREATE INDEX ix_travelers_family ON travelers (family_id);

            CREATE TABLE documents (
                id TEXT PRIMARY KEY, family_id TEXT NOT NULL, type TEXT NOT NULL, visibility TEXT NOT NULL,
                pnr TEXT, booking_ref TEXT, trip_id TEXT, starts_utc TEXT, ends_utc TEXT,
                version TEXT NOT NULL, is_deleted INTEGER NOT NULL, deleted_at TEXT, json TEXT NOT NULL);
            CREATE INDEX ix_documents_family ON documents (family_id, is_deleted, starts_utc);
            CREATE INDEX ix_documents_pnr ON documents (family_id, pnr);
            CREATE INDEX ix_documents_ref ON documents (family_id, booking_ref);
            CREATE INDEX ix_documents_trip ON documents (trip_id);

            CREATE TABLE document_files (
                file_version_id TEXT PRIMARY KEY, document_id TEXT NOT NULL, family_id TEXT NOT NULL, sha256 TEXT NOT NULL);
            CREATE INDEX ix_document_files_hash ON document_files (family_id, sha256);

            CREATE TABLE documents_shared (document_id TEXT PRIMARY KEY, family_id TEXT NOT NULL);

            CREATE TABLE trips (
                id TEXT PRIMARY KEY, family_id TEXT NOT NULL, version TEXT NOT NULL, is_deleted INTEGER NOT NULL, json TEXT NOT NULL);
            CREATE INDEX ix_trips_family ON trips (family_id);

            CREATE VIRTUAL TABLE search_index USING fts5(
                document_id UNINDEXED, family_id UNINDEXED,
                title, provider, refs, places, passengers, notes,
                tokenize = 'unicode61 remove_diacritics 2', prefix = '2 3');
            """,
        ],
        ["search_index", "documents_shared", "document_files", "documents", "trips", "travelers"]);
}
