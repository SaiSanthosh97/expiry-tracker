using HomeTracker.App.Services;
using HomeTracker.App.ViewModels;
using HomeTracker.App.Views;
using HomeTracker.App.Resources.Strings;
using HomeTracker.Platform.Core.Vault;
using HomeTracker.Platform.Device.BackgroundWork;
using HomeTracker.Platform.Device.HomeWidget;
using HomeTracker.Platform.Device.Reminders;
using Microsoft.Extensions.Logging;

namespace HomeTracker.App;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder
            .UseMauiApp<App>()
            .ConfigureFonts(fonts =>
            {
                fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
                fonts.AddFont("OpenSans-Semibold.ttf", "OpenSansSemibold");
            });

#if DEBUG
        builder.Logging.AddDebug();
#endif

        var services = builder.Services;
        services.AddSingleton(_ => new HttpClient { Timeout = TimeSpan.FromSeconds(30) });
        services.AddSingleton<AppSettings>();
        services.AddSingleton<VaultHost>();
        services.AddSingleton<SyncScheduler>();
        services.AddSingleton<UpdateService>();
        services.AddSingleton<BillReading>();
        services.AddSingleton<Dialogs>();
        services.AddSingleton<LockService>();

        // Use It Before section.
        services.AddSingleton<ItemSettings>();
        services.AddSingleton<UndoService>();
        services.AddSingleton<ScanService>();
        services.AddSingleton<ReminderSource>();
        services.AddSingleton<ReminderHealth>();
        services.AddSingleton<WidgetSource>();

        // Screens (view models are transient: each visit starts fresh; the tabs are singletons).
        services.AddTransient<StartViewModel>();
        services.AddTransient<StartPage>();
        services.AddTransient<WelcomeViewModel>();
        services.AddTransient<WelcomePage>();
        services.AddSingleton<ListsViewModel>();
        services.AddSingleton<ListsPage>();
        services.AddSingleton<ExpenseListsViewModel>();
        services.AddSingleton<ExpenseListsPage>();
        services.AddSingleton<UseItBeforeViewModel>();
        services.AddSingleton<UseItBeforePage>();
        services.AddTransient<TrackedItemViewModel>();
        services.AddTransient<TrackedItemPage>();
        services.AddTransient<AddTrackedViewModel>();
        services.AddTransient<AddTrackedPage>();
        services.AddTransient<AttentionViewModel>();
        services.AddTransient<AttentionPage>();
        services.AddTransient<ReminderSettingsViewModel>();
        services.AddTransient<ReminderSettingsPage>();
        services.AddSingleton<TravelTabPage>();
        services.AddSingleton<MorePage>();
        services.AddSingleton<GroupViewModel>();
        services.AddTransient<GroupPage>();
        services.AddSingleton<SettingsViewModel>();
        services.AddTransient<SettingsPage>();
        services.AddTransient<MonthViewModel>();
        services.AddTransient<MonthPage>();
        services.AddTransient<ExpensesViewModel>();
        services.AddTransient<ExpensesPage>();
        services.AddTransient<TodoViewModel>();
        services.AddTransient<TodoPage>();
        services.AddTransient<ItemViewModel>();
        services.AddTransient<ItemPage>();
        services.AddTransient<BillViewModel>();
        services.AddTransient<BillPage>();
        services.AddTransient<SpendingViewModel>();
        services.AddTransient<SpendingPage>();
        services.AddTransient<JoinViewModel>();
        services.AddTransient<JoinPage>();
        services.AddTransient<ImportViewModel>();
        services.AddTransient<ImportPage>();

        var app = builder.Build();
        BillReading.CleanUp();

        // Runs also when Android starts the app without a screen (the background job, after a restart).
        var scheduler = app.Services.GetRequiredService<SyncScheduler>();
        scheduler.Start();
        BackgroundWork.Initialize(scheduler.BackgroundAsync);

        // Use It Before's daily expiry reminder and home-screen widget. Android may start the app just for these
        // (an alarm, a widget tap, a restart), so they're set up here and open the data themselves when needed.
        var itemSettings = app.Services.GetRequiredService<ItemSettings>();
        DailyReminders.Initialize(
            () => app.Services.GetRequiredService<ReminderSource>(),
            () => itemSettings.ReminderTime,
            new ReminderOptions(
                AppResources.Reminder_Channel,
                AppResources.Reminder_ChannelDescription,
                Resource.Drawable.notification_icon,
                AppResources.Reminder_UsedUp,
                AppResources.Reminder_Thrown,
                AppResources.Reminder_Tomorrow,
                AppResources.Reminder_SnoozeHour));
        HomeWidget.Initialize(
            () => app.Services.GetRequiredService<WidgetSource>(),
            new HomeWidgetOptions(AppResources.Widget_Used, AppResources.Widget_Add));

        // Any item change, here or from another phone, redraws the widget.
        app.Services.GetRequiredService<VaultHost>().Changed += change =>
        {
            if (change.Type == RecordTypes.TrackedItem)
            {
                HomeWidget.Refresh();
            }
        };
        return app;
    }
}
