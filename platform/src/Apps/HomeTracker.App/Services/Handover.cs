using System.Security.Cryptography;
using Android.Content;
using Android.Content.PM;
using HomeTracker.Platform.Core.Security;
using HomeTracker.Platform.Core.Vault;
using HomeTracker.Platform.Migration.Handover;

namespace HomeTracker.App.Services;

/// <summary>An app whose data can be brought over, and how to recognise the genuine one (its signing certificate).</summary>
public sealed record HandoverSource(string App, string Title, string Package, string CertificateSha256, SyncDialect Dialect, string What);

/// <summary>
/// Brings Travel Vault's or Family Lists' data over, with one tap, on the same phone. Their last release has a hand-over
/// screen that answers only this app (it checks this app's signing certificate). This app checks theirs too, sends a
/// one-time key, and gets back everything sealed to it: the groups with this phone's identity in them (so nobody joins
/// again), every record and file. The old app then stops syncing for good and offers to uninstall itself.
/// </summary>
public sealed class Handover(VaultHost host, AppSettings settings, Dialogs dialogs)
{
    public const string Action = "io.github.saisanthosh97.action.HANDOVER";

    public static readonly HandoverSource TravelVault = new(
        "travelvault", "Travel Vault", "io.github.saisanthosh97.travelvault",
        "29c74afbb1dc8a3a033c7b0779a423a58d0a2768c54d7c29194f49581e33fba9", SyncDialect.TravelVault, "tickets, trips and travellers");

    public static readonly HandoverSource FamilyLists = new(
        "familylists", "Family Lists", "io.github.saisanthosh97.familylists",
        "e34f153a6417e213d51b4a83befc37fffb2cc2378fd436d4b904777bd23a1602", SyncDialect.FamilyLists, "lists, bills and expenses");

    public static IReadOnlyList<HandoverSource> Sources { get; } = [TravelVault, FamilyLists];

    private static PackageManager Packages => Microsoft.Maui.ApplicationModel.Platform.AppContext.PackageManager!;

    public static bool IsDone(HandoverSource source) => Preferences.Default.Get($"handover.done.{source.App}", false);

    /// <summary>The old apps on this phone that are genuine (signed with their own key) and haven't handed over yet.</summary>
    public static IReadOnlyList<HandoverSource> Waiting() => Sources.Where(s => !IsDone(s) && IsGenuine(s)).ToList();

    /// <summary>Installed and signed with the app's own certificate (never a look-alike with the same package name).</summary>
    public static bool IsGenuine(HandoverSource source) => SigningCertificate.Of(source.Package) == source.CertificateSha256;

    /// <summary>Asks once per start, for each old app still waiting, whether to bring its data over now.</summary>
    public async Task OfferAsync()
    {
        foreach (var source in Waiting())
        {
            if (await dialogs.ConfirmAsync(
                    $"Bring over {source.Title}",
                    $"{source.Title} is on this phone. Bring its {source.What} into this app now? Your groups stay the same: nobody has to join again. {source.Title} then stops syncing, and you can uninstall it.",
                    "Bring over",
                    "Not now"))
            {
                await RunAsync(source);
            }
        }
    }

