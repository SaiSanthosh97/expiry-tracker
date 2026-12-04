using HomeTracker.App.ViewModels;
using HomeTracker.App.Services;
using HomeTracker.Platform.Core.Sync;

namespace HomeTracker.App.Views;

public partial class StartPage : ContentPage
{
    private readonly StartViewModel _viewModel;
    private bool _routed;

    public StartPage(StartViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        if (!_routed)
        {
            _routed = true;
            await _viewModel.RouteAsync();
        }
    }
}

public partial class WelcomePage : ContentPage
{
    public WelcomePage(WelcomeViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = viewModel;
    }
}

public partial class ListsPage : VaultPage
{
    public ListsPage(ListsViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = viewModel;
    }
}

/// <summary>The Expenses tab (option B): the Lists page showing only the group's expense lists.</summary>
public sealed class ExpenseListsPage(ExpenseListsViewModel viewModel) : ListsPage(viewModel);

/// <summary>A tab whose section arrives in a later phase (Use It Before in phase 3, Travel in phase 4).</summary>
public class ComingSoonPage : ContentPage
{
    public ComingSoonPage(string title, string text)
    {
        Title = title;
        Content = new VerticalStackLayout
        {
            Padding = new Thickness(24, 48),
            Spacing = 12,
            Children =
            {
                new Label { Text = title, FontSize = 24, FontFamily = "OpenSansSemibold" },
                new Label { Text = text, FontSize = 16 },
            },
        };
    }
}

public sealed class UseItBeforeTabPage() : ComingSoonPage(
    "Use It Before",
    "Food, sweets and medicines with their dates, and dose reminders, come here in the next stage of the preview. Until then, keep using the Use It Before app.");

public sealed class TravelTabPage() : ComingSoonPage(
    "Travel",
    "Tickets, trips, passports and visas come here, behind the fingerprint lock, in a later stage of the preview. Until then, keep using the Travel Vault app.");

public partial class GroupPage : VaultPage
{
    public GroupPage(GroupViewModel viewModel, SyncScheduler scheduler)
    {
        InitializeComponent();
        BindingContext = viewModel;
        // "Synced … ago" and members' last-seen times change with every sync, even one that brings nothing new.
        Appearing += (_, _) => scheduler.Synced += OnSynced;
        Disappearing += (_, _) => scheduler.Synced -= OnSynced;
    }

    private async void OnSynced(SyncReport report)
    {
        try
        {
            await ((GroupViewModel)BindingContext).LoadAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Android.Util.Log.Warn("HomeTracker", $"Group page refresh failed: {ex.Message}");
        }
    }
}

public partial class SettingsPage : VaultPage
{
    public SettingsPage(SettingsViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = viewModel;
    }
}

public partial class MonthPage : VaultPage
{
    public MonthPage(MonthViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = viewModel;
    }
}

public partial class ExpensesPage : VaultPage
{
    public ExpensesPage(ExpensesViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = viewModel;
    }
}

public partial class TodoPage : VaultPage
{
    public TodoPage(TodoViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = viewModel;
    }
}

public partial class ItemPage : VaultPage
{
    public ItemPage(ItemViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = viewModel;
    }
}

public partial class BillPage : VaultPage
{
    public BillPage(BillViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = viewModel;
    }
}

public partial class SpendingPage : VaultPage
{
    public SpendingPage(SpendingViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = viewModel;
    }
}

public partial class JoinPage : ContentPage
{
    public JoinPage(JoinViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = viewModel;
    }
}

public partial class ImportPage : VaultPage
{
    public ImportPage(ImportViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = viewModel;
    }
}

/// <summary>The More tab (option B): groups (members, invites, sections, the AI setting) and settings.</summary>
public sealed class MorePage : ContentPage
{
    public MorePage()
    {
        Title = "More";
        Content = new VerticalStackLayout
        {
            Padding = new Thickness(16, 24),
            Spacing = 12,
            Children =
            {
                Link("Groups", "People, invites, and what each group uses", "group"),
                Link("Settings", "Your name, app lock, updates", "settings"),
            },
        };
    }

    private static Button Link(string title, string detail, string route)
    {
        var button = new Button
        {
            Text = $"{title}\n{detail}",
            HorizontalOptions = LayoutOptions.Fill,
            Padding = new Thickness(16, 14),
        };
        button.Clicked += async (_, _) => await Shell.Current.GoToAsync(route);
        return button;
    }
}
