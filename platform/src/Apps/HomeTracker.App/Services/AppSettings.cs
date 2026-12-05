namespace HomeTracker.App.Services;

/// <summary>
/// UI preferences (Android SharedPreferences). Only non-sensitive values live here: which group is open, switches,
/// update-check time. Lists, bills, keys and the Claude API key are in the encrypted database.
/// </summary>
public sealed class AppSettings
{
    private static IPreferences P => Preferences.Default;

    public string? CurrentGroupId
    {
        get => P.Get<string?>("group.current", null);
        set => P.Set("group.current", value);
    }

    /// <summary>Read bills with Claude (needs an API key) instead of on the phone.</summary>
    public bool UseClaude
    {
        get => P.Get("bills.claude", false);
        set => P.Set("bills.claude", value);
    }

    /// <summary>Ask for fingerprint / face / phone PIN when the app opens. Off until turned on in Settings.</summary>
    public bool AppLock
    {
        get => P.Get("lock.enabled", false);
        set => P.Set("lock.enabled", value);
    }

    /// <summary>Lock again after the app has been in the background this long.</summary>
    public TimeSpan LockAfter
    {
        get => TimeSpan.FromSeconds(P.Get("lock.afterSeconds", 60));
        set => P.Set("lock.afterSeconds", (int)value.TotalSeconds);
    }

    /// <summary>Travel reminders for the whole group's travel (true) or only my own (false). Travel Vault's default: everyone.</summary>
    public bool AllTravelReminders
    {
        get => P.Get("travel.allReminders", true);
        set => P.Set("travel.allReminders", value);
    }

    public DateTimeOffset? LastUpdateCheck
    {
        get => P.Get("update.lastCheck", 0L) is var ms and > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;
        set => P.Set("update.lastCheck", value?.ToUnixTimeMilliseconds() ?? 0L);
    }

    public void Clear() => P.Clear();
}
