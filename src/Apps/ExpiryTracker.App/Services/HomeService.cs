using ExpiryTracker.App.Resources.Strings;
using System.Text.Json;
using HomeTracker.Core.Households;
using HomeTracker.Core.Security;
using HomeTracker.Core.Sync;

namespace ExpiryTracker.App.Services;

/// <summary>
/// The homes this phone belongs to, which one is shown, and this phone's identity. There is always at least
/// one home: a phone that never shared or joined anything has a private "My home".
/// </summary>
public sealed class HomeService(IHomeRepository repository, ItemService items, HomeTracker.Core.Medicines.IMedicineRepository medicines, Clock clock)
{
    private const string CurrentKey = "home.current";
    private const string DeviceIdKey = "device.id";
    private const string LastDeviceIdKey = "device.last-id";
    private const string ReplacesKey = "device.replaces";
    private const string DeviceNameKey = "device.name";
    private const string RemindKeyPrefix = "home.remind.";
    private const string ViewAllKey = "home.view-all";
    private const string ChannelsKeyPrefix = "home.channels.";
    private const string NamedAtKeyPrefix = "home.named-at.";

    private readonly SemaphoreSlim _lock = new(1, 1);

    /// <summary>Raised when homes are added, removed, renamed or switched.</summary>
    public event EventHandler? Changed;

    private static string? _deviceId;

    public DeviceIdentity Me => new(DeviceId(), Preferences.Default.Get(DeviceNameKey, DefaultDeviceName()));

    /// <summary>
    /// This phone's id lives in Android's "no backup" folder: a new phone restored from a backup must not
    /// pretend to be the old one (each phone ignores its own messages).
    /// </summary>
    private static string DeviceId()
    {
        if (_deviceId is not null)
        {
            return _deviceId;
        }

        var file = Path.Combine(Android.App.Application.Context.NoBackupFilesDir!.AbsolutePath, "device-id");
        var id = File.Exists(file) ? File.ReadAllText(file).Trim() : null;
        if (string.IsNullOrEmpty(id))
        {
            // 0.4.x kept the id in settings (never backed up then); keep it so this phone stays the same phone.
            id = Preferences.Default.Get<string?>(DeviceIdKey, null);
            if (id is null)
            {
                id = DeviceIdentity.NewId();
                // Settings restored from a backup still name the old phone: this phone replaces it.
                if (Preferences.Default.Get<string?>(LastDeviceIdKey, null) is { } previous && previous != id)
                {
                    Preferences.Default.Set(ReplacesKey, previous);
                }
            }

            File.WriteAllText(file, id);
        }

        Preferences.Default.Remove(DeviceIdKey);
        // Backed up with the other settings, so a restored phone knows which phone it replaces.
        Preferences.Default.Set(LastDeviceIdKey, id);
        return _deviceId = id;
    }

    private static DeviceKeyPair? _keys;

    /// <summary>
    /// This phone's own key pair, kept next to its id (never backed up): other phones use it to seal a new home key for
    /// this phone only, and to know who really sent a key change.
    /// </summary>
    public static DeviceKeyPair Keys
    {
        get
        {
            if (_keys is not null)
            {
                return _keys;
            }

            var file = Path.Combine(Android.App.Application.Context.NoBackupFilesDir!.AbsolutePath, "device-keys");
            if (File.Exists(file) && File.ReadAllText(file).Split('.') is [var signing, var agreement])
            {
                return _keys = DeviceKeyPair.Import(Convert.FromBase64String(signing), Convert.FromBase64String(agreement));
            }

            var keys = DeviceKeyPair.Create();
            var (s, a) = keys.ExportPrivate();
            // Written whole or not at all: half a file would make this phone a stranger to its family.
            File.WriteAllText(file + ".part", Convert.ToBase64String(s) + "." + Convert.ToBase64String(a));
            File.Move(file + ".part", file, overwrite: true);
            return _keys = keys;
        }
    }

    // ---- Key changes of shared homes (see HomeMembership) ----

    public static HomeChannels GetChannels(string homeId)
    {
        try
        {
            return JsonSerializer.Deserialize<HomeChannels>(Preferences.Default.Get(ChannelsKeyPrefix + homeId, "{}"), SyncCodec.Json) ?? new();
        }
        catch (JsonException)
        {
            return new();
        }
    }

