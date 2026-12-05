using HomeTracker.Platform.Core.Common;
using HomeTracker.Platform.Core.ShelfLife;

namespace HomeTracker.Platform.Core.Items;

public enum ClosedReason
{
    UsedUp,
    ThrownAway,
}

/// <summary>
/// Something in the house that can expire: a strip of tablets, a box of sweets, a bottle of ketchup. Items of a
/// medicine category belong to the group's Medicines section, the rest to Food (see <see cref="ItemSections"/>).
/// </summary>
public sealed record TrackedItem : IVersioned
{
    public required string Id { get; init; }

    /// <summary>The group the item belongs to (Use It Before called it a home).</summary>
    public required string FamilyId { get; init; }

    public required string Name { get; init; }

    /// <summary>A <see cref="ShelfLifeCategory.Id"/>.</summary>
    public required string CategoryId { get; init; }

    public int Quantity { get; init; } = 1;

    /// <summary>Name of the person who added the item (as they set it on their phone), when known.</summary>
    public string? AddedBy { get; init; }

    /// <summary>Product barcode (EAN/UPC), when scanned. Lets the household's own history name the product next time.</summary>
    public string? Barcode { get; init; }

    public DateOnly AddedDate { get; init; }

    /// <summary>Printed expiry, already resolved to its last usable day.</summary>
    public DateOnly? PrintedExpiry { get; init; }

    public DateOnly? ManufactureDate { get; init; }

    public ShelfLifeDuration? BestBeforeFromManufacture { get; init; }

    /// <summary>"Good for N days" for items without a printed date.</summary>
    public ShelfLifeDuration? ShelfLifeFromAdded { get; init; }

    public DateOnly? OpenedDate { get; init; }

    /// <summary>After-opening rule chosen for this item. When null, the category's rule applies.</summary>
    public ShelfLifeDuration? AfterOpening { get; init; }

    /// <summary>Overrides the category's reminder lead time for this item.</summary>
    public int? ReminderLeadDays { get; init; }

    /// <summary>"Remind tomorrow": no reminder before this day.</summary>
    public DateOnly? SnoozedUntil { get; init; }

    public DateOnly? ClosedDate { get; init; }

    public ClosedReason? ClosedReason { get; init; }

    /// <summary>
    /// The item's photo (see <see cref="ItemPhotos"/>): stored encrypted, and shared with the group's phones, which
    /// fetch it the first time they need it. Null when there's no photo.
    /// </summary>
    public string? PhotoId { get; init; }

    /// <summary>Size of the photo in bytes, so phones can check it before fetching.</summary>
    public long PhotoSize { get; init; }

    /// <summary>Set by the service on every change; the newer version wins on every phone.</summary>
    public HybridTimestamp Version { get; set; }

    /// <summary>Member id of the phone that changed it last.</summary>
    public string UpdatedBy { get; set; } = "";

    public DateTimeOffset UpdatedAt { get; set; }

    public bool IsDeleted { get; init; }

    public bool IsClosed => ClosedDate is not null;

    public static string NewId() => Guid.NewGuid().ToString("N");
}
