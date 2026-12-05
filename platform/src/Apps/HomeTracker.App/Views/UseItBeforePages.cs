using HomeTracker.App.Services;
using HomeTracker.App.ViewModels;

namespace HomeTracker.App.Views;

/// <summary>The Use It Before tab (option B): the open group's food and medicine packs by expiry.</summary>
public partial class UseItBeforePage : VaultPage
{
    public UseItBeforePage(UseItBeforeViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = viewModel;
    }
}

public partial class TrackedItemPage : VaultPage
{
    public TrackedItemPage(TrackedItemViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = viewModel;
    }
}

public partial class AddTrackedPage : ContentPage
{
    public AddTrackedPage(AddTrackedViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = viewModel;
    }
}

/// <summary>"Needs your attention", opened from the daily reminder (possibly over the lock screen).</summary>
public partial class AttentionPage : VaultPage
{
    public AttentionPage(AttentionViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = viewModel;
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        // Shown over the lock screen only while this screen is open.
        ItemNavigation.ReleaseLockScreen?.Invoke();
    }
}

public partial class ReminderSettingsPage : VaultPage
{
    public ReminderSettingsPage(ReminderSettingsViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = viewModel;
    }
}
