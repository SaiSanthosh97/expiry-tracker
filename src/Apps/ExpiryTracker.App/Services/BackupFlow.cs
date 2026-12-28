using System.Text.Json;
using ExpiryTracker.App.Resources.Strings;
using ExpiryTracker.App.Views;
using HomeTracker.Core.Backup;
using HomeTracker.Device.Files;

namespace ExpiryTracker.App.Services;

/// <summary>Making and restoring the password-protected backup file, with its dialogs.</summary>
public sealed class BackupFlow(BackupService backups, HomeService homes, ItemService items, FamilySyncService sync, Dialogs dialogs, Clock clock)
{
    private const string FileType = "application/octet-stream";

    private static string Folder => Path.Combine(FileSystem.CacheDirectory, "backup");

    /// <param name="share">Send it to another app instead of saving it in Downloads.</param>
    /// <param name="busy">Shows or hides the "please wait" sign.</param>
    public async Task BackUpAsync(bool share, Action<bool> busy)
    {
        if (!share && !OperatingSystem.IsAndroidVersionAtLeast(29) && await Permissions.RequestAsync<Permissions.StorageWrite>() != PermissionStatus.Granted)
        {
            return;
        }

        if (await PasswordPage.AskAsync(choose: true) is not { } password)
        {
            return;
        }

        busy(true);
        try
        {
            var name = $"use-it-before-{clock.Now.LocalDateTime:yyyy-MM-dd-HHmm}.uibbackup";
            var path = NewFile(name);
            await using (var output = new FileStream(path, FileMode.Create, FileAccess.ReadWrite))
            {
                await Task.Run(() => backups.ExportAsync(output, password, homes.Me, clock.Now,
                    photo => Task.FromResult(PhotoStore.IsValidName(photo) ? PhotoStore.ReadBytes(photo) : null)));
            }

            if (share)
            {
                await Share.Default.RequestAsync(new ShareFileRequest(AppResources.Backup_Title, new ShareFile(path, FileType)));
                return; // the other app may still be reading the (encrypted) file; it is deleted next time
            }

            string where;
            await using (var input = File.OpenRead(path))
            {
                where = await Downloads.SaveAsync(input, name, FileType);
            }

            File.Delete(path);
            await dialogs.AlertAsync(AppResources.Backup_Title, string.Format(AppResources.Backup_Saved, where));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            await dialogs.AlertAsync(AppResources.Backup_Title, AppResources.Backup_Failed);
        }
        finally
        {
            busy(false);
        }
    }

    public async Task RestoreAsync(Action<bool> busy)
    {
        if (!await dialogs.ConfirmAsync(AppResources.Backup_Restore, AppResources.Restore_Where, AppResources.Restore_Choose, AppResources.Common_Cancel)
            || Platform.CurrentActivity is not { } activity)
        {
            return;
        }

        await using var picked = await DownloadsPicker.PickAsync(activity);
        if (picked is null || await PasswordPage.AskAsync(choose: false) is not { } password)
        {
            return;
        }

        busy(true);
        var path = NewFile("restore.uibbackup");
        try
        {
            // Copied first: a file from Google Drive can't be read back and forth.
            await using (var copy = File.Create(path))
            {
                await picked.CopyToAsync(copy);
            }

            RestoreResult result;
            await using (var file = File.OpenRead(path))
            {
                using var backup = await Task.Run(() => BackupFormat.OpenAsync(file, password));
                result = await Task.Run(() => backups.ImportAsync(backup, PhotoStore.SaveReceivedAsync));
                await homes.AfterRestoreAsync(backup.Manifest.Device, result.Homes);
            }

            items.NotifyRestored();
            await sync.AfterRestoreAsync(result.Homes);
            busy(false);
            await dialogs.AlertAsync(AppResources.Backup_Restore, string.Format(AppResources.Restore_Done, result.Homes.Count, result.Items));
        }
        catch (WrongBackupPasswordException)
        {
            await dialogs.AlertAsync(AppResources.Backup_Restore, AppResources.Restore_WrongPassword);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or FormatException or JsonException)
        {
            await dialogs.AlertAsync(AppResources.Backup_Restore, AppResources.Restore_NotABackup);
        }
        finally
        {
            File.Delete(path);
            busy(false);
        }
    }

    /// <summary>A working copy in the app's private cache; older ones are deleted.</summary>
    private static string NewFile(string name)
    {
        try
        {
            if (Directory.Exists(Folder))
            {
                Directory.Delete(Folder, recursive: true);
            }
        }
        catch (IOException)
        {
            // Deleted next time.
        }

        Directory.CreateDirectory(Folder);
        return Path.Combine(Folder, name);
    }
}
