using HomeTracker.Platform.Core.Common;
using HomeTracker.Platform.Core.Families;
using HomeTracker.Platform.Core.Security;
using HomeTracker.Platform.Core.Vault;

namespace HomeTracker.Platform.Core.Sync;

/// <summary>A Use It Before home, as its phone knew it: the shared secret key is null when the home was never shared.</summary>
public sealed record HomeUpgrade(string HomeId, string Name, byte[]? HomeKey, string RelayServer, DateTimeOffset CreatedAt, IReadOnlyList<string>? Sections = null);

/// <summary>
/// Use It Before's homes become groups when the app updates. A home had no member keys, only a secret every phone in
/// it held. Every phone that updates derives the same group id, key, relay channel and a joining secret from it, so:
/// the first one starts the group; each one announces itself with proof of the secret; any phone already in the group
/// admits it, then announces itself again so the newcomer admits it back. Within a sync or two everyone is in, with
/// no codes and no approvals. Only phones that held the home's key can do this, as before. The joining secret works for
/// <see cref="UpgradeWindow"/>, and stops as soon as anyone is removed (the group then gets a new key).
/// </summary>
public sealed partial class FamilySync
{
    public static readonly TimeSpan UpgradeWindow = TimeSpan.FromDays(60);

    /// <summary>The group a home becomes: the same id on every phone of the home.</summary>
    public static string GroupIdForHome(string homeId) => Ids.Derive("uib-home", homeId);

    /// <summary>Turns a home into a group (or finds the one another phone of the home started). Safe to repeat.</summary>
    public async Task<Family> UpgradeHomeAsync(HomeUpgrade home, CancellationToken cancellationToken = default)
    {
        var id = GroupIdForHome(home.HomeId);
        if (await _families.GetAsync(id, cancellationToken) is { } existing)
        {
            return existing;
        }

        var self = Own(SyncDialect.FamilyLists);
        var shared = home.HomeKey is { Length: 32 };
        var me = MeAsMember(self);
        me.Role = MemberRole.Admin;
        var family = new Family
        {
            Id = id,
            Name = string.IsNullOrWhiteSpace(home.Name) ? "Home" : home.Name.Trim()[..Math.Min(home.Name.Trim().Length, 60)],
            RelayServer = home.RelayServer,
            RelayTopic = shared ? "fl" + Convert.ToHexStringLower(KeyDerivation.Derive(home.HomeKey, "uib-upgrade/topic", 16)) : Family.NewTopic(),
            KeyEpoch = 1,
            Members = [me],
            CreatedAt = home.CreatedAt,
            UpdatedAt = _session.Now,
            Sections = home.Sections?.ToList(),
        };

        await SaveKeyAsync(id, 1, shared ? KeyDerivation.Derive(home.HomeKey, "uib-upgrade/key") : AeadBox.NewKey(), cancellationToken);
        _session.Stamp(family);
        await _families.SaveAsync(family, cancellationToken);
        await _events.PublishAsync(new VaultChange(id, FamilyType, id), cancellationToken);
        if (!shared)
        {
            return family;
        }

        await AddStoredInviteAsync(id, UpgradeInvite(home), cancellationToken);
        await AnnounceUpgradeAsync(family, self, cancellationToken);
        return family;
    }

    /// <summary>"I held this home's key": a join with proof of the joining secret (any member admits it).</summary>
    private async Task AnnounceUpgradeAsync(Family family, GroupSelf self, CancellationToken ct)
    {
        if ((await StoredInvitesAsync(family.Id, ct)).FirstOrDefault(i => i.Upgrade && !i.Used && i.ExpiresAt > _session.Now) is not { } invite)
        {
            return;
        }

        var card = MemberCard.Of(self.MemberId, self.DisplayName, self.Keys.Public);
        var ctx = new Cycle(family, _relays.For(family.RelayServer), self);
        await PublishAsync(ctx, Kinds.Join, new JoinBody(card, invite.InviteId, Proof(invite.JoinSecret, card)), ct);
    }

    private StoredInvite UpgradeInvite(HomeUpgrade home) => new(
        Ids.Derive("uib-upgrade", home.HomeId),
        Remote: false,
        JoinTopic: null,
        KeyDerivation.Derive(home.HomeKey!, "uib-upgrade/join", 16),
        _session.Now + UpgradeWindow,
        Used: false,
        Upgrade: true);

    /// <summary>Someone was removed, or the group got a new key: the home's secret no longer lets anyone in.</summary>
    private async Task RetireUpgradeInviteAsync(string familyId, CancellationToken ct)
    {
        var invites = await StoredInvitesAsync(familyId, ct);
        if (invites.Any(i => i.Upgrade && !i.Used))
        {
            await SetInvitesAsync(familyId, invites.Select(i => i.Upgrade ? i with { Used = true } : i).ToList(), ct);
        }
    }
}
