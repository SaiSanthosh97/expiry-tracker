using HomeTracker.Platform.Device.Security;
using MauiPlatform = Microsoft.Maui.ApplicationModel.Platform;

namespace HomeTracker.App.Services;

/// <summary>
/// The optional app lock (from Travel Vault): fingerprint, face or the phone's own PIN when the app opens and after
/// it has been in the background longer than the chosen time. Off until the person turns it on in Settings; it is
/// per phone, not per group. Without a screen lock on the phone there is nothing to check the person with, and
/// Settings says so. (Travel will always ask, whatever this says: phase 4.)
/// </summary>
public sealed class LockService(AppSettings settings)
{
    private DateTimeOffset? _leftAt;
    private bool _unlocked;

    /// <summary>The current screen, as the fingerprint dialog needs it.</summary>
    public static AndroidX.Fragment.App.FragmentActivity? Activity => MauiPlatform.CurrentActivity as AndroidX.Fragment.App.FragmentActivity;

    public bool PhoneHasScreenLock => AppLock.IsAvailable(MauiPlatform.AppContext);

    public bool IsEnabled => settings.AppLock && PhoneHasScreenLock;

    /// <summary>True when the lock screen must be shown before anything else.</summary>
    public bool NeedsUnlock =>
        IsEnabled && (!_unlocked || (_leftAt is { } left && DateTimeOffset.UtcNow - left >= settings.LockAfter));

    public void Left() => _leftAt = DateTimeOffset.UtcNow;

    /// <summary>When the person last proved who they are (fingerprint, face or PIN), so Travel doesn't ask again at once.</summary>
    public DateTimeOffset? LastAuthenticated { get; private set; }

    /// <summary>Asks for the fingerprint, face or phone PIN now (Travel's own lock uses this too).</summary>
    public async Task<bool> AuthenticateAsync(string title, string subtitle)
    {
        if (Activity is not { } activity || !await AppLock.AuthenticateAsync(activity, title, subtitle))
        {
            return false;
        }

        LastAuthenticated = DateTimeOffset.UtcNow;
        return true;
    }

    public void Returned()
    {
        if (NeedsUnlock)
        {
            _unlocked = false;
        }

        _leftAt = null;
    }

    public async Task<bool> UnlockAsync()
    {
        if (!IsEnabled)
        {
            _unlocked = true;
            return true;
        }

        if (Activity is not { } activity)
        {
            return false;
        }

        _unlocked = await AuthenticateAsync($"Unlock {AppInfo.Current.Name}", "Use your fingerprint, face or phone PIN");
        _leftAt = null;
        return _unlocked;
    }

    /// <summary>Turning the lock on: check it works on this phone first, so nobody locks themselves out.</summary>
    public Task<bool> ConfirmIdentityAsync() => AuthenticateAsync("Confirm it's you", "Use your fingerprint, face or phone PIN");

    /// <summary>The person just turned the lock on and proved it works: don't ask again straight away.</summary>
    public void MarkUnlocked()
    {
        _unlocked = true;
        _leftAt = null;
    }
}
