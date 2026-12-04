using HomeTracker.Platform.Core.Common;
using HomeTracker.Platform.Core.Vault;
using HomeTracker.Platform.Storage.Sqlite;
using static HomeTracker.Platform.Storage.Sqlite.SqlHelpers;

namespace HomeTracker.Platform.Core.Sync.Tests;

/// <summary>A note, possibly with one attached file: the smallest record kind that exercises everything sync does.</summary>
public sealed class Note : IVersioned
{
    public required string Id { get; init; }

    public required string FamilyId { get; init; }

    public string Text { get; set; } = "";

    public string? FileId { get; set; }

    public long FileSize { get; set; }

    public HybridTimestamp Version { get; set; }

    public string UpdatedBy { get; set; } = "";

    public DateTimeOffset UpdatedAt { get; set; }

    public bool IsDeleted { get; set; }
}

/// <summary>
/// A test-only section, wired the way the real ones (lists, Use It Before, travel) will be: its own tables
/// (a <see cref="SchemaModule"/>), its records (<see cref="ISyncedRecords"/>) and its files (<see cref="ISyncedFiles"/>).
/// </summary>
internal sealed class NotesSection(VaultDatabase db, VaultSession session, VaultEvents events, string filesFolder) : ISyncedRecords, ISyncedFiles
{
    public const string RecordType = "note";

    public static readonly SchemaModule Schema = new(
        "notes",
        ["CREATE TABLE notes (id TEXT PRIMARY KEY, family_id TEXT NOT NULL, version TEXT NOT NULL, is_deleted INTEGER NOT NULL, json TEXT NOT NULL);"],
        ["notes"]);

    public string Type => RecordType;

    // ------------------------------------------------------------------ use cases

    public async Task<Note> AddAsync(string familyId, string text, byte[]? file = null)
    {
        var note = new Note { Id = Ids.New(), FamilyId = familyId, Text = text };
        if (file is not null)
        {
            note.FileId = Ids.New();
            note.FileSize = file.LongLength;
            await WriteFileAsync(note.FileId, file);
        }

        await SaveAsync(note);
        return note;
    }

    public async Task EditAsync(string id, string text)
    {
        var note = (await GetAsync(id))!;
        note.Text = text;
        await SaveAsync(note);
    }

    public async Task DeleteAsync(string id)
    {
        var note = (await GetAsync(id))!;
        note.IsDeleted = true;
        await SaveAsync(note);
    }

    public Task<Note?> GetAsync(string id) =>
        db.UseAsync(c => c.Query("SELECT json FROM notes WHERE id = $id", r => FromJson<Note>(r.GetString(0)), ("$id", id)).FirstOrDefault());

    /// <summary>A group's notes, oldest first (ids are time-ordered).</summary>
    public Task<List<Note>> ListAsync(string familyId) =>
        db.UseAsync(c => c.Query("SELECT json FROM notes WHERE family_id = $f AND is_deleted = 0 ORDER BY id", r => FromJson<Note>(r.GetString(0)), ("$f", familyId)));

    public async Task<List<string>> TextsAsync(string familyId) => (await ListAsync(familyId)).Select(n => n.Text).ToList();

    public Task<byte[]?> FileAsync(string fileId) =>
        File.Exists(FilePath(fileId)) ? File.ReadAllBytesAsync(FilePath(fileId)).ContinueWith(t => (byte[]?)t.Result) : Task.FromResult<byte[]?>(null);

    private async Task SaveAsync(Note note)
    {
        session.Stamp(note);
        await StoreAsync(note);
        await events.PublishAsync(new VaultChange(note.FamilyId, RecordType, note.Id));
    }

    private Task StoreAsync(Note note) =>
        db.UseAsync(c => c.Run(
            """
            INSERT INTO notes (id, family_id, version, is_deleted, json) VALUES ($id, $f, $v, $del, $json)
            ON CONFLICT (id) DO UPDATE SET version = $v, is_deleted = $del, json = $json
            """,
            null,
            ("$id", note.Id), ("$f", note.FamilyId), ("$v", note.Version.ToString()), ("$del", Bool(note.IsDeleted)), ("$json", ToJson(note))));

    // ------------------------------------------------------------------ ISyncedRecords

    public async Task<SyncedRecord?> LoadAsync(string id, CancellationToken cancellationToken = default) =>
        await GetAsync(id) is { } note
            ? new SyncedRecord(note.FamilyId, ToJson(note), note.Version, note.FileId is { } f && File.Exists(FilePath(f)) ? [f] : null)
            : null;

    public async Task<bool> ApplyAsync(string familyId, string id, string payload, CancellationToken cancellationToken = default)
    {
        Note incoming;
        try
        {
            incoming = FromJson<Note>(payload);
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }

        var local = await GetAsync(id);
        if (incoming.Id != id || incoming.FamilyId != familyId || (local is not null && (local.FamilyId != familyId || !Versioning.Wins(incoming, local))))
        {
            return false;
        }

        await StoreAsync(incoming);
        return true;
    }

    // ------------------------------------------------------------------ ISyncedFiles

    public async Task<IReadOnlyList<SyncedFileRef>> MissingAsync(string familyId, CancellationToken cancellationToken = default) =>
        (await ListAsync(familyId))
            .Where(n => n.FileId is { } f && !File.Exists(FilePath(f)))
            .Select(n => new SyncedFileRef(n.FileId!, n.FileSize))
            .ToList();

    public Task<bool> HasAsync(string fileId, CancellationToken cancellationToken = default) => Task.FromResult(File.Exists(FilePath(fileId)));

    public async Task<byte[]?> ReadAsync(string familyId, string fileId, CancellationToken cancellationToken = default) =>
        (await ListAsync(familyId)).Any(n => n.FileId == fileId) ? await FileAsync(fileId) : null;

    public async Task<SyncedFileOwner?> StoreAsync(string familyId, string fileId, byte[] content, CancellationToken cancellationToken = default)
    {
        if ((await ListAsync(familyId)).FirstOrDefault(n => n.FileId == fileId) is not { } note)
        {
            return null;
        }

        await WriteFileAsync(fileId, content);
        return new SyncedFileOwner(RecordType, note.Id);
    }

    private async Task WriteFileAsync(string fileId, byte[] content)
    {
        Directory.CreateDirectory(filesFolder);
        await File.WriteAllBytesAsync(FilePath(fileId), content);
    }

    private string FilePath(string fileId) => Path.Combine(filesFolder, fileId + ".bin");
}
