using System.Collections.Concurrent;
using HomeTracker.Platform.Core.Families;
using HomeTracker.Platform.Core.Security;

namespace HomeTracker.Platform.Core.Sync;

/// <summary>This phone's identity in a group carried over from another app: its member id, name and private keys there.</summary>
public sealed record GroupIdentity(string MemberId, string DisplayName, byte[] SigningPrivateKey, byte[] AgreementPrivateKey);

/// <summary>
/// A group carried over from Family Lists or Travel Vault: the group record and its keys, its dialect, this phone's
/// identity in it (null when it's the same as this app's), how far this phone had numbered its messages, and the
/// signed changes it held (so it can still answer a phone that asks for everything).
/// </summary>
public sealed record GroupImport(
    Family Family,
    IReadOnlyDictionary<int, byte[]> Keys,
    SyncDialect Dialect,
    GroupIdentity? Identity,
    long LastSequence,
    IReadOnlyList<SignedChange> ChangeLog);

/// <summary>This phone as one group knows it.</summary>
internal sealed record GroupSelf(string MemberId, string DisplayName, DeviceKeyPair Keys, SyncDialect Dialect);

/// <summary>
/// Groups carried over from other apps keep their dialect and this phone's identity in them, so their phones that
/// haven't moved yet keep syncing with this one, and nobody has to join again.
/// </summary>
public sealed partial class FamilySync
{
    private readonly ConcurrentDictionary<string, GroupSelf> _selves = new();

    /// <summary>Adds a group carried over from another app. Does nothing if this phone already has it.</summary>
    /// <returns>False when the group was already here.</returns>
    public async Task<bool> ImportGroupAsync(GroupImport import, CancellationToken cancellationToken = default)
    {
        var family = import.Family;
        if (!SafeId(family.Id) || await _families.GetAsync(family.Id, cancellationToken) is not null)
        {
            return false;
        }

        var memberId = import.Identity?.MemberId ?? _session.MemberId;
        if (!family.IsActiveMember(memberId))
        {
            throw new FamilyRuleException("This phone isn't a member of that group.");
        }

        foreach (var (epoch, key) in import.Keys)
        {
            await SaveKeyAsync(family.Id, epoch, key, cancellationToken);
        }

        await _settings.SetAsync(Keys.Dialect(family.Id), import.Dialect.Name, cancellationToken);
        if (import.Identity is { } identity && identity.MemberId != _session.MemberId)
        {
            await _settings.SetJsonAsync(Keys.Identity(family.Id), new StoredIdentity(
                identity.MemberId,
                identity.DisplayName,
                Convert.ToBase64String(_session.KeyRing.Protect(identity.SigningPrivateKey, IdentityLabel(family.Id, "signing"))),
                Convert.ToBase64String(_session.KeyRing.Protect(identity.AgreementPrivateKey, IdentityLabel(family.Id, "agreement")))), cancellationToken);
        }

        // Carry on numbering where the other app stopped: the other phones refuse numbers they've already seen.
        await _settings.SetLongAsync(Keys.MySeq(family.Id), import.LastSequence, cancellationToken);
        foreach (var change in import.ChangeLog.Where(c => c.FamilyId == family.Id))
        {
            await _store.SaveChangeAsync(change, cancellationToken);
        }

        await _families.SaveAsync(family, cancellationToken);
        _selves.TryRemove(family.Id, out _);
        await SelfAsync(family.Id, cancellationToken);
        return true;
    }

    /// <summary>Tells the session which groups have their own identity (call once the data is open).</summary>
    public async Task LoadGroupIdentitiesAsync(CancellationToken cancellationToken = default)
    {
        foreach (var family in await _families.ListAsync(cancellationToken))
        {
            await SelfAsync(family.Id, cancellationToken);
        }
    }

    /// <summary>The group's sync dialect ("fl" for groups made here or in Family Lists, "tv" for Travel Vault's).</summary>
    public async Task<SyncDialect> DialectAsync(string familyId, CancellationToken cancellationToken = default) =>
        (await SelfAsync(familyId, cancellationToken)).Dialect;

    internal async Task<GroupSelf> SelfAsync(string familyId, CancellationToken ct)
    {
        if (_selves.TryGetValue(familyId, out var cached))
        {
            return cached;
        }

        var dialect = SyncDialect.Named(await _settings.GetAsync(Keys.Dialect(familyId), ct));
        var self = Own(dialect);
        if (await _settings.GetJsonAsync<StoredIdentity>(Keys.Identity(familyId), ct) is { } stored
            && _session.KeyRing.Unprotect(Convert.FromBase64String(stored.Signing), IdentityLabel(familyId, "signing")) is { } signing
            && _session.KeyRing.Unprotect(Convert.FromBase64String(stored.Agreement), IdentityLabel(familyId, "agreement")) is { } agreement)
        {
            self = new GroupSelf(stored.MemberId, stored.DisplayName, DeviceKeyPair.Import(signing, agreement), dialect);
        }

        _session.UseGroupIdentity(familyId, self.MemberId);
        _selves[familyId] = self;
        return self;
    }

    /// <summary>This app's own identity, in a dialect (a group made here, or joined with an invite).</summary>
    private GroupSelf Own(SyncDialect dialect) => new(_session.MemberId, _session.DisplayName, _session.DeviceKeys, dialect);

    private async Task SetDialectAsync(string familyId, SyncDialect dialect, CancellationToken ct)
    {
        await _settings.SetAsync(Keys.Dialect(familyId), dialect.Name, ct);
        _selves.TryRemove(familyId, out _);
    }

    private void ForgetSelf(string familyId)
    {
        _selves.TryRemove(familyId, out _);
        _session.UseGroupIdentity(familyId, null);
    }

    private async Task<Cycle> CycleAsync(Family family, CancellationToken ct) =>
        new(family, _relays.For(family.RelayServer), await SelfAsync(family.Id, ct));

    private static string IdentityLabel(string familyId, string part) => $"group-identity/{familyId}/{part}";

    private sealed record StoredIdentity(string MemberId, string DisplayName, string Signing, string Agreement);
}
