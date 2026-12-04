using HomeTracker.App.Services;

namespace HomeTracker.App.Views;

/// <summary>Shown over everything until the person unlocks with fingerprint, face or the phone's PIN (from Travel Vault).</summary>
public sealed class LockPage : ContentPage
{
    private readonly LockService _lock;
    private readonly Func<Task> _unlocked;

    public LockPage(LockService lockService, Func<Task> unlocked)
    {
        _lock = lockService;
        _unlocked = unlocked;
        var primary = (Color)Application.Current!.Resources["Primary"];
        BackgroundColor = primary;
        var button = new Button
        {
            Text = "Unlock",
            BackgroundColor = Colors.White,
            TextColor = primary,
            HorizontalOptions = LayoutOptions.Center,
            WidthRequest = 260,
            MinimumHeightRequest = 52,
        };
        button.Clicked += async (_, _) => await TryAsync();
        Content = new VerticalStackLayout
        {
            VerticalOptions = LayoutOptions.Center,
            Spacing = 24,
            Padding = 32,
            Children =
            {
                new Label { Text = "🔒", FontSize = 64, HorizontalOptions = LayoutOptions.Center },
                new Label { Text = AppInfo.Current.Name, FontSize = 28, TextColor = Colors.White, FontFamily = "OpenSansSemibold", HorizontalOptions = LayoutOptions.Center },
                new Label { Text = "Locked. Unlock with your fingerprint, face or the phone's PIN.", TextColor = Colors.White, HorizontalTextAlignment = TextAlignment.Center },
                button,
            },
        };
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await TryAsync();
    }

    // The lock screen can't be dismissed with Back.
    protected override bool OnBackButtonPressed() => true;

    private async Task TryAsync()
    {
        if (await _lock.UnlockAsync())
        {
            await _unlocked();
        }
    }
}
