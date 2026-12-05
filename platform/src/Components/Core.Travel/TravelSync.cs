using System.Text.Json;
using HomeTracker.Platform.Core.Common;
using HomeTracker.Platform.Core.Documents;
using HomeTracker.Platform.Core.Security;
using HomeTracker.Platform.Core.Travelers;
using HomeTracker.Platform.Core.Trips;
using HomeTracker.Platform.Core.Vault;

namespace HomeTracker.Platform.Core.Travel;

/// <summary>Which documents this phone has sent to its group, so a document made private later is withdrawn.</summary>
public interface ISharedDocuments
{
    Task<bool> WasSharedAsync(string documentId, CancellationToken cancellationToken = default);

    Task MarkSharedAsync(string documentId, string familyId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Sync for the Travel section, with Travel Vault's rules (there they were hard-coded in its sync):
/// <list type="bullet">
/// <item>A private document is never sent. One that was shared before goes out once more as a "withdrawn" tombstone,
/// so the other phones remove their copy.</item>
/// <item>Nobody else may change my private document.</item>
/// <item>A conflict keeps the fields a person edited by hand (<see cref="DocumentConflicts"/>).</item>
/// <item>Travellers and trips: last writer wins. Nothing moves to another group.</item>
/// </list>
/// </summary>
public static class TravelSync
{
    public static IEnumerable<ISyncedRecords> Handlers(
        VaultSession session, IDocumentRepository documents, ITravelerRepository travelers, ITripRepository trips, ISharedDocuments shared, TravelFiles files) =>
        [new Documents(session, documents, shared, files), new Travelers(travelers), new Trips(trips)];

    internal static T? Read<T>(string json)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonDefaults.Options);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    public static string Write<T>(T value) => JsonSerializer.Serialize(value, JsonDefaults.Options);

    /// <summary>What other phones receive when a shared document is made private: a deleted, empty copy.</summary>
    public static TravelDocument Withdrawn(TravelDocument doc) => new()
    {
        Id = doc.Id,
        FamilyId = doc.FamilyId,
        OwnerMemberId = doc.OwnerMemberId,
        Type = doc.Type,
        Visibility = Visibility.Private,
        IsDeleted = true,
        DeletedAt = doc.UpdatedAt,
        Version = doc.Version,
        UpdatedBy = doc.UpdatedBy,
        UpdatedAt = doc.UpdatedAt,
    };

    private sealed class Documents(VaultSession session, IDocumentRepository documents, ISharedDocuments shared, TravelFiles files) : ISyncedRecords
    {
        public string Type => RecordTypes.Document;

        public async Task<SyncedRecord?> LoadAsync(string id, CancellationToken ct = default)
        {
            if (await documents.GetAsync(id, ct) is not { } doc)
            {
                return null;
            }

            if (doc.Visibility == Visibility.Private)
            {
                // Never shared: nothing to withdraw. Shared before: the others remove their copy.
                return await shared.WasSharedAsync(doc.Id, ct) ? new SyncedRecord(doc.FamilyId, Write(Withdrawn(doc)), doc.Version) : null;
            }

            await shared.MarkSharedAsync(doc.Id, doc.FamilyId, ct);

            // Files this phone added go out right after the document, once.
            var newFiles = new List<string>();
            foreach (var file in doc.Files.Where(f => f.AddedBy == session.MemberIdIn(doc.FamilyId)))
            {
                if (await files.HasAsync(file.Id, ct))
                {
                    newFiles.Add(file.Id);
                }
            }

            return new SyncedRecord(doc.FamilyId, Write(doc), doc.Version, newFiles);
        }

        public async Task<bool> ApplyAsync(string familyId, string id, string payload, CancellationToken ct = default)
        {
            if (Read<TravelDocument>(payload) is not { } incoming || incoming.Id != id || incoming.FamilyId != familyId)
            {
                return false;
            }

            var local = await documents.GetAsync(id, ct);
            if (local is not null && (local.FamilyId != familyId || !Versioning.Wins(incoming, local)))
            {
                return false;
            }

            if (local is { Visibility: Visibility.Private } && local.OwnerMemberId == session.MemberIdIn(familyId))
            {
                return false; // my private document: nobody else may change it
            }

            await documents.SaveAsync(local is null ? incoming : DocumentConflicts.Resolve(local, incoming), ct);

            // Withdrawn (made private by its owner): its files go from this phone too.
            if (local is not null && incoming.Visibility == Visibility.Private)
            {
                await files.ForgetAsync(familyId, local.Files.Select(f => f.Id), ct);
            }

            return true;
        }
    }

    private sealed class Travelers(ITravelerRepository travelers) : ISyncedRecords
    {
        public string Type => RecordTypes.Traveler;

        public async Task<SyncedRecord?> LoadAsync(string id, CancellationToken ct = default) =>
            await travelers.GetAsync(id, ct) is { } t ? new SyncedRecord(t.FamilyId, Write(t), t.Version) : null;

        public async Task<bool> ApplyAsync(string familyId, string id, string payload, CancellationToken ct = default)
        {
            if (Read<Traveler>(payload) is not { } incoming || incoming.Id != id || incoming.FamilyId != familyId
                || string.IsNullOrWhiteSpace(incoming.DisplayName) || incoming.DisplayName.Length > 100 || incoming.Aliases.Count > 50)
            {
                return false;
            }

            var local = await travelers.GetAsync(id, ct);
            if (local is not null && (local.FamilyId != familyId || !Versioning.Wins(incoming, local)))
            {
                return false;
            }

            await travelers.SaveAsync(incoming, ct);
            return true;
        }
    }

    private sealed class Trips(ITripRepository trips) : ISyncedRecords
    {
        public string Type => RecordTypes.Trip;

        public async Task<SyncedRecord?> LoadAsync(string id, CancellationToken ct = default) =>
            await trips.GetAsync(id, ct) is { } t ? new SyncedRecord(t.FamilyId, Write(t), t.Version) : null;

        public async Task<bool> ApplyAsync(string familyId, string id, string payload, CancellationToken ct = default)
        {
            if (Read<Trip>(payload) is not { } incoming || incoming.Id != id || incoming.FamilyId != familyId
                || incoming.Name is not { Length: <= 120 })
            {
                return false;
            }

            var local = await trips.GetAsync(id, ct);
            if (local is not null && (local.FamilyId != familyId || !Versioning.Wins(incoming, local)))
            {
                return false;
            }

            await trips.SaveAsync(incoming, ct);
            return true;
        }
    }
}

/// <summary>
/// The original files of travel documents (tickets, passports, visas): encrypted on the phone with a key each, and
/// shared with the group through the shared file transfer. A private document's files are never sent.
/// </summary>
public sealed class TravelFiles(VaultSession session, IDocumentRepository documents, FileVault vault, IFileKeyStore keys) : ISyncedFiles
{
    public async Task<IReadOnlyList<SyncedFileRef>> MissingAsync(string familyId, CancellationToken cancellationToken = default)
    {
        var missing = new List<SyncedFileRef>();
        foreach (var doc in await documents.ListAsync(familyId, cancellationToken))
        {
            foreach (var file in doc.Files)
            {
                if (!await HasAsync(file.Id, cancellationToken))
                {
                    missing.Add(new SyncedFileRef(file.Id, file.Size));
                }
            }
        }

        return missing;
    }