    public static void SetChannels(string homeId, HomeChannels channels) =>
        Preferences.Default.Set(ChannelsKeyPrefix + homeId, JsonSerializer.Serialize(channels, SyncCodec.Json));

    /// <summary>Stores a home whose key or channel changed.</summary>
    public async Task SaveKeyChangeAsync(Home home, HomeChannels channels)
    {
        // The old channel first: if the app stops in between, the way back to it isn't lost.
        SetChannels(home.Id, channels);
        var current = await repository.GetHomesAsync();
        await repository.SaveHomeAsync(home with { Name = current.FirstOrDefault(h => h.Id == home.Id)?.Name ?? home.Name });
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>When the home got its name from someone (null: every phone still has the name it was created or joined with).</summary>
    public static DateTimeOffset? NamedAt(string homeId) =>
        Preferences.Default.Get(NamedAtKeyPrefix + homeId, 0L) is var ms and > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;

    /// <summary>Takes over a name given on another phone, if it is newer.</summary>
    public async Task<bool> ApplyNameAsync(string homeId, string name, DateTimeOffset at)
    {
        name = name.Trim();
        if (name.Length is 0 or > 100 || at > clock.Now.AddDays(1) || at.ToUnixTimeMilliseconds() <= (NamedAt(homeId)?.ToUnixTimeMilliseconds() ?? 0)
            || (await repository.GetHomesAsync()).FirstOrDefault(h => h.Id == homeId) is not { } home)
        {
            return false;
        }

        Preferences.Default.Set(NamedAtKeyPrefix + homeId, at.ToUnixTimeMilliseconds());
        await repository.SaveHomeAsync(home with { Name = name });
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>After restoring a backup: this phone continues for the one the backup was made on.</summary>
    public async Task AfterRestoreAsync(DeviceIdentity old, IReadOnlyList<Home> restored)
    {
        if (!HasChosenName)
        {
            Preferences.Default.Set(DeviceNameKey, old.Name);
        }

        if (restored.Count > 0)
        {
            if (old.DeviceId != DeviceId() && restored.Any(h => h.IsShared))
            {
                Preferences.Default.Set(ReplacesKey, old.DeviceId);
            }

            await RemoveUnusedDefaultHomeAsync(restored.Select(h => h.Id).ToHashSet());
            if (await GetAsync(Preferences.Default.Get(CurrentKey, "")) is null)
            {
                Preferences.Default.Set(CurrentKey, restored[0].Id);
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The phone this one replaced when it was restored from a backup, until the family has been told.</summary>
    public static string? ReplacesDeviceId => Preferences.Default.Get<string?>(ReplacesKey, null);

    public static void ReplacementAnnounced() => Preferences.Default.Remove(ReplacesKey);

    /// <summary>Forgets a family phone (e.g. one that was replaced by a new phone).</summary>
    public Task ForgetDeviceAsync(string homeId, string deviceId) => repository.DeleteDeviceAsync(homeId, deviceId);

    public void SetDeviceName(string name)
    {
        Preferences.Default.Set(DeviceNameKey, name.Trim());
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>All homes, oldest first. Creates "My home" (and moves older items into it) on first use.</summary>
    public async Task<IReadOnlyList<Home>> GetHomesAsync()
    {
        await _lock.WaitAsync();
        try
        {
            var homes = await repository.GetHomesAsync();
            if (homes.Count == 0)
            {
                var home = Home.CreateLocal(AppResources.Home_DefaultName, clock.Now);
                await repository.SaveHomeAsync(home);
                homes = [home];
            }

            await items.AdoptItemsWithoutHomeAsync(homes[0].Id);
            return homes;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<Home> GetCurrentAsync()
    {
        var homes = await GetHomesAsync();
        var id = Preferences.Default.Get<string?>(CurrentKey, null);
        return homes.FirstOrDefault(h => h.Id == id) ?? homes[0];
    }

    public async Task<Home?> GetAsync(string homeId) => (await GetHomesAsync()).FirstOrDefault(h => h.Id == homeId);

    public void SetCurrent(string homeId)
    {
        Preferences.Default.Set(CurrentKey, homeId);
        Preferences.Default.Set(ViewAllKey, false);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>True when the main screen shows every home at once ("All homes").</summary>
    public static bool ViewAll => Preferences.Default.Get(ViewAllKey, false);

    public void SetViewAll()
    {
        Preferences.Default.Set(ViewAllKey, true);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Creates another home on this phone (e.g. "Ravi's flat") and shows it.</summary>
    public async Task<Home> CreateAsync(string name)
    {
        await GetHomesAsync();
        var home = Home.CreateLocal(name.Trim(), clock.Now);
        await repository.SaveHomeAsync(home);
        SetCurrent(home.Id);
        return home;
    }

    /// <summary>False until the person has typed their own name (the phone model name is only a placeholder).</summary>
    public bool HasChosenName => Preferences.Default.ContainsKey(DeviceNameKey);

    public async Task<Home> RenameAsync(Home home, string name)
    {
        // Read again: its key may have changed since the screen was opened.
        var renamed = (await GetAsync(home.Id) ?? home) with { Name = name.Trim() };
        await repository.SaveHomeAsync(renamed);
        Preferences.Default.Set(NamedAtKeyPrefix + home.Id, clock.Now.ToUnixTimeMilliseconds());
        Changed?.Invoke(this, EventArgs.Empty);
        return renamed;
    }

    /// <summary>Gives the home a secret key and channel so family phones can join it.</summary>
    public async Task<Home> StartSharingAsync(Home home)
    {
        if (home.IsShared)
        {
            return home;
        }

        var shared = home.StartSharing();
        await repository.SaveHomeAsync(shared);
        Changed?.Invoke(this, EventArgs.Empty);
        return shared;
    }

    /// <summary>Adds a home from an invite (or refreshes it if this phone was already in it) and shows it.</summary>
    public async Task<Home> JoinAsync(Home invited)
    {
        var existing = await GetAsync(invited.Id);
        var home = existing is null ? invited : existing with { Key = invited.Key, Topic = invited.Topic, RelayUrl = invited.RelayUrl };
        SetChannels(home.Id, new HomeChannels());
        await repository.SaveHomeAsync(home);
        await RemoveUnusedDefaultHomeAsync(new HashSet<string> { home.Id });
        SetCurrent(home.Id);
        return home;
    }

    /// <summary>An unused, empty "My home" from first start is replaced by the joined or restored home.</summary>
    private async Task RemoveUnusedDefaultHomeAsync(IReadOnlySet<string> keep)
    {
        var homes = await repository.GetHomesAsync();
        foreach (var other in homes.Where(h => !keep.Contains(h.Id) && !h.IsShared && h.Name == AppResources.Home_DefaultName))
        {
            if ((await items.GetEverythingAsync(other.Id)).Count == 0)
            {
                await repository.DeleteHomeAsync(other.Id);
            }
        }
    }

    /// <summary>Removes the home and its items from this phone. Other phones keep theirs.</summary>
    public async Task LeaveAsync(Home home)
    {
        await repository.DeleteHomeAsync(home.Id);
        await items.PurgeHomeAsync(home.Id);
        await medicines.PurgeHomeAsync(home.Id);
        Preferences.Default.Remove(RemindKeyPrefix + home.Id);
        Preferences.Default.Remove(ChannelsKeyPrefix + home.Id);
        Preferences.Default.Remove(NamedAtKeyPrefix + home.Id);
        if (Preferences.Default.Get<string?>(CurrentKey, null) == home.Id)
        {
            Preferences.Default.Remove(CurrentKey);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public Task<IReadOnlyList<FamilyDevice>> GetDevicesAsync(string homeId) => repository.GetDevicesAsync(homeId);

    public Task SaveDeviceAsync(FamilyDevice device) => repository.SaveDeviceAsync(device);

    /// <summary>Whether the daily reminder includes this home's items (on by default).</summary>
    public static bool GetRemind(string homeId) => Preferences.Default.Get(RemindKeyPrefix + homeId, true);

    public static void SetRemind(string homeId, bool remind) => Preferences.Default.Set(RemindKeyPrefix + homeId, remind);

    private static string DefaultDeviceName()
    {
        var name = DeviceInfo.Current.Name;
        return string.IsNullOrWhiteSpace(name) ? DeviceInfo.Current.Model : name;
    }
}
