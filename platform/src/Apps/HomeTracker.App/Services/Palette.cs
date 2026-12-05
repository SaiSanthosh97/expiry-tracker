namespace HomeTracker.App.Services;

/// <summary>Status colours for code (same values as Resources/Styles/Colors.xaml).</summary>
public static class Palette
{
    public static readonly Color Danger = Color.FromArgb("#B3261E");
    public static readonly Color Warning = Color.FromArgb("#9A4D00");
    public static readonly Color Ok = Color.FromArgb("#1E7B34");
    public static readonly Color Info = Color.FromArgb("#0B57D0");
    public static readonly Color Subtle = Color.FromArgb("#5F6368");

    // Use It Before's expiry states.
    public static readonly Color Expired = Color.FromArgb("#B3261E");
    public static readonly Color UseSoon = Color.FromArgb("#9A4D00");
    public static readonly Color Fresh = Color.FromArgb("#1E7B34");
    public static readonly Color NoDate = Color.FromArgb("#5F6368");
}
