using HomeTracker.Platform.Core.ShelfLife;

namespace HomeTracker.Platform.Core.Items;

/// <summary>State changes on an item. Each returns a changed copy; <see cref="ItemService"/> stamps and saves it.</summary>
public static class ItemActions
{
    /// <param name="afterOpening">Rule chosen by the user; null keeps the category's rule.</param>
    public static TrackedItem MarkOpened(TrackedItem item, DateOnly today, ShelfLifeDuration? afterOpening) =>
        item with
        {
            OpenedDate = today,
            AfterOpening = afterOpening ?? item.AfterOpening,
            SnoozedUntil = null,
        };

    public static TrackedItem Close(TrackedItem item, ClosedReason reason, DateOnly today) =>
        item with { ClosedDate = today, ClosedReason = reason };

    /// <summary>Undo of <see cref="Close"/>.</summary>
    public static TrackedItem Reopen(TrackedItem item) =>
        item with { ClosedDate = null, ClosedReason = null };

    /// <summary>"Remind tomorrow".</summary>
    public static TrackedItem SnoozeUntilTomorrow(TrackedItem item, DateOnly today) =>
        item with { SnoozedUntil = today.AddDays(1) };

    public static TrackedItem Delete(TrackedItem item) =>
        item with { IsDeleted = true };
}
