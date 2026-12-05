using HomeTracker.App.Services;

namespace HomeTracker.App.Travel;

/// <summary>Navigation for the Travel screens (Travel Vault's, with its Home now the Travel tab).</summary>
public static class Nav
{
    public static Task GoAsync(string route, IDictionary<string, object>? parameters = null) =>
        MainThread.InvokeOnMainThreadAsync(() => parameters is null ? Shell.Current.GoToAsync(route) : Shell.Current.GoToAsync(route, parameters));

    public static Task BackAsync() => MainThread.InvokeOnMainThreadAsync(() => Shell.Current.GoToAsync(".."));

    public static Task DocumentAsync(string id) => GoAsync($"document?id={Uri.EscapeDataString(id)}");

    public static Task HomeAsync() => GoAsync("//main/travel");
}

/// <summary>Access to the Android activity for the Travel screens (brightness for showing a barcode).</summary>
public static class Activity
{
    public static AndroidX.Fragment.App.FragmentActivity? Current =>
        Microsoft.Maui.ApplicationModel.Platform.CurrentActivity as AndroidX.Fragment.App.FragmentActivity;

    /// <summary>
    /// Screenshots stay allowed, as in Travel Vault (the person's choice there). <paramref name="sensitive"/> marks
    /// the screens that would be protected if blocking is turned on later.
    /// </summary>
    public static void SetSecure(bool sensitive)
    {
        _ = sensitive;
    }

    public static void SetBarcodeMode(bool on)
    {
        if (Current is { } activity)
        {
            HomeTracker.Platform.Device.Security.ScreenSecurity.SetBarcodeMode(activity, on);
        }
    }
}
