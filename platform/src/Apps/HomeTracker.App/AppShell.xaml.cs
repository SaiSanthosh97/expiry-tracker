using HomeTracker.App.Views;

namespace HomeTracker.App;

public partial class AppShell : Shell
{
    public AppShell()
    {
        InitializeComponent();
        Routing.RegisterRoute("month", typeof(MonthPage));
        Routing.RegisterRoute("todo", typeof(TodoPage));
        Routing.RegisterRoute("expenses", typeof(ExpensesPage));
        Routing.RegisterRoute("item", typeof(ItemPage));
        Routing.RegisterRoute("bill", typeof(BillPage));
        Routing.RegisterRoute("spending", typeof(SpendingPage));
        Routing.RegisterRoute("join", typeof(JoinPage));
        Routing.RegisterRoute("import", typeof(ImportPage));
        // Under the More tab (option B).
        Routing.RegisterRoute("group", typeof(GroupPage));
        Routing.RegisterRoute("settings", typeof(SettingsPage));
        Routing.RegisterRoute("reminders", typeof(ReminderSettingsPage));
        // Use It Before tab.
        Routing.RegisterRoute("uib-item", typeof(TrackedItemPage));
        Routing.RegisterRoute("uib-add", typeof(AddTrackedPage));
        Routing.RegisterRoute("uib-attention", typeof(AttentionPage));
        // Travel tab (Travel Vault's screens; Trips and Search were its tabs).
        Routing.RegisterRoute("trips", typeof(Travel.TripsPage));
        Routing.RegisterRoute("search", typeof(Travel.SearchPage));
        Routing.RegisterRoute("trip", typeof(Travel.TripPage));
        Routing.RegisterRoute("document", typeof(Travel.DocumentPage));
        Routing.RegisterRoute("edit", typeof(Travel.EditDocumentPage));
        Routing.RegisterRoute("review", typeof(Travel.ReviewImportPage));
        Routing.RegisterRoute("viewer", typeof(Travel.ViewerPage));
        Routing.RegisterRoute("travelers", typeof(Travel.TravelersPage));
        Routing.RegisterRoute("deleted", typeof(Travel.RecentlyDeletedPage));
    }
}
