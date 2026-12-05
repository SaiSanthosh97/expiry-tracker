using System.Globalization;
using HomeTracker.App.Resources.Strings;
using HomeTracker.Platform.Core.DateExtraction;
using HomeTracker.Platform.Core.ExpiryEngine;
using HomeTracker.Platform.Core.Families;
using HomeTracker.Platform.Core.Items;
using HomeTracker.Platform.Core.LabelCapture;
using HomeTracker.Platform.Core.ProductCatalog;
using HomeTracker.Platform.Core.ShelfLife;
using HomeTracker.Platform.Device.HomeWidget;
using HomeTracker.Platform.Device.Reminders;
using HomeTracker.Platform.Device.Vision;

namespace HomeTracker.App.Services;

// The Use It Before section's app services, ported from Use It Before's app. They keep its preference keys
// (reminder time, full screen, read aloud, undo), so its users keep their settings when the app becomes this one.

/// <summary>Turns item data into the short, plain sentences shown on screen and in notifications.</summary>
public static class ItemText
{
    private const int ShowDateAfterDays = 60;

    public static string Get(string key) => AppResources.ResourceManager.GetString(key, AppResources.Culture) ?? key;

    public static string Category(string categoryId) => Get("Category_" + categoryId.Replace('-', '_'));

    public static string Date(DateOnly date) => date.ToString("d MMM yyyy", CultureInfo.CurrentCulture);

    public static string Status(ItemEvaluation evaluation)
    {
        var days = evaluation.Status.DaysLeft;
        return evaluation.Status.State switch
        {
            ExpiryState.Expired when days == -1 => AppResources.Status_ExpiredYesterday,
            ExpiryState.Expired => string.Format(AppResources.Status_ExpiredDaysAgo, -days),
            ExpiryState.UseSoon when days == 0 => AppResources.Status_LastDayToday,
            ExpiryState.UseSoon when days == 1 => AppResources.Status_UseByTomorrow,
            ExpiryState.UseSoon => string.Format(AppResources.Status_UseWithinDays, days + 1),
            ExpiryState.Fresh when days > ShowDateAfterDays && evaluation.Expiry.LastUsableDay is { } last =>
                string.Format(AppResources.Status_GoodTill, Date(last)),
            ExpiryState.Fresh => string.Format(AppResources.Status_DaysLeft, days + 1),
            _ => AppResources.Status_NoDate,
        };
    }

    public static Color StatusColor(ExpiryState state) => state switch
    {
        ExpiryState.Expired => Palette.Expired,
        ExpiryState.UseSoon => Palette.UseSoon,
        ExpiryState.Fresh => Palette.Fresh,
        _ => Palette.NoDate,
    };

    public static string Duration(ShelfLifeDuration duration) => (duration.Unit, duration.Amount) switch
    {
        (ShelfLifeUnit.Days, 1) => AppResources.Duration_OneDay,
        (ShelfLifeUnit.Days, var n) => string.Format(AppResources.Duration_Days, n),
        (ShelfLifeUnit.Weeks, 1) => AppResources.Duration_OneWeek,
        (ShelfLifeUnit.Weeks, var n) => string.Format(AppResources.Duration_Weeks, n),
        (ShelfLifeUnit.Months, 1) => AppResources.Duration_OneMonth,
        (_, var n) => string.Format(AppResources.Duration_Months, n),
    };

    /// <summary>A photo from its bytes (photos are kept encrypted, so screens get them as bytes).</summary>
    public static ImageSource? Image(byte[]? jpeg) => jpeg is { Length: > 0 } ? ImageSource.FromStream(() => new MemoryStream(jpeg)) : null;
}

/// <summary>Use It Before's settings on this phone (same keys as Use It Before).</summary>
public sealed class ItemSettings
{
    private static IPreferences P => Preferences.Default;

    public TimeOnly ReminderTime
    {
        get => TimeOnly.FromTimeSpan(TimeSpan.FromMinutes(P.Get("reminderMinutes", 9 * 60)));
        set => P.Set("reminderMinutes", (int)value.ToTimeSpan().TotalMinutes);
    }

