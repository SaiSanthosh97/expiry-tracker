namespace HomeTracker.App.Travel;

/// <summary>The Travel tab (option B): Travel Vault's Home, behind the fingerprint (see <see cref="TravelGate"/>).</summary>
public partial class TravelPage : VaultPage
{
    public TravelPage(TravelViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = viewModel;
    }
}

public partial class TripsPage : VaultPage
{
    public TripsPage(TripsViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = viewModel;
    }
}

public partial class SearchPage : VaultPage
{
    public SearchPage(SearchViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = viewModel;
    }
}
