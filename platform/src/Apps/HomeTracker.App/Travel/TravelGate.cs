using HomeTracker.App.Services;

namespace HomeTracker.App.Travel;

/// <summary>
/// Travel always asks for the fingerprint, face or phone PIN (tickets, passports and visas live here), whatever the
/// optional app lock says. Once opened it stays open while the app is on screen; leaving the app closes it. If the
/// person has just unlocked the app itself, that counts: they aren't asked twice. A phone without a screen lock has
/// nothing to check with: Travel opens, and the tab says so.
/// </summary>
public sealed class TravelGate(LockService lockService)
{
    private DateTimeOffset _closedAt = DateTimeOffset.MinValue;
    private DateTimeOffset? _openedAt;

    public bool CanLock => lockService.PhoneHasScreenLock;

    public bool IsOpen =>
        !CanLock
        || (_openedAt is { } opened && opened > _closedAt)
        || (lockService.LastAuthenticated is { } proved && proved > _closedAt);

    /// <summary>The app left the screen.</summary>
    public void Close() => _closedAt = DateTimeOffset.UtcNow;

    public async Task<bool> OpenAsync()
    {
        if (IsOpen)
        {
            return true;
        }

        if (await lockService.AuthenticateAsync("Open Travel", "Tickets and passports: use your fingerprint, face or phone PIN"))
        {
            _openedAt = DateTimeOffset.UtcNow;
            return true;
        }

        return false;
    }
}