    /// <summary>Day the daily reminder check last ran, so a missed alarm can be caught up when the app opens.</summary>
    public DateOnly? LastReminderRun
    {
        get => P.Get("lastReminderRun", -1) is var n and >= 0 ? DateOnly.FromDayNumber(n) : null;
        set => P.Set("lastReminderRun", value?.DayNumber ?? -1);
    }

    /// <summary>Show the daily reminder full screen (over the lock screen), like an alarm clock. On by default.</summary>
    public bool FullScreenReminders
    {
        get => P.Get("reminder.fullScreen", true);
        set => P.Set("reminder.fullScreen", value);
    }

    /// <summary>Read the reminder aloud with the phone's own voice. Off by default.</summary>
    public bool ReadAloud
    {
        get => P.Get("reminder.readAloud", false);
        set => P.Set("reminder.readAloud", value);
    }

    /// <summary>Notifications were asked for once (the first time the Use It Before tab opened).</summary>
    public bool NotificationsAsked
    {
        get => P.Get("welcomeShown", false);
        set => P.Set("welcomeShown", value);
    }
}

/// <summary>
/// Remembers the last "Used up / Thrown away" so the Use It Before tab can offer Undo. Kept in preferences, so an
/// action from the widget can still be undone when the app is opened a little later.
/// </summary>
public sealed class UndoService
{
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(10);

    public static readonly TimeSpan WidgetWindow = TimeSpan.FromMinutes(5);

    public void Offer(string itemId, string message) => Offer(itemId, message, Window);

    public void Offer(string itemId, string message, TimeSpan window)
    {
        Preferences.Default.Set("undo.itemId", itemId);
        Preferences.Default.Set("undo.message", message);
        Preferences.Default.Set("undo.untilUtcTicks", (DateTime.UtcNow + window).Ticks);
    }

    public (string ItemId, string Message)? Take()
    {
        var id = Preferences.Default.Get<string?>("undo.itemId", null);
        var message = Preferences.Default.Get<string?>("undo.message", null);
        if (id is not null && message is not null && DateTime.UtcNow.Ticks < Preferences.Default.Get("undo.untilUtcTicks", 0L))
        {
            return (id, message);
        }

        Clear();
        return null;
    }

    public void Clear()
    {
        Preferences.Default.Remove("undo.itemId");
        Preferences.Default.Remove("undo.message");
        Preferences.Default.Remove("undo.untilUtcTicks");
    }
}

/// <summary>Gets a photo from the person and reads it: barcode → product name, the name on the pack, printed dates.</summary>
public sealed class ScanService(VaultHost host, HttpClient http, Dialogs dialogs)
{
    private readonly LabelDateExtractor _dates = new();
    private OpenFoodFactsProvider? _openFoodFacts;

    private LabelReader Reader => new(host.Services.BarcodeScanner, host.Services.TextRecognizer, _dates);

    /// <summary>Asks "Take a photo / Choose a photo" and returns a private copy of it, or null if cancelled.</summary>
    public async Task<string?> GetPhotoAsync(string title)
    {
        var choice = await dialogs.ChooseAsync(title, AppResources.Scan_TakePhoto, AppResources.Scan_ChoosePhoto);
        if (choice is null)
        {
            return null;
        }

        FileResult? photo;
        try
        {
            if (choice == AppResources.Scan_TakePhoto)
            {
                if (!MediaPicker.Default.IsCaptureSupported)
                {
                    await dialogs.AlertAsync(title, AppResources.Scan_CameraUnavailable);
                    return null;
                }

                photo = await MediaPicker.Default.CapturePhotoAsync();
            }
            else
            {
                photo = (await MediaPicker.Default.PickPhotosAsync(new MediaPickerOptions { SelectionLimit = 1 })).FirstOrDefault();
            }
        }
        catch (PermissionException)
        {
            await dialogs.AlertAsync(title, "The app needs the camera for this. You can allow it in Android settings.");
            return null;
        }

        if (photo is null)
        {
            return null;
        }

        // Our own cache copy: the picker's file may be temporary or behind a content URI.
        var path = Path.Combine(FileSystem.CacheDirectory, $"scan-{Guid.NewGuid():N}{Path.GetExtension(photo.FileName)}");
        await using (var source = await photo.OpenReadAsync())
        await using (var target = File.Create(path))
        {
            await source.CopyToAsync(target);
        }

        ClearPickerCopies(except: path);
        return path;
    }

