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
    }
}
