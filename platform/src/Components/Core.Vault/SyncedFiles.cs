namespace HomeTracker.Platform.Core.Vault;

/// <summary>A file one of a group's records refers to (a ticket PDF, a bill photo), and its size in bytes.</summary>
public sealed record SyncedFileRef(string Id, long Size);

/// <summary>The record a received file belongs to, so the screens showing it can refresh.</summary>
public sealed record SyncedFileOwner(string Type, string RecordId);

/// <summary>
/// One section's files, which family sync moves between a group's phones (ported from Travel Vault, where this was
/// tied to travel documents). Sync encrypts each file with a key derived from the group key, splits it into chunks
/// the relay accepts, and checks the whole file's SHA-256 on arrival; the section only says which files exist and
/// keeps them (encrypted on disk, see <c>FileVault</c>).
/// </summary>
public interface ISyncedFiles
{
    /// <summary>Files the group's records refer to that this phone doesn't have yet (sync asks the group for them).</summary>
    Task<IReadOnlyList<SyncedFileRef>> MissingAsync(string familyId, CancellationToken cancellationToken = default);

    /// <summary>Whether this phone already has the file.</summary>
    Task<bool> HasAsync(string fileId, CancellationToken cancellationToken = default);

    /// <summary>A file's content, when it is this section's and this phone has it; otherwise null.</summary>
    Task<byte[]?> ReadAsync(string familyId, string fileId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Keeps a file received from another phone (already decrypted and checked). Returns the record that refers to
    /// it, or null when no record of this section refers to that file (then another section may take it).
    /// </summary>
    Task<SyncedFileOwner?> StoreAsync(string familyId, string fileId, byte[] content, CancellationToken cancellationToken = default);
}