    /// <summary>A small upright copy (about 100 KB) to keep with the item, or null if the photo can't be read.</summary>
    public static Task<byte[]?> ShrinkAsync(string photoPath) => Task.Run(() =>
    {
        var target = Path.Combine(FileSystem.CacheDirectory, $"small-{Guid.NewGuid():N}.jpg");
        try
        {
            return PhotoShrinker.SaveAsJpeg(photoPath, target, maxSide: 1024, quality: 75) ? File.ReadAllBytes(target) : null;
        }
        finally
        {
            Discard(target);
        }
    });

    public async Task<LabelReading> ReadDatesAsync(string photoPath) => await Reader.ReadDatesAsync(await File.ReadAllBytesAsync(photoPath));

    public async Task<PackReading> ReadPackAsync(string photoPath) => await Reader.ReadPackAsync(await File.ReadAllBytesAsync(photoPath));

    /// <summary>The group's own name for the product first (instant, offline), then Open Food Facts.</summary>
    public Task<ProductLookupResult> LookupAsync(string groupId, string barcode)
    {
        _openFoodFacts ??= new OpenFoodFactsProvider(http, "HomeTracker", AppInfo.Current.VersionString, UpdateService.RepositoryUrl.ToString());
        return new ProductLookup([new GroupProducts(host, groupId), _openFoodFacts]).FindAsync(barcode);
    }

    private static readonly string[] ImageExtensions = [".jpg", ".jpeg", ".png", ".heic", ".heif", ".webp"];

    /// <summary>Deletes full-size photos the camera or photo picker left in the app's cache.</summary>
    public static void ClearPickerCopies(string? except = null)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(FileSystem.CacheDirectory, "*", SearchOption.AllDirectories))
            {
                if (file != except && !file.Contains("image_manager_disk_cache", StringComparison.Ordinal)
                    && ImageExtensions.Contains(Path.GetExtension(file).ToLowerInvariant()))
                {
                    Discard(file);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Tried again next time.
        }
    }

    public static void Discard(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>Products this group has added before.</summary>
    private sealed class GroupProducts(VaultHost host, string groupId) : IProductInfoProvider
    {
        public async Task<ProductInfo?> FindAsync(string barcode, CancellationToken cancellationToken = default) =>
            await host.Services.Items.LastWithBarcodeAsync(groupId, barcode, cancellationToken) is { } item
                ? new ProductInfo(barcode, item.Name, null, item.CategoryId, ProductSource.Household)
                : null;
    }
}

/// <summary>
/// The daily expiry reminder (from Use It Before): what's due in every group that uses the section, kept until it's
/// handled, repeated in the evening if not, and its buttons. Runs in the background too, so it opens the data itself.
/// </summary>
public sealed class ReminderSource(VaultHost host, ItemSettings settings) : IDailyReminderSource
{
    private const string HandledKey = "reminder.handled-day";
    private static readonly TimeOnly EveningAt = new(19, 0);

    private static DateOnly Today => DateOnly.FromDateTime(DateTime.Now);

    public bool HandledToday => Preferences.Default.Get(HandledKey, -1) == Today.DayNumber;

    public bool EveningAhead => TimeOnly.FromDateTime(DateTime.Now) < EveningAt.AddMinutes(-30);

    /// <summary>Items due for a reminder today, with their group's name when the phone is in more than one group.</summary>
    public async Task<IReadOnlyList<(ItemEvaluation Item, string? Group)>> GetDueAsync()
    {
        if (!await host.EnsureOpenAsync())
        {
            return [];
        }

        var open = await UsedItemsAsync(host);
        return ItemLists.DueForReminder(open.Select(o => o.Item), Today)
            .Select(e => open.First(o => o.Item.Item.Id == e.Item.Id))
            .ToList();
    }

    /// <summary>Open items of every group, leaving out groups that turned off the item's section (Food or Medicines).</summary>
    public static async Task<IReadOnlyList<(ItemEvaluation Item, string? Group)>> UsedItemsAsync(VaultHost host)
    {
        var s = host.Services;
        var groups = (await s.Families.ListAsync()).ToDictionary(g => g.Id);
        var several = groups.Count > 1;
        return (await s.Items.AllOpenAsync())
            .Where(e => groups.TryGetValue(e.Item.FamilyId, out var g) && g.Uses(ItemSections.Of(e.Category)))
            .Select(e => (e, several ? groups[e.Item.FamilyId].Name : null))
            .ToList();
    }

