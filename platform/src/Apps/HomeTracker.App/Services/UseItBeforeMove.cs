using HomeTracker.Platform.Migration.UseItBefore;

namespace HomeTracker.App.Services;

/// <summary>
/// When this app arrives as Use It Before's update, Use It Before's data is still in the app folder. On the first
/// start it is brought over, without asking: the phone is set up with the name it had in Use It Before, every home
/// becomes a group (the other phones of a home find it by themselves), and items, photos and medicines come across.
/// The old file is kept, renamed, as a backup; nothing is deleted.
/// </summary>
public static class UseItBeforeMove
{
    private static string Folder => FileSystem.AppDataDirectory;

    private static string OldDatabase => UseItBeforeImport.DatabasePath(Folder);

    /// <summary>Use It Before's data is here and hasn't been brought over yet.</summary>
    public static bool Pending => File.Exists(OldDatabase);

    /// <summary>The name this phone had in Use It Before (shown to the people in its homes).</summary>
    public static string OldName => Preferences.Default.Get<string?>("device.name", null) is { Length: > 0 } name ? name : DeviceInfo.Current.Name;

    /// <returns>False when it failed (the old file stays, and it is tried again on the next start).</returns>
    public static async Task<bool> RunAsync(VaultHost host, AppSettings settings)
    {
        try
        {
            var s = host.Services;
            var import = new UseItBeforeImport(s.Sync, s.Session, s.ItemRepository, s.ItemPhotos, s.MedicineRepository, s.Events);
            var current = Preferences.Default.Get<string?>("home.current", null);
            var report = await import.RunAsync(OldDatabase, UseItBeforeImport.PhotosFolder(Folder), current);
            if (current is not null && report.GroupForHome.TryGetValue(current, out var groupId))
            {
                settings.CurrentGroupId = groupId;
            }
            else if (report.GroupForHome.Count > 0)
            {
                settings.CurrentGroupId ??= report.GroupForHome.Values.First();
            }

            File.Move(OldDatabase, OldDatabase + ".moved", overwrite: true);
            Android.Util.Log.Info("HomeTracker", $"Use It Before brought over: {report.Groups} groups, {report.Items} items, {report.Photos} photos, {report.Medicines} medicines.");
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Android.Util.Log.Error("HomeTracker", $"Bringing over Use It Before's data failed: {ex}");
            return false;
        }
    }
}
