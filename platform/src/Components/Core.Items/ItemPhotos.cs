using HomeTracker.Platform.Core.Common;
using HomeTracker.Platform.Core.Security;
using HomeTracker.Platform.Core.Vault;

namespace HomeTracker.Platform.Core.Items;

/// <summary>
/// Item photos (from Use It Before, where they were plain files shared through its own sync). Each photo is stored
/// encrypted with its own key, like bill photos, and shared with the group through the shared file transfer: the
/// phone that took it sends it right after the item; a phone that missed it asks for it again.
/// </summary>
public sealed class ItemPhotos(VaultSession session, IItemRepository repo, FileVault vault, IFileKeyStore keys) : ISyncedFiles
{
    /// <summary>Photos are shrunk to about 100 KB before they're kept; anything over this is refused.</summary>
    public const long MaxSize = 1_500_000;

    /// <summary>The same rule sync applies to every id: letters and digits only, never a path.</summary>
    public static bool IsValidId(string? id) => id is { Length: > 0 and <= 64 } && id.All(char.IsAsciiLetterOrDigit);

    /// <summary>Keeps a new photo (already shrunk) for an item of <paramref name="familyId"/>; returns its id.</summary>
    public async Task<string> KeepAsync(string familyId, byte[] jpeg, CancellationToken ct = default)
    {
        if (jpeg.LongLength is 0 or > MaxSize)
        {
            throw new ItemRuleException("That photo is too big.");
        }

        var id = Ids.New();
        await WriteAsync(familyId, id, jpeg, ct);
        return id;
    }

    /// <summary>The item's photo, or null when it has none or this phone hasn't received it yet.</summary>
    public async Task<byte[]?> ReadAsync(TrackedItem item, CancellationToken ct = default) =>
        item.PhotoId is { } id ? await OpenAsync(item.FamilyId, id, ct) : null;

    /// <summary>
    /// Deletes photos nobody needs any more: of deleted items, of items used up or thrown away (once Undo has
    /// passed, <paramref name="keepClosedFor"/>), and photos taken for an item that was never saved.
    /// </summary>
    public async Task CleanUpAsync(string familyId, TimeSpan keepClosedFor, CancellationToken ct = default)
    {
        var since = session.Now - keepClosedFor;
        var used = (await repo.ItemsAsync(familyId, includeClosed: true, ct))
            .Where(i => i.PhotoId is not null && (!i.IsClosed || i.UpdatedAt > since))
            .Select(i => i.PhotoId!)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var id in await keys.PresentAsync(familyId, ct))
        {
            // The key table is shared with other sections (bill photos): only keys sealed for an item photo are ours.
            if (!used.Contains(id) && await keys.GetAsync(id, ct) is { } wrapped && session.KeyRing.Unprotect(wrapped, Label(id)) is not null)
            {
                vault.Delete(familyId, id);
                await keys.DeleteAsync(id, ct);
            }
        }
    }

    // ------------------------------------------------------------------ ISyncedFiles

    public async Task<IReadOnlyList<SyncedFileRef>> MissingAsync(string familyId, CancellationToken cancellationToken = default)
    {
        var missing = new List<SyncedFileRef>();
        foreach (var item in await repo.ItemsAsync(familyId, includeClosed: false, cancellationToken))
        {
            if (item.PhotoId is { } id && IsValidId(id) && !await HasAsync(id, cancellationToken))
            {
                missing.Add(new SyncedFileRef(id, item.PhotoSize));
            }
        }

        return missing;
    }

    public async Task<bool> HasAsync(string fileId, CancellationToken cancellationToken = default) =>
        await keys.GetAsync(fileId, cancellationToken) is not null;

    async Task<byte[]?> ISyncedFiles.ReadAsync(string familyId, string fileId, CancellationToken cancellationToken) =>
        await OwnerAsync(familyId, fileId, cancellationToken) is not null ? await OpenAsync(familyId, fileId, cancellationToken) : null;

    public async Task<SyncedFileOwner?> StoreAsync(string familyId, string fileId, byte[] content, CancellationToken cancellationToken = default)
    {
        if (await OwnerAsync(familyId, fileId, cancellationToken) is not { } item || content.LongLength > MaxSize)
        {
            return null;
        }

        await WriteAsync(familyId, fileId, content, cancellationToken);
        return new SyncedFileOwner(RecordTypes.TrackedItem, item.Id);
    }

    // ------------------------------------------------------------------ helpers

    private async Task<TrackedItem?> OwnerAsync(string familyId, string fileId, CancellationToken ct) =>
        IsValidId(fileId) ? (await repo.ItemsAsync(familyId, includeClosed: true, ct)).FirstOrDefault(i => i.PhotoId == fileId) : null;

    private async Task WriteAsync(string familyId, string id, byte[] jpeg, CancellationToken ct)
    {
        var key = await vault.WriteAsync(familyId, id, jpeg, ct);
        await keys.SaveAsync(id, familyId, session.KeyRing.Protect(key, Label(id)), session.Now, ct);
    }

    private async Task<byte[]?> OpenAsync(string familyId, string id, CancellationToken ct) =>
        IsValidId(id) && await keys.GetAsync(id, ct) is { } wrapped && session.KeyRing.Unprotect(wrapped, Label(id)) is { } key
            ? await vault.ReadAsync(familyId, id, key, ct)
            : null;

    private static string Label(string id) => "item-photo/" + id;
}