    public static string NameOf((ItemEvaluation Item, string? Group) due) =>
        due.Group is { } g ? $"{g}: {due.Item.Item.Name}" : due.Item.Item.Name;

    public async Task<ReminderContent?> BuildAsync(DateOnly today, bool again)
    {
        if (!again)
        {
            settings.LastReminderRun = today;
            Preferences.Default.Remove(HandledKey);
            HomeWidget.Refresh();
        }
        else if (HandledToday)
        {
            return null;
        }

        var due = await GetDueAsync();
        if (due.Count == 0)
        {
            return null;
        }

        if (EveningAhead)
        {
            DailyReminders.RemindAgainAt(today.ToDateTime(EveningAt));
        }

        var lines = due.Select(d => string.Format(AppResources.Reminder_SingleTitle, NameOf(d), ItemText.Status(d.Item))).ToList();
        var title = due.Count == 1 ? lines[0] : string.Format(AppResources.Reminder_ManyTitle, due.Count);
        if (again)
        {
            title = string.Format(AppResources.Reminder_Again, title);
        }

        if (settings.ReadAloud)
        {
            _ = SpeakAsync(due.Select(d => $"{d.Item.Item.Name}: {ItemText.Status(d.Item)}."));
        }

        return due.Count == 1
            ? new ReminderContent(title, AppResources.Reminder_TapToOpen, [], due[0].Item.Item.Id, settings.FullScreenReminders)
            : new ReminderContent(title, string.Join(", ", due.Select(NameOf)), lines, null, settings.FullScreenReminders);
    }

    public async Task HandleActionAsync(string? itemId, ReminderAction action)
    {
        if (!await host.EnsureOpenAsync())
        {
            return;
        }

        switch (action)
        {
            case ReminderAction.UsedUp when itemId is not null:
                await host.Services.Items.CloseAsync(itemId, ClosedReason.UsedUp);
                MarkHandled();
                break;
            case ReminderAction.ThrownAway when itemId is not null:
                await host.Services.Items.CloseAsync(itemId, ClosedReason.ThrownAway);
                MarkHandled();
                break;
            case ReminderAction.RemindTomorrow:
                await RemindTomorrowAsync(itemId);
                break;
            case ReminderAction.SnoozeHour:
                Snooze(DateTime.Now.AddHours(1));
                break;
        }
    }

    public static void Snooze(DateTime localTime)
    {
        DailyReminders.ClearReminder();
        DailyReminders.RemindAgainAt(localTime);
    }

    public void SnoozeUntilEvening() => Snooze(Today.ToDateTime(EveningAt));

    public async Task RemindTomorrowAsync(string? itemId = null)
    {
        var ids = itemId is not null ? [itemId] : (await GetDueAsync()).Select(d => d.Item.Item.Id).ToList();
        foreach (var id in ids)
        {
            await host.Services.Items.SnoozeAsync(id);
        }

        MarkHandled();
    }

    public void MarkHandled()
    {
        Preferences.Default.Set(HandledKey, Today.DayNumber);
        DailyReminders.ClearReminder();
    }

    private static async Task SpeakAsync(IEnumerable<string> sentences)
    {
        try
        {
            await TextToSpeech.Default.SpeakAsync(string.Join(" ", sentences));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Android.Util.Log.Warn("HomeTracker", $"Reading the reminder aloud failed: {ex.Message}");
        }
    }
}

/// <summary>Everything "Keep reminders working" in Settings needs: checks, fixes, a test, scheduling.</summary>
public sealed class ReminderHealth(ItemSettings settings)
{
    public bool NotificationsEnabled => DailyReminders.AreNotificationsEnabled;

    public bool BatteryUnrestricted => DailyReminders.IsBatteryUnrestricted;

    public async Task<bool> RequestNotificationsAsync()
    {
        var status = await Permissions.RequestAsync<Permissions.PostNotifications>();
        return status == PermissionStatus.Granted && NotificationsEnabled;
    }