    public async Task<bool> HasAsync(string fileId, CancellationToken cancellationToken = default) =>
        await keys.GetAsync(fileId, cancellationToken) is { } wrapped && session.KeyRing.Unprotect(wrapped, Label(fileId)) is not null;

    public async Task<byte[]?> ReadAsync(string familyId, string fileId, CancellationToken cancellationToken = default)
    {
        if (await OwnerAsync(familyId, fileId, cancellationToken) is not { Visibility: not Visibility.Private })
        {
            return null; // not ours, or private: never sent
        }

        return await keys.GetAsync(fileId, cancellationToken) is { } wrapped && session.KeyRing.Unprotect(wrapped, Label(fileId)) is { } key
            ? await vault.ReadAsync(familyId, fileId, key, cancellationToken)
            : null;
    }

    public async Task<SyncedFileOwner?> StoreAsync(string familyId, string fileId, byte[] content, CancellationToken cancellationToken = default)
    {
        // Only a file a document of this group lists, with exactly the content it recorded.
        if (await OwnerAsync(familyId, fileId, cancellationToken) is not { } doc
            || doc.Files.FirstOrDefault(f => f.Id == fileId) is not { } file
            || !string.Equals(file.Sha256, Convert.ToHexStringLower(FileVault.Sha256(content)), StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var key = await vault.WriteAsync(familyId, fileId, content, cancellationToken);
        await keys.SaveAsync(fileId, familyId, session.KeyRing.Protect(key, Label(fileId)), session.Now, cancellationToken);
        return new SyncedFileOwner(RecordTypes.Document, doc.Id);
    }

    /// <summary>Deletes files from this phone (a withdrawn document's).</summary>
    public async Task ForgetAsync(string familyId, IEnumerable<string> fileIds, CancellationToken ct = default)
    {
        foreach (var id in fileIds)
        {
            vault.Delete(familyId, id);
            await keys.DeleteAsync(id, ct);
        }
    }

    private async Task<TravelDocument?> OwnerAsync(string familyId, string fileId, CancellationToken ct) =>
        (await documents.ListAsync(familyId, ct)).FirstOrDefault(d => d.Files.Any(f => f.Id == fileId));

    /// <summary>Travel Vault's key label, kept so moved files still open.</summary>
    private static string Label(string fileId) => "file/" + fileId;
}
