using HomeTracker.App.Resources.Strings;
using HomeTracker.Platform.Core.Travel;
using HomeTracker.Platform.Core.Vault;

using HomeTracker.App.Services;

namespace HomeTracker.App.Travel;

/// <summary>A view model that loads its data when its page appears.</summary>
public interface ILoads
{
    Task LoadAsync();
}

/// <summary>
/// Base page for the Travel screens (Travel Vault's): loads its view model when shown, and reloads it when the vault changes (e.g. a sync brought something
/// new) while the page is visible. Optionally blocks screenshots on this screen.
/// </summary>
public class VaultPage : ContentPage
{
    private bool _visible;

    /// <summary>Block screenshots while this page is shown (identity documents, recovery code).</summary>
    public bool Secure { get; set; }

    protected static VaultHost Host => IPlatformApplication.Current!.Services.GetRequiredService<VaultHost>();

    protected static TravelGate Gate => IPlatformApplication.Current!.Services.GetRequiredService<TravelGate>();

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        if (!await CheckGateAsync())
        {
            return;
        }

        _visible = true;
        Host.Changed += OnVaultChanged;
        Activity.SetSecure(Secure);
        await SafeLoadAsync();
    }

    /// <summary>
    /// OnAppearing is "async void": an exception there would crash the whole app. A screen that fails to load
    /// shows a message instead and is logged, so the rest of the app keeps working.
    /// </summary>
    private async Task SafeLoadAsync()
    {
        try
        {
            await LoadAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Android.Util.Log.Error("HomeTracker", $"{GetType().Name} failed to load: {ex}");
            Dialogs.Toast(TravelResources.Common_LoadFailed);
        }
    }

    /// <summary>
    /// Travel's own lock: the screen stays hidden until the fingerprint, face or PIN is checked. Cancelled: back to
    /// the Lists tab. Also called when the app comes back to this screen.
    /// </summary>
    public async Task<bool> CheckGateAsync()
    {
        if (Gate.IsOpen)
        {
            Content?.IsVisible = true;
            return true;
        }

        Content?.IsVisible = false;
        if (await Gate.OpenAsync())
        {
            Content?.IsVisible = true;
            return true;
        }

        Dialogs.Toast("Travel needs your fingerprint, face or phone PIN.");
        await Shell.Current.GoToAsync("//main/lists");
        return false;
    }

    /// <summary>The app is leaving the screen: hide tickets and passports from the recent-apps preview.</summary>
    public void HideForLock() => Content?.IsVisible = false;

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        _visible = false;
        Host.Changed -= OnVaultChanged;
        Activity.SetSecure(false);
    }

    protected virtual Task LoadAsync() => BindingContext is ILoads loads && Host.IsOpen ? loads.LoadAsync() : Task.CompletedTask;

    private async void OnVaultChanged(VaultChange change)
    {
        if (_visible && change.FromSync)
        {
            await SafeLoadAsync();
        }
    }
}
