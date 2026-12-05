using HomeTracker.Platform.Core.Common;
using HomeTracker.Platform.Core.ShelfLife;
using HomeTracker.Platform.Core.Vault;

namespace HomeTracker.Platform.Core.Items;

public interface IItemRepository
{
    /// <summary>The item, including a deleted one (sync compares versions), or null.</summary>
    Task<TrackedItem?> GetAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>A group's items that aren't deleted; closed ones only when asked.</summary>
    Task<IReadOnlyList<TrackedItem>> ItemsAsync(string familyId, bool includeClosed = false, CancellationToken cancellationToken = default);

    /// <summary>Open items of every group (for the daily reminder and the home screen widget).</summary>
    Task<IReadOnlyList<TrackedItem>> AllOpenAsync(CancellationToken cancellationToken = default);

    /// <summary>The group's items with this product code, newest first, including closed ones (to name it again).</summary>
    Task<IReadOnlyList<TrackedItem>> WithBarcodeAsync(string familyId, string barcode, CancellationToken cancellationToken = default);

    /// <summary>Insert or replace.</summary>
    Task SaveAsync(TrackedItem item, CancellationToken cancellationToken = default);
}

/// <summary>Which group section an item shows in: medicine packs under Medicines, everything else under Food.</summary>
public static class ItemSections
{
    public const string Food = "food";
    public const string Medicines = "medicines";

    public static string Of(ShelfLifeCategory? category) => category?.Group == CategoryGroup.Medicine ? Medicines : Food;
}

public sealed class ItemRuleException(string message) : Exception(message);

/// <summary>
/// Use It Before's item use cases. Every change is saved here first, stamped with a new version and announced as a
/// <see cref="VaultChange"/>: sync sends it to the group, and the screens and reminders refresh.
/// </summary>
public sealed class ItemService(VaultSession session, IItemRepository repo, ItemEvaluator evaluator, VaultEvents events)
{
    public const int MaxNameLength = 100;

    public DateOnly Today => session.Today;

    /// <summary>A group's open items, evaluated (expiry, status, reminder day).</summary>
    public async Task<IReadOnlyList<ItemEvaluation>> OpenAsync(string familyId, CancellationToken ct = default) =>
        evaluator.EvaluateAll(await repo.ItemsAsync(familyId, includeClosed: false, ct), Today);

    /// <summary>Open items of every group (reminders and widget).</summary>
    public async Task<IReadOnlyList<ItemEvaluation>> AllOpenAsync(CancellationToken ct = default) =>
        evaluator.EvaluateAll(await repo.AllOpenAsync(ct), Today);

    public async Task<ItemEvaluation?> GetAsync(string id, CancellationToken ct = default) =>
        await repo.GetAsync(id, ct) is { IsDeleted: false } item ? evaluator.Evaluate(item, Today) : null;

    /// <summary>What an item being added would look like (expiry and status), before it is saved.</summary>
    public ItemEvaluation Preview(TrackedItem draft) => evaluator.Evaluate(draft, Today);

    /// <summary>The name this group gave the product last time, from its barcode.</summary>
    public async Task<TrackedItem?> LastWithBarcodeAsync(string familyId, string barcode, CancellationToken ct = default) =>
        (await repo.WithBarcodeAsync(familyId, barcode, ct)).FirstOrDefault();

    /// <summary>Adds a new item or saves an edited one.</summary>
    public async Task<TrackedItem> SaveAsync(TrackedItem item, CancellationToken ct = default)
    {
        var name = (item.Name ?? "").Trim();
        if (name.Length == 0)
        {
            throw new ItemRuleException("Give the item a name.");
        }

        if (await repo.GetAsync(item.Id, ct) is { } existing && existing.FamilyId != item.FamilyId)
        {
            throw new ItemRuleException("That item belongs to another group.");
        }

        var clean = item with
        {
            Name = name.Length > MaxNameLength ? name[..MaxNameLength].TrimEnd() : name,
            Quantity = Math.Max(1, item.Quantity),
            AddedBy = string.IsNullOrEmpty(item.AddedBy) ? session.DisplayName : item.AddedBy,
        };
        await StoreAsync(clean, ct);
        return clean;
    }

    public Task<TrackedItem?> CloseAsync(string id, ClosedReason reason, CancellationToken ct = default) =>
        UpdateAsync(id, item => ItemActions.Close(item, reason, Today), ct);

    public Task<TrackedItem?> ReopenAsync(string id, CancellationToken ct = default) =>
        UpdateAsync(id, ItemActions.Reopen, ct);

    public Task<TrackedItem?> MarkOpenedAsync(string id, ShelfLifeDuration? afterOpening, CancellationToken ct = default) =>
        UpdateAsync(id, item => ItemActions.MarkOpened(item, Today, afterOpening), ct);

    public Task<TrackedItem?> SnoozeAsync(string id, CancellationToken ct = default) =>
        UpdateAsync(id, item => ItemActions.SnoozeUntilTomorrow(item, Today), ct);

    public Task<TrackedItem?> DeleteAsync(string id, CancellationToken ct = default) =>
        UpdateAsync(id, ItemActions.Delete, ct);

    private async Task<TrackedItem?> UpdateAsync(string id, Func<TrackedItem, TrackedItem> change, CancellationToken ct)
    {
        // Closed items count too, so Reopen works on a closed one.
        if (await repo.GetAsync(id, ct) is not { IsDeleted: false } item)
        {
            return null;
        }

        var updated = change(item);
        await StoreAsync(updated, ct);
        return updated;
    }

    private async Task StoreAsync(TrackedItem item, CancellationToken ct)
    {
        session.Stamp(item);
        await repo.SaveAsync(item, ct);
        await events.PublishAsync(new VaultChange(item.FamilyId, RecordTypes.TrackedItem, item.Id), ct);
    }
}
