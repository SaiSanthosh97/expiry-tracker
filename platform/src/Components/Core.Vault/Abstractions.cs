using HomeTracker.Platform.Core.Common;
using HomeTracker.Platform.Core.Security;

namespace HomeTracker.Platform.Core.Vault;

/// <summary>Small key/value settings (implemented by Storage.Sqlite, inside the encrypted database).</summary>
public interface ISettingsStore
{
    Task<string?> GetAsync(string key, CancellationToken cancellationToken = default);

    Task SetAsync(string key, string? value, CancellationToken cancellationToken = default);
}

/// <summary>Which files (bill photos) this phone holds, and their wrapped per-file keys.</summary>
public interface IFileKeyStore
{
    Task SaveAsync(string fileVersionId, string familyId, byte[] wrappedKey, DateTimeOffset storedAt, CancellationToken cancellationToken = default);

    Task<byte[]?> GetAsync(string fileVersionId, CancellationToken cancellationToken = default);

    Task<HashSet<string>> PresentAsync(string familyId, CancellationToken cancellationToken = default);

    Task DeleteAsync(string fileVersionId, CancellationToken cancellationToken = default);
}

/// <summary>
/// The short type tags used for synced records (on the wire and in the change log). Kept short because every
/// change message has to fit in one relay message.
/// </summary>
public static class RecordTypes
{
    public const string Family = "fam";
    public const string List = "lst";
    public const string Month = "mon";
    public const string Item = "itm";
    public const string Bill = "bil";
    public const string BillLine = "bln";

    // Use It Before section.
    public const string TrackedItem = "uib";
    public const string Medicine = "med";
    public const string Dose = "dos";

    // Travel section (Travel Vault's tags).
    public const string Document = "doc";
    public const string Traveler = "trv";
    public const string Trip = "trip";
}

/// <summary>Asks the group's phones for a file this phone doesn't have yet, right now (implemented by sync).</summary>
public interface IFileRequester
{
    Task RequestFileAsync(string familyId, string fileId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Something in the vault changed. <see cref="Type"/> is one of <see cref="RecordTypes"/>.
/// <see cref="FromSync"/> is true when it came from another phone.
/// </summary>
public sealed record VaultChange(string FamilyId, string Type, string RecordId, bool FromSync = false);

/// <summary>
/// Reacts to vault changes: the sync outbox (only local changes are sent), UI refresh. Handlers are independent;
/// one failing doesn't stop the others.
/// </summary>
public interface IVaultChangeHandler
{
    Task HandleAsync(VaultChange change, CancellationToken cancellationToken = default);
}

/// <summary>Fans a change out to every registered handler.</summary>
public sealed class VaultEvents(IEnumerable<IVaultChangeHandler> handlers)
{
    private readonly List<IVaultChangeHandler> _handlers = [.. handlers];

    public event Action<Exception>? HandlerFailed;

    public void Add(IVaultChangeHandler handler) => _handlers.Add(handler);

    public async Task PublishAsync(VaultChange change, CancellationToken cancellationToken = default)
    {
        foreach (var handler in _handlers.ToList())
        {
            try
            {
                await handler.HandleAsync(change, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                HandlerFailed?.Invoke(ex);
            }
        }
    }
}

/// <summary>Who is using the app on this phone, and the keys and clocks for this session.</summary>
public sealed class VaultSession(string memberId, string displayName, KeyRing keyRing, DeviceKeyPair deviceKeys, IClock clock)
{
    public string MemberId { get; } = memberId;

    public string DisplayName { get; set; } = displayName;

    public KeyRing KeyRing { get; } = keyRing;

    public DeviceKeyPair DeviceKeys { get; } = deviceKeys;

    public IClock Clock { get; } = clock;

    public HybridClock Versions { get; } = new(clock, memberId);

    public DateTimeOffset Now => Clock.UtcNow;

    public DateOnly Today => DateOnly.FromDateTime(Clock.UtcNow.ToLocalTime().DateTime);

    /// <summary>
    /// This phone's member id in a group. Normally <see cref="MemberId"/>; a group carried over from Family Lists or
    /// Travel Vault keeps the identity this phone had there (its keys are pinned by the other members).
    /// </summary>
    public string MemberIdIn(string familyId) => _groupMembers.TryGetValue(familyId, out var id) ? id : MemberId;

    /// <summary>Every member id this phone has, in any group.</summary>
    public bool IsMe(string? memberId) => memberId is not null && (memberId == MemberId || _groupMembers.Values.Contains(memberId));

    /// <summary>Set by sync for a group with its own identity (and cleared when the group goes).</summary>
    public void UseGroupIdentity(string familyId, string? memberId)
    {
        if (memberId is null || memberId == MemberId)
        {
            _groupMembers.TryRemove(familyId, out _);
        }
        else
        {
            _groupMembers[familyId] = memberId;
        }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _groupMembers = new();

    public void Stamp(IVersioned record) => record.Touch(Versions, MemberIdIn(record.FamilyId), Now);
}