    public void RequestBatteryUnrestricted() => WithActivity(DailyReminders.RequestBatteryUnrestricted);

    public void OpenAppSettings() => WithActivity(DailyReminders.OpenAppSettings);

    public void SendTestReminder() =>
        DailyReminders.Show(new ReminderContent(AppResources.Test_Title, AppResources.Test_Text, [AppResources.Test_Text], null));

    /// <summary>Schedules the next daily check, and runs today's now if the phone missed it (it was switched off).</summary>
    public async Task ScheduleAndCatchUpAsync()
    {
        DailyReminders.Schedule();
        var today = DateOnly.FromDateTime(DateTime.Now);
        if (settings.LastReminderRun != today && TimeOnly.FromDateTime(DateTime.Now) >= settings.ReminderTime)
        {
            await DailyReminders.RunCheckNowAsync();
        }
    }

    private static void WithActivity(Action<Android.App.Activity> action)
    {
        if (Microsoft.Maui.ApplicationModel.Platform.CurrentActivity is { } activity)
        {
            action(activity);
        }
    }
}

/// <summary>Fills the home-screen widget: the items closest to their last day, every group, each with a "Used" button.</summary>
public sealed class WidgetSource(VaultHost host, UndoService undo) : IHomeWidgetSource
{
    public async Task<HomeWidgetContent> BuildAsync(DateOnly today)
    {
        if (!await host.EnsureOpenAsync())
        {
            return new HomeWidgetContent(AppResources.AppName, [], AppResources.Widget_Empty);
        }

        var open = await ReminderSource.UsedItemsAsync(host);
        var sections = ItemLists.ForHome(open.Select(o => o.Item));
        var attention = sections.Expired.Count + sections.UseSoon.Count;
        var rows = sections.Expired.Concat(sections.UseSoon).Concat(sections.Fresh)
            .Take(HomeWidget.MaxRows)
            .Select(e => new HomeWidgetRow(e.Item.Id, e.Item.Name, ItemText.Status(e), ItemText.StatusColor(e.Status.State).ToInt()))
            .ToList();

        var title = attention switch
        {
            0 when rows.Count == 0 => AppResources.AppName,
            0 => AppResources.Widget_AllGood,
            1 => AppResources.Widget_OneNeedsAttention,
            _ => string.Format(AppResources.Widget_ManyNeedAttention, attention),
        };
        return new HomeWidgetContent(title, rows, AppResources.Widget_Empty);
    }

    public async Task<string?> HandleActionAsync(string rowId)
    {
        if (!await host.EnsureOpenAsync() || await host.Services.Items.CloseAsync(rowId, ClosedReason.UsedUp) is not { } item)
        {
            return null;
        }

        undo.Offer(item.Id, string.Format(AppResources.Undo_UsedUp, item.Name), UndoService.WidgetWindow);
        return string.Format(AppResources.Widget_UsedToast, item.Name);
    }
}

/// <summary>Opens the screen tapped on the widget or the reminder, once the app is open and unlocked.</summary>
public static class ItemNavigation
{
    private static string? _pending;

    /// <summary>Set by the activity while it is shown over the lock screen; called when the reminder screen closes.</summary>
    public static Action? ReleaseLockScreen { get; set; }

    public static void RequestAdd() => Request("uib-add");

    public static void RequestItem(string itemId) => Request($"uib-item?id={Uri.EscapeDataString(itemId)}");

    public static void RequestAttention() => Request("uib-attention");

    private static void Request(string route)
    {
        _pending = route;
        MainThread.BeginInvokeOnMainThread(() => _ = GoAsync());
    }

    /// <summary>Called again by the Use It Before tab when it appears, for requests that arrived before the app was ready.</summary>
    public static async Task GoAsync()
    {
        var host = IPlatformApplication.Current?.Services.GetService<VaultHost>();
        if (_pending is not { } route || Shell.Current is null || host?.IsOpen != true
            || IPlatformApplication.Current!.Services.GetRequiredService<LockService>().NeedsUnlock
            || !Shell.Current.CurrentState.Location.OriginalString.Contains("main", StringComparison.Ordinal))
        {
            return;
        }

        _pending = null;
        await Shell.Current.GoToAsync("//main/useitbefore");
        await Shell.Current.GoToAsync(route);
    }
}
