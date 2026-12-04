using Android.App;
using Android.Content;
using Android.Util;
using AndroidApp = Android.App.Application;

namespace HomeTracker.Platform.Device.Reminders;

/// <summary>A reminder at a known moment ("Check-in opens", "Passport expires in 6 months").</summary>
/// <param name="Key">Stable per reminder: scheduling the same key again replaces it.</param>
/// <param name="OpenId">What the app opens when the notification is tapped (a document, a trip), or null for the app.</param>
public sealed record ScheduledReminder(string Key, DateTimeOffset FireAtUtc, string Title, string Body, string? OpenId = null);

/// <summary>
/// A whole plan of reminders as Android alarms (from Travel Vault's travel reminders; usable by any section). Each
/// reminder's key maps to its own alarm, so scheduling the plan again replaces changed ones and cancels ones no
/// longer planned. The text travels only inside the alarm's intent (held by the system), never in a file; only the
/// keys are remembered, to cancel them later. On the lock screen only a neutral line shows; details after unlocking.
/// </summary>
/// <remarks>
/// Use It Before's daily reminder (<see cref="DailyReminders"/>) and dose alarms (<see cref="TimedReminders"/>) sit
/// beside this; one <see cref="RescheduleReceiver"/> restores all three after a restart, update or clock change.
/// </remarks>
public static class PlannedReminders
{
    public const string ExtraOpenId = "hometracker.reminders.openId";
    internal const string ChannelId = "planned-reminders";
    internal const string ExtraKey = "key";
    internal const string ExtraTitle = "title";
    internal const string ExtraBody = "body";
    private const string Preferences = "hometracker.planned-reminders";
    private const string KeysPreference = "keys";

    private static Func<Task>? _replan;
    private static int _smallIcon;
    private static string _lockScreenText = "Reminder";

    private static Context AppContext => AndroidApp.Context;

    /// <summary>
    /// Call at app start-up. <paramref name="replan"/> recomputes the plan and calls <see cref="ScheduleAll"/>; it runs
    /// again after a restart, an app update and a clock or time-zone change (Android clears alarms then).
    /// </summary>
    public static void Initialize(string channelName, string channelDescription, int smallIcon, string lockScreenText, Func<Task> replan)
    {
        _replan = replan;
        _smallIcon = smallIcon;
        _lockScreenText = lockScreenText;
        var channel = new NotificationChannel(ChannelId, channelName, NotificationImportance.High)
        {
            Description = channelDescription,
            LockscreenVisibility = NotificationVisibility.Private,
        };
        Manager.CreateNotificationChannel(channel);
    }

    /// <summary>False when Android needs the user to allow "Alarms &amp; reminders" for on-the-minute reminders.</summary>
    public static bool CanRingOnTime =>
        !OperatingSystem.IsAndroidVersionAtLeast(31) || ((AlarmManager)AppContext.GetSystemService(Context.AlarmService)!).CanScheduleExactAlarms();

    /// <summary>Makes the scheduled alarms exactly match <paramref name="reminders"/>.</summary>
    public static void ScheduleAll(IReadOnlyList<ScheduledReminder> reminders)
    {
        var alarms = (AlarmManager)AppContext.GetSystemService(Context.AlarmService)!;
        var prefs = AppContext.GetSharedPreferences(Preferences, FileCreationMode.Private)!;
        var previous = prefs.GetStringSet(KeysPreference, null)?.ToHashSet() ?? [];
        var current = reminders.Select(r => r.Key).ToHashSet();

        foreach (var gone in previous.Except(current))
        {
            alarms.Cancel(Pending(gone, null));
        }

        foreach (var reminder in reminders)
        {
            var trigger = reminder.FireAtUtc.ToUnixTimeMilliseconds();
            var intent = Pending(reminder.Key, reminder);
            if (CanRingOnTime)
            {
                alarms.SetExactAndAllowWhileIdle(AlarmType.RtcWakeup, trigger, intent);
            }
            else
            {
                alarms.SetAndAllowWhileIdle(AlarmType.RtcWakeup, trigger, intent);
            }
        }

        prefs.Edit()!.PutStringSet(KeysPreference, current)!.Apply();
        Log.Info("HomeTracker", $"Planned reminders scheduled: {reminders.Count}{(CanRingOnTime ? "" : " (may be a few minutes late)")}");
    }

    internal static void Show(string key, string title, string body, string? openId)
    {
        var context = AppContext;
        var launch = context.PackageManager!.GetLaunchIntentForPackage(context.PackageName!)!;
        launch.SetFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop);
        if (openId is not null)
        {
            launch.PutExtra(ExtraOpenId, openId);
        }

        var id = IdFor(key);
        var open = PendingIntent.GetActivity(context, id, launch, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);

        // On the lock screen only the neutral line is shown; the details appear after unlocking.
        var publicVersion = new Notification.Builder(context, ChannelId)
            .SetSmallIcon(_smallIcon)
            .SetContentTitle(_lockScreenText)
            .Build();

        var notification = new Notification.Builder(context, ChannelId)
            .SetSmallIcon(_smallIcon)
            .SetContentTitle(title)
            .SetContentText(body)
            .SetStyle(new Notification.BigTextStyle().BigText(body))
            .SetContentIntent(open)
            .SetAutoCancel(true)
            .SetVisibility(NotificationVisibility.Private)
            .SetPublicVersion(publicVersion)
            .SetCategory(Notification.CategoryReminder)
            .Build();
        Manager.Notify(id, notification);
    }

    /// <summary>Recomputes and reschedules the plan (after a restart, update or clock change).</summary>
    internal static async Task ReplanAsync()
    {
        try
        {
            if (_replan is not null)
            {
                await _replan();
            }
        }
        catch (Exception ex)
        {
            Log.Error("HomeTracker", $"Re-planning reminders failed: {ex}");
        }
    }

    private static PendingIntent Pending(string key, ScheduledReminder? reminder)
    {
        var intent = new Intent(AppContext, typeof(PlannedAlarmReceiver)).SetAction("hometracker.planned." + key);
        if (reminder is not null)
        {
            intent.PutExtra(ExtraKey, reminder.Key).PutExtra(ExtraTitle, reminder.Title).PutExtra(ExtraBody, reminder.Body);
            if (reminder.OpenId is not null)
            {
                intent.PutExtra(ExtraOpenId, reminder.OpenId);
            }
        }

        return PendingIntent.GetBroadcast(AppContext, IdFor(key), intent, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable)!;
    }

    private static NotificationManager Manager => (NotificationManager)AppContext.GetSystemService(Context.NotificationService)!;

    /// <summary>Stable notification/alarm id from the key: 500000–599999, apart from the daily (1001), message (2000+) and dose (300000+) ids.</summary>
    internal static int IdFor(string key)
    {
        var hash = 17;
        foreach (var c in key)
        {
            hash = unchecked((hash * 31) + c);
        }

        return 500000 + (int)((uint)hash % 100000);
    }
}

[BroadcastReceiver(Name = "hometracker.reminders.PlannedAlarmReceiver", Exported = false)]
public sealed class PlannedAlarmReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        var key = intent?.GetStringExtra(PlannedReminders.ExtraKey);
        var title = intent?.GetStringExtra(PlannedReminders.ExtraTitle);
        if (key is null || title is null)
        {
            return;
        }

        PlannedReminders.Show(key, title, intent!.GetStringExtra(PlannedReminders.ExtraBody) ?? "", intent.GetStringExtra(PlannedReminders.ExtraOpenId));
    }
}
