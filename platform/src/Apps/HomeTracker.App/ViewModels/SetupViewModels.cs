using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HomeTracker.App.Services;

namespace HomeTracker.App.ViewModels;

/// <summary>Decides where the app starts: first-launch setup, or the lists.</summary>
public sealed class StartViewModel(VaultHost host, UpdateService updates, LockService lockService, AppSettings settings)
{
    public async Task RouteAsync()
    {
        // Arrived as Use It Before's update: set up with the name it had there, and bring its data over (no questions).
        if (!host.IsSetUp && UseItBeforeMove.Pending)
        {
            await host.CreateAsync(UseItBeforeMove.OldName);
        }

        if (!host.IsSetUp)
        {
            await Nav.GoAsync("//welcome");
            return;
        }

        if (!await host.EnsureOpenAsync())
        {
            // The Keystore key is gone (factory reset, app data copied): start over and rejoin the group.
            await Nav.GoAsync("//welcome?lost=1");
            return;
        }

        if (UseItBeforeMove.Pending)
        {
            Dialogs.Toast("Bringing over your items from Use It Before…");
            if (await UseItBeforeMove.RunAsync(host, settings))
            {
                Dialogs.Toast("Your Use It Before items are here, on the Use It Before tab.");
                await Nav.GoAsync("//main/useitbefore");
            }
            else
            {
                Dialogs.Toast("Couldn't bring over everything from Use It Before yet. It tries again next time the app opens.");
                await Nav.HomeAsync();
            }
        }
        else
        {
            await Nav.HomeAsync();
        }

        var app = (App)Application.Current!;
        if (lockService.IsEnabled && !await lockService.UnlockAsync())
        {
            await app.ShowLockAsync(); // cancelled or failed: stay locked until they try again
            return;
        }

        app.AfterOpen();
        await IPlatformApplication.Current!.Services.GetRequiredService<Handover>().OfferAsync(); // Travel Vault / Family Lists on this phone
        _ = updates.OfferIfDueAsync();
    }
}

/// <summary>
/// First launch: "your name", and either a first group for the household or "I was invited". There are no accounts:
/// this phone gets its own keys, and a new phone gets its lists back by joining the group again.
/// </summary>
public sealed partial class WelcomeViewModel(VaultHost host, AppSettings settings, Dialogs dialogs) : ObservableObject, IQueryAttributable
{
    [ObservableProperty]
    public partial string Name { get; set; } = "";

    [ObservableProperty]
    public partial string GroupName { get; set; } = "Home";

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool KeyLost { get; set; }

    public void ApplyQueryAttributes(IDictionary<string, object> query) => KeyLost = query.ContainsKey("lost");

    [RelayCommand]
    private Task StartAsync() => SetUpAsync(createGroup: true);

    [RelayCommand]
    private Task InvitedAsync() => SetUpAsync(createGroup: false);

    private async Task SetUpAsync(bool createGroup)
    {
        if (string.IsNullOrWhiteSpace(Name))
        {
            await dialogs.AlertAsync("Welcome", "Please type your name first. The people in your group see it.");
            return;
        }

        if (createGroup && string.IsNullOrWhiteSpace(GroupName))
        {
            await dialogs.AlertAsync("Welcome", "Please give your group a name, for example \"Home\".");
            return;
        }

        if (KeyLost && !await dialogs.ConfirmAsync("Start over?", "This phone's lists can't be opened any more. Start again and join your group again to get them back.", "Start over"))
        {
            return;
        }

        IsBusy = true;
        try
        {
            if (KeyLost)
            {
                host.EraseEverything();
            }

            await host.CreateAsync(Name.Trim());
            if (createGroup)
            {
                var group = await host.Services.Sync.CreateFamilyAsync(GroupName.Trim());
                settings.CurrentGroupId = group.Id;
            }

            await Nav.HomeAsync();
            ((App)Application.Current!).AfterOpen();
            if (!createGroup)
            {
                await Nav.GoAsync("join");
            }
            else
            {
                await IPlatformApplication.Current!.Services.GetRequiredService<Handover>().OfferAsync(); // Travel Vault / Family Lists on this phone
            }
        }
        catch (Exception ex) when (ex is HomeTracker.Platform.Core.Families.FamilyRuleException or ArgumentException)
        {
            await dialogs.AlertAsync("Welcome", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }
}
