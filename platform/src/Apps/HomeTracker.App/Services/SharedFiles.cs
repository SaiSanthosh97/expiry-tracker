using HomeTracker.App.Travel;
using HomeTracker.Platform.Device.Files;

namespace HomeTracker.App.Services;

/// <summary>
/// A photo or PDF shared into the app could be a bill (Lists) or a ticket (Travel). Both apps used to take every
/// share; now the person is asked once the app is open and unlocked. Also opens Travel for a travel reminder's tap.
/// </summary>
public static class SharedFiles
{
    private static readonly Lock Gate = new();
    private static List<SharedItem>? _pending;
    private static bool _openTravel;
    private static bool _asking;

    /// <summary>Files shared from another app (read already: the sender's permission is temporary).</summary>
    public static void Put(IReadOnlyList<SharedItem> files)
    {
        lock (Gate)
        {
            _pending = [.. files];
        }

        MainThread.BeginInvokeOnMainThread(() => _ = HandleAsync());
    }

    /// <summary>A travel reminder was tapped: open its document on the Travel tab (behind the fingerprint).</summary>
    public static void OpenTravelDocument(string documentId)
    {
        TravelInbox.OpenDocument(documentId);
        lock (Gate)
        {
            _openTravel = true;
        }

        MainThread.BeginInvokeOnMainThread(() => _ = HandleAsync());
    }

    /// <summary>Called when something arrives and again once the app is open and unlocked.</summary>
    public static async Task HandleAsync()
    {
        var services = IPlatformApplication.Current?.Services;
        if (_asking || Shell.Current is null || services?.GetService<VaultHost>()?.IsOpen != true
            || services.GetRequiredService<LockService>().NeedsUnlock
            || !Shell.Current.CurrentState.Location.OriginalString.Contains("main", StringComparison.Ordinal))
        {
            return;
        }

        List<SharedItem>? files;
        bool openTravel;
        lock (Gate)
        {
            (files, _pending, openTravel, _openTravel) = (_pending, null, _openTravel, false);
        }

        _asking = true;
        try
        {
            if (files is { Count: > 0 })
            {
                const string bill = "A bill, for a monthly list";
                const string ticket = "A ticket or travel document";
                var choice = await services.GetRequiredService<Dialogs>().ChooseAsync(
                    files.Count == 1 ? "What did you share?" : $"What are these {files.Count} files?", bill, ticket);
                if (choice == bill)
                {
                    Inbox.Put(files[0].Content, files[0].FileName);
                    Dialogs.Toast("Open the month's list: it offers to read the bill.");
                    await Shell.Current.GoToAsync("//main/lists");
                }
                else if (choice == ticket)
                {
                    TravelInbox.AddShared(files);
                    openTravel = true;
                }
            }

            if (openTravel)
            {
                // The Travel tab asks for the fingerprint, then imports or opens what's waiting.
                await Shell.Current.GoToAsync("//main/travel");
            }
        }
        finally
        {
            _asking = false;
        }
    }
}
