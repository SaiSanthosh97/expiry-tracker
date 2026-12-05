namespace HomeTracker.Platform.Core.Security;

/// <summary>
/// The labels a group's phones use on the wire. Family Lists and Travel Vault grew from the same sync and differ only
/// in these, so a group carried over from either keeps its own dialect and its phones that haven't moved to this app
/// yet keep syncing with the ones that have. New groups use Family Lists' (this core came from it).
/// </summary>
/// <param name="Name">Stored with the group: "fl" or "tv".</param>
/// <param name="MessagePrefix">Relay messages: "fl2." / "tv2.".</param>
/// <param name="InvitePrefix">Invites (QR code or text): "fl1:" / "tv1:".</param>
/// <param name="JoinPrefix">Remote join messages: "flj1" / "tvj1" (followed by ".", "ok." or "no.").</param>
/// <param name="KdfPrefix">Key derivation labels: "familylists/" / "travelvault/".</param>
/// <param name="CompactJoinApproval">Family Lists compresses the join approval and sends the group only as its signed change; Travel Vault doesn't.</param>
public sealed record SyncDialect(string Name, string MessagePrefix, string InvitePrefix, string JoinPrefix, string KdfPrefix, bool CompactJoinApproval)
{
    public static readonly SyncDialect FamilyLists = new("fl", "fl2.", "fl1:", "flj1", "familylists/", CompactJoinApproval: true);

    public static readonly SyncDialect TravelVault = new("tv", "tv2.", "tv1:", "tvj1", "travelvault/", CompactJoinApproval: false);

    public static IReadOnlyList<SyncDialect> All { get; } = [FamilyLists, TravelVault];

    public static SyncDialect Named(string? name) => All.FirstOrDefault(d => d.Name == name) ?? FamilyLists;
}