    public async Task RunAsync(HandoverSource source)
    {
        if (!IsGenuine(source) || !host.IsOpen)
        {
            await dialogs.AlertAsync(source.Title, $"{source.Title} isn't on this phone (or isn't the genuine app).");
            return;
        }

        using var oneTimeKey = DeviceKeyPair.Create();
        var request = new Intent(Action).SetPackage(source.Package).PutExtra("key", Convert.ToBase64String(oneTimeKey.Public.Agreement)).PutExtra("version", 1);
        var result = await ActivityResults.StartAsync(request);
        if (result is not { Code: Android.App.Result.Ok, Data.Data: { } uri })
        {
            return; // cancelled in the old app
        }

        try
        {
            // The file must come from the old app itself.
            if (uri.Authority is not { } authority || Packages.ResolveContentProvider(authority, 0)?.PackageName != source.Package)
            {
                throw new InvalidDataException("The hand-over didn't come from the app it was asked from.");
            }

            byte[] sealedBundle;
            await using (var stream = Microsoft.Maui.ApplicationModel.Platform.AppContext.ContentResolver!.OpenInputStream(uri)!)
            using (var buffer = new MemoryStream())
            {
                await stream.CopyToAsync(buffer);
                sealedBundle = buffer.ToArray();
            }

            var zip = HandoverImport.Open(sealedBundle, oneTimeKey, source.Dialect) ?? throw new InvalidDataException("The hand-over couldn't be opened.");
            var s = host.Services;
            var report = await new HandoverImport(s.Sync, s.SyncedRecords, s.SyncedFiles, s.Events, s.Bills.KeepHandedOverPhotoAsync).RunAsync(zip, source.App);
            Preferences.Default.Set($"handover.done.{source.App}", true);
            settings.CurrentGroupId ??= report.CurrentGroupId;
            Android.Util.Log.Info("HomeTracker", $"Handed over from {source.App}: {report.Groups} groups, {report.Records} records, {report.Files} files, {report.Skipped} skipped.");
            await dialogs.AlertAsync(
                source.Title,
                $"Done: {report.Groups} {(report.Groups == 1 ? "group" : "groups")} and everything in them are here. {source.Title} has stopped syncing; you can uninstall it.");
            if (await dialogs.ConfirmAsync(source.Title, $"Uninstall {source.Title} now?", "Uninstall", "Later"))
            {
                var uninstall = new Intent(Intent.ActionDelete, Android.Net.Uri.Parse("package:" + source.Package));
                uninstall.AddFlags(ActivityFlags.NewTask);
                Microsoft.Maui.ApplicationModel.Platform.AppContext.StartActivity(uninstall);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Android.Util.Log.Error("HomeTracker", $"Hand-over from {source.App} failed: {ex}");
            await dialogs.AlertAsync(source.Title, $"Bringing over {source.Title} didn't work. Nothing was lost: {source.Title} still has everything. Try again from More → Settings.");
        }
    }
}

/// <summary>SHA-256 of an installed app's (single) signing certificate, or null when it isn't installed or has several.</summary>
public static class SigningCertificate
{
    public static string? Of(string package)
    {
        var packages = Microsoft.Maui.ApplicationModel.Platform.AppContext.PackageManager!;
        try
        {
            Android.Content.PM.Signature[]? signers;
            if (OperatingSystem.IsAndroidVersionAtLeast(28))
            {
                var info = packages.GetPackageInfo(package, PackageInfoFlags.SigningCertificates);
                signers = info?.SigningInfo is { HasMultipleSigners: false } signing ? signing.GetApkContentsSigners() : null;
            }
            else
            {
#pragma warning disable CA1422, CS0618 // Android 8 has only the older API (same certificate)
                signers = packages.GetPackageInfo(package, PackageInfoFlags.Signatures)?.Signatures?.ToArray();
#pragma warning restore CA1422, CS0618
            }

            return signers is { Length: 1 } && signers[0].ToByteArray() is { } certificate
                ? Convert.ToHexStringLower(SHA256.HashData(certificate))
                : null;
        }
        catch (PackageManager.NameNotFoundException)
        {
            return null;
        }
    }
}

/// <summary>Starts another app's screen and waits for its answer (MainActivity passes results back).</summary>
public static class ActivityResults
{
    private static readonly Dictionary<int, TaskCompletionSource<(Android.App.Result Code, Intent? Data)>> Pending = [];
    private static int _next = 7100;

    public static Task<(Android.App.Result Code, Intent? Data)> StartAsync(Intent intent)
    {
        var activity = Microsoft.Maui.ApplicationModel.Platform.CurrentActivity ?? throw new InvalidOperationException("No screen to start from.");
        var code = Interlocked.Increment(ref _next);
        var done = new TaskCompletionSource<(Android.App.Result, Intent?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (Pending)
        {
            Pending[code] = done;
        }

        activity.StartActivityForResult(intent, code);
        return done.Task;
    }

    public static void Complete(int requestCode, Android.App.Result resultCode, Intent? data)
    {
        TaskCompletionSource<(Android.App.Result, Intent?)>? done;
        lock (Pending)
        {
            if (Pending.Remove(requestCode, out done) is false)
            {
                return;
            }
        }

        done!.TrySetResult((resultCode, data));
    }
}
