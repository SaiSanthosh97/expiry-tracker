using HomeTracker.App.Services;
using HomeTracker.App.Views;

namespace HomeTracker.App;

/// <summary>
/// App lifecycle: the app lock when coming back (if turned on), live sync while the app is on screen, quiet when it
/// isn't (background sync takes over).
/// </summary>
public partial class App : Application
{
    private readonly VaultHost _host;
    private readonly SyncScheduler _scheduler;
    private readonly LockService _lock;
    private readonly Travel.TravelGate _travelGate;
    private bool _lockShown;

    public App(VaultHost host, SyncScheduler scheduler, LockService lockService, Travel.TravelGate travelGate)
    {
        _travelGate = travelGate;
        InitializeComponent();
        _host = host;
        _scheduler = scheduler;
        _lock = lockService;
        host.Notice += Dialogs.Toast;
    }

    protected override Window CreateWindow(IActivationState? activationState)
    {
        var window = new Window(new AppShell());
        window.Stopped += (_, _) =>
        {
            _lock.Left();
            _travelGate.Close();
            (Shell.Current?.CurrentPage as Travel.VaultPage)?.HideForLock();
            _scheduler.SetForeground(false);
        };
        window.Resumed += (_, _) => _ = ResumedAsync();
        return window;
    }

    private async Task ResumedAsync()
    {
        _lock.Returned();
        if (_host.IsOpen && _lock.NeedsUnlock)
        {
            await ShowLockAsync();
        }
        else
        {
            AfterOpen();
        }
    }

    /// <summary>Shows the lock screen over whatever is open, so the person returns to the same place after unlocking.</summary>
    public async Task ShowLockAsync()
    {
        if (_lockShown || Shell.Current is null)
        {
            return;
        }

        _lockShown = true;
        _scheduler.SetForeground(false);
        var page = new LockPage(_lock, async () =>
        {
            _lockShown = false;
            await Shell.Current.Navigation.PopModalAsync(animated: false);
            AfterOpen();
        });
        await Shell.Current.Navigation.PushModalAsync(page, animated: false);
    }

    /// <summary>Called once the data is open, unlocked, and the main screens are showing.</summary>
    public void AfterOpen()
    {
        if (_host.IsOpen && !_lock.NeedsUnlock && !_lockShown)
        {
            _scheduler.SetForeground(true);
            _ = ItemNavigation.GoAsync(); // a widget or reminder tap that arrived while the app was opening or locked
            _ = SharedFiles.HandleAsync(); // a bill or ticket shared while the app was opening or locked
            if (Shell.Current?.CurrentPage is Travel.VaultPage travelPage)
            {
                _ = travelPage.CheckGateAsync(); // back on a Travel screen: its own lock
            }
        }
    }
}
