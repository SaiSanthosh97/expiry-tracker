using HomeTracker.Core.Households;
using HomeTracker.Core.Items;
using HomeTracker.Core.Medicines;
using HomeTracker.Core.Security;

namespace HomeTracker.Core.Backup;

/// <param name="Homes">Homes that came from the backup (not those already on this phone).</param>
public sealed record RestoreResult(IReadOnlyList<Home> Homes, int Items);

/// <summary>Writes everything on this phone into one encrypted file, and puts such a file back.</summary>
public sealed class BackupService(IHomeRepository homes, IItemRepository items, IMedicineRepository medicines)
{
    private static readonly DateTime AllDoses = new(2000, 1, 1);

    /// <param name="output">Must be readable too: the file is opened again before it counts as a backup.</param>
    public async Task ExportAsync(
        Stream output, string password, DeviceIdentity me, DateTimeOffset now, Func<string, Task<byte[]?>> readPhoto,
        int iterations = BackupKey.DefaultIterations, CancellationToken cancellationToken = default)
    {
        if (password.Length < BackupKey.MinPasswordLength)
        {
            throw new ArgumentException("The backup password is too short.", nameof(password));
        }

        var manifest = new BackupManifest
        {
            CreatedAt = now,
            Device = me,
            Homes = [.. await homes.GetHomesAsync()],
            Items = [.. await items.GetEverythingAsync()],
            Medicines = [.. await medicines.GetMedicinesAsync(includeDeleted: true)],
            Doses = [.. await medicines.GetEventsAsync(AllDoses)],
        };
        foreach (var home in manifest.Homes)
        {
            manifest.Phones.AddRange(await homes.GetDevicesAsync(home.Id));
        }

        await BackupFormat.WriteAsync(output, manifest, Photos(manifest), readPhoto, password, iterations, cancellationToken);

        output.Position = 0;
        using var check = await BackupFormat.OpenAsync(output, password, cancellationToken);
        if (check.Manifest.Homes.Count != manifest.Homes.Count || check.Manifest.Items.Count != manifest.Items.Count)
        {
            throw new InvalidDataException("The backup couldn't be read back.");
        }
    }

    /// <summary>
    /// Adds the backup to what is on this phone. Nothing here is lost: of an item in both, the copy changed last stays,
    /// and a home that is already shared here keeps its (newer) key.
    /// </summary>
    public async Task<RestoreResult> ImportAsync(OpenedBackup backup, Func<string, byte[], Task> savePhoto)
    {
        var manifest = backup.Manifest;
        var here = (await homes.GetHomesAsync()).ToDictionary(h => h.Id);
        var added = new List<Home>();
        foreach (var home in manifest.Homes)
        {
            if (here.TryGetValue(home.Id, out var existing) && (existing.IsShared || !home.IsShared))
            {
                continue;
            }

            await homes.SaveHomeAsync(home);
            added.Add(home);
            foreach (var phone in manifest.Phones.Where(p => p.HomeId == home.Id))
            {
                await homes.SaveDeviceAsync(phone);
            }
        }

        // Photos first, so an item never shows without the photo the backup has for it.
        foreach (var photo in Photos(manifest))
        {
            if (await backup.ReadFileAsync(photo) is { } content)
            {
                await savePhoto(photo, content);
            }
        }

        var changes = ItemExport.ChangesToApply(await items.GetEverythingAsync(), manifest.Items);
        foreach (var item in changes)
        {
            await items.SaveAsync(item);
        }

        var knownMedicines = (await medicines.GetMedicinesAsync(includeDeleted: true)).ToDictionary(m => m.Id);
        foreach (var medicine in manifest.Medicines.Where(m => !knownMedicines.TryGetValue(m.Id, out var mine) || m.UpdatedAt > mine.UpdatedAt))
        {
            await medicines.SaveMedicineAsync(medicine);
        }

        var knownDoses = (await medicines.GetEventsAsync(AllDoses)).ToDictionary(d => d.Id);
        foreach (var dose in manifest.Doses.Where(d => !knownDoses.TryGetValue(d.Id, out var mine) || d.RecordedAt > mine.RecordedAt))
        {
            await medicines.SaveEventAsync(dose);
        }

        return new RestoreResult(added, changes.Count(i => !i.IsDeleted));
    }

    private static List<string> Photos(BackupManifest manifest) =>
        manifest.Items.Where(i => !i.IsDeleted && !string.IsNullOrEmpty(i.PhotoPath)).Select(i => i.PhotoPath!).Distinct().ToList();
}
