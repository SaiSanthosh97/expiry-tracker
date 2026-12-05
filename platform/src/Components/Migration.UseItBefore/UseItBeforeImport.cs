using System.Globalization;
using System.Text.Json;
using HomeTracker.Platform.Core.Common;
using HomeTracker.Platform.Core.Families;
using HomeTracker.Platform.Core.Items;
using HomeTracker.Platform.Core.Medicines;
using HomeTracker.Platform.Core.ShelfLife;
using HomeTracker.Platform.Core.Sync;
using HomeTracker.Platform.Core.Vault;
using Microsoft.Data.Sqlite;

namespace HomeTracker.Platform.Migration.UseItBefore;

/// <summary>What was brought over.</summary>
public sealed record ImportReport(int Groups, int Items, int Photos, int Medicines, int Doses, IReadOnlyDictionary<string, string> GroupForHome);

/// <summary>
/// Brings Use It Before's data into the app, once, on the phone it was on. This app is Use It Before's update, so its
/// files are in the same app folder: <c>items.db3</c> (plain SQLite, written by sqlite-net) and <c>photos/</c>.
/// <list type="bullet">
/// <item>Each home becomes a group (<see cref="FamilySync.UpgradeHomeAsync"/>): a shared home finds its other phones by itself.</item>
/// <item>Items, medicines and doses get versions made from Use It Before's own change times, so every phone of a home
/// imports exactly the same versions: they don't fight, and whatever one phone has that another missed still reaches it.</item>
/// <item>Photos keep their names (the same on every phone of the home, as Use It Before shared them) and are stored encrypted.</item>
/// </list>
/// The old file is left in place (renamed by the app afterwards), so nothing is lost if anything goes wrong.
/// </summary>
public sealed class UseItBeforeImport(FamilySync sync, VaultSession session, IItemRepository items, ItemPhotos photos, IMedicineRepository medicines, VaultEvents events)
{
    /// <summary>The node name in every imported version: the same on every phone, so the copies are equal.</summary>
    public const string VersionNode = "uib";

    private static readonly JsonSerializerOptions ScheduleJson = new(JsonSerializerDefaults.Web);

    public static string DatabasePath(string appFolder) => Path.Combine(appFolder, "items.db3");

    public static string PhotosFolder(string appFolder) => Path.Combine(appFolder, "photos");

    /// <param name="currentHomeId">Use It Before's open home (its "home.current" preference), for items from before homes existed.</param>
    public async Task<ImportReport> RunAsync(string databasePath, string photosFolder, string? currentHomeId, CancellationToken ct = default)
    {
        var old = ReadDatabase(databasePath);

        // Homes → groups. Items from before homes existed go to the open home (or a "Home" made for them).
        var homes = old.Homes.ToList();
        if (homes.Count == 0 && (old.Items.Count > 0 || old.Medicines.Count > 0))
        {
            homes.Add(new OldHome("home", "Home", null, null, Family.DefaultRelay, session.Now));
        }

        var groupFor = new Dictionary<string, string>();
        foreach (var home in homes)
        {
            var family = await sync.UpgradeHomeAsync(
                new HomeUpgrade(home.Id, home.Name, home.Key, home.Relay, home.CreatedAt, [GroupSections.Food, GroupSections.Medicines]),
                ct);
            groupFor[home.Id] = family.Id;
        }

        var fallback = currentHomeId is not null && groupFor.TryGetValue(currentHomeId, out var current) ? current : groupFor.Values.FirstOrDefault();
        string? GroupOf(string? homeId) => homeId is not null && groupFor.TryGetValue(homeId, out var g) ? g : fallback;

        // Items, then their photos (a photo is only kept for an item that refers to it).
        var itemCount = 0;
        var withPhotos = new List<(TrackedItem Item, string File)>();
        foreach (var row in old.Items)
        {
            if (GroupOf(row.HomeId) is not { } groupId)
            {
                continue;
            }

            var photoId = PhotoIdOf(row.PhotoPath);
            var photoFile = photoId is null ? null : Path.Combine(photosFolder, row.PhotoPath!);
            var hasFile = photoFile is not null && File.Exists(photoFile);
            var item = row.ToItem(groupId, photoId, hasFile ? new FileInfo(photoFile!).Length : ItemPhotos.MaxSize);
            await SaveAsync(item, RecordTypes.TrackedItem, items.SaveAsync, ct);
            itemCount++;
            if (hasFile && !await photos.HasAsync(photoId!, ct))
            {
                withPhotos.Add((item, photoFile!));
            }
        }

        var photoCount = 0;
        foreach (var (item, file) in withPhotos)
        {
            var bytes = await File.ReadAllBytesAsync(file, ct);
            if (bytes.LongLength <= ItemPhotos.MaxSize && await photos.StoreAsync(item.FamilyId, item.PhotoId!, bytes, ct) is not null)
            {
                photoCount++;
            }
        }

        // Medicines and their dose records (dose ids get the new form: "_" instead of "@").
        var medicineCount = 0;
        var homeOfMedicine = new Dictionary<string, string>();
        foreach (var row in old.Medicines)
        {
            if (GroupOf(row.HomeId) is not { } groupId || row.ToMedicine(groupId) is not { } medicine)
            {
                continue;
            }

            homeOfMedicine[medicine.Id] = groupId;
            await SaveAsync(medicine, RecordTypes.Medicine, medicines.SaveAsync, ct);
            medicineCount++;
        }

        var doseCount = 0;
        foreach (var row in old.Doses)
        {
            if (!homeOfMedicine.TryGetValue(row.MedicineId, out var groupId))
            {
                continue;
            }

            var dose = row.ToDose(groupId);
            await SaveAsync(dose, RecordTypes.Dose, medicines.SaveDoseAsync, ct);
            doseCount++;
        }

        return new ImportReport(groupFor.Count, itemCount, photoCount, medicineCount, doseCount, groupFor);
    }

    /// <summary>The version every phone of the home gives this record: Use It Before's own change time.</summary>
    public static HybridTimestamp VersionOf(long updatedAtMs) => new(updatedAtMs, 0, VersionNode);

    /// <summary>Saves an imported record and queues it for the group (a phone that already has it ignores it: same version).</summary>
    private async Task SaveAsync<T>(T record, string type, Func<T, CancellationToken, Task> save, CancellationToken ct)
        where T : IVersioned
    {
        session.Versions.Observe(record.Version); // later edits here are newer than anything imported
        await save(record, ct);
        await events.PublishAsync(new VaultChange(record.FamilyId, type, record.Id), ct);
    }

    /// <summary>Use It Before's photo names are 32 hex characters + ".jpg"; the id is the hex part.</summary>
    internal static string? PhotoIdOf(string? fileName) =>
        fileName is { Length: 36 } && fileName.EndsWith(".jpg", StringComparison.Ordinal) && fileName[..32].All(char.IsAsciiHexDigitLower)
            ? fileName[..32]
            : null;

    // ------------------------------------------------------------------ reading the old file

    internal sealed record OldData(IReadOnlyList<OldHome> Homes, IReadOnlyList<OldItem> Items, IReadOnlyList<OldMedicine> Medicines, IReadOnlyList<OldDose> Doses);

    internal sealed record OldHome(string Id, string Name, byte[]? Key, string? Topic, string Relay, DateTimeOffset CreatedAt);

    internal static OldData ReadDatabase(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        var tables = Read(connection, "SELECT name FROM sqlite_master WHERE type = 'table'", r => r.GetString(0)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var homes = tables.Contains("Homes")
            ? Read(connection, "SELECT Id, Name, KeyBase64, Topic, RelayUrl, CreatedAtMs FROM Homes", r => new OldHome(
                r.GetString(0),
                r.GetString(1),
                r.IsDBNull(2) ? null : Convert.FromBase64String(r.GetString(2)),
                r.IsDBNull(3) ? null : r.GetString(3),
                Uri.TryCreate(r.IsDBNull(4) ? "" : r.GetString(4), UriKind.Absolute, out var relay) && relay.Scheme == Uri.UriSchemeHttps ? relay.ToString().TrimEnd('/') : Family.DefaultRelay,
                DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(5))))
            : [];

        var items = tables.Contains("Items")
            ? Read(connection, "SELECT * FROM Items", OldItem.Read)
            : [];

        var medicines = tables.Contains("Medicines")
            ? Read(connection, "SELECT * FROM Medicines", OldMedicine.Read)
            : [];

        var doses = tables.Contains("Doses")
            ? Read(connection, "SELECT * FROM Doses", OldDose.Read)
            : [];

        return new OldData(homes, items, medicines, doses);
    }

    private static List<T> Read<T>(SqliteConnection connection, string sql, Func<SqliteDataReader, T> map)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var list = new List<T>();
        while (reader.Read())
        {
            list.Add(map(reader));
        }

        return list;
    }

    private static int? Int(SqliteDataReader r, string column) => Has(r, column, out var i) && !r.IsDBNull(i) ? r.GetInt32(i) : null;

    private static long? Long(SqliteDataReader r, string column) => Has(r, column, out var i) && !r.IsDBNull(i) ? r.GetInt64(i) : null;

    private static string? Text(SqliteDataReader r, string column) => Has(r, column, out var i) && !r.IsDBNull(i) ? r.GetString(i) : null;

    private static bool Bool(SqliteDataReader r, string column) => Long(r, column) is > 0;

    /// <summary>Columns were added over Use It Before's versions: an older file simply lacks some.</summary>
    private static bool Has(SqliteDataReader r, string column, out int index)
    {
        for (index = 0; index < r.FieldCount; index++)
        {
            if (string.Equals(r.GetName(index), column, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        index = -1;
        return false;
    }

    private static DateOnly? Day(int? dayNumber) => dayNumber is { } n ? DateOnly.FromDayNumber(n) : null;

    private static ShelfLifeDuration? Duration(int? amount, int? unit) =>
        amount is { } a && unit is { } u && Enum.IsDefined((ShelfLifeUnit)u) ? new ShelfLifeDuration(a, (ShelfLifeUnit)u) : null;

    internal sealed record OldItem(
        string Id, string? HomeId, string Name, string CategoryId, int Quantity, string? AddedBy, string? Barcode, int AddedDate,
        int? PrintedExpiry, int? ManufactureDate, int? BestBeforeAmount, int? BestBeforeUnit, int? ShelfLifeAmount, int? ShelfLifeUnit,
        int? OpenedDate, int? AfterOpeningAmount, int? AfterOpeningUnit, int? ReminderLeadDays, int? SnoozedUntil, int? ClosedDate,
        int? ClosedReason, string? PhotoPath, long UpdatedAtMs, bool IsDeleted)
    {
        public static OldItem Read(SqliteDataReader r) => new(
            Text(r, "Id")!, Text(r, "HomeId"), Text(r, "Name") ?? "", Text(r, "CategoryId") ?? "other", Int(r, "Quantity") ?? 1,
            Text(r, "AddedBy"), Text(r, "Barcode"), Int(r, "AddedDate") ?? 0,
            Int(r, "PrintedExpiry"), Int(r, "ManufactureDate"), Int(r, "BestBeforeAmount"), Int(r, "BestBeforeUnit"),
            Int(r, "ShelfLifeAmount"), Int(r, "ShelfLifeUnit"), Int(r, "OpenedDate"), Int(r, "AfterOpeningAmount"), Int(r, "AfterOpeningUnit"),
            Int(r, "ReminderLeadDays"), Int(r, "SnoozedUntil"), Int(r, "ClosedDate"), Int(r, "ClosedReason"), Text(r, "PhotoPath"),
            Long(r, "UpdatedAtMs") ?? 0, Bool(r, "IsDeleted"));

        public TrackedItem ToItem(string groupId, string? photoId, long photoSize) => new()
        {
            Id = Id,
            FamilyId = groupId,
            Name = string.IsNullOrWhiteSpace(Name) ? "Item" : Name.Trim()[..Math.Min(Name.Trim().Length, ItemService.MaxNameLength)],
            CategoryId = CategoryId,
            Quantity = Math.Max(1, Quantity),
            AddedBy = AddedBy,
            Barcode = Barcode,
            AddedDate = DateOnly.FromDayNumber(AddedDate),
            PrintedExpiry = Day(PrintedExpiry),
            ManufactureDate = Day(ManufactureDate),
            BestBeforeFromManufacture = Duration(BestBeforeAmount, BestBeforeUnit),
            ShelfLifeFromAdded = Duration(ShelfLifeAmount, ShelfLifeUnit),
            OpenedDate = Day(OpenedDate),
            AfterOpening = Duration(AfterOpeningAmount, AfterOpeningUnit),
            ReminderLeadDays = ReminderLeadDays,
            SnoozedUntil = Day(SnoozedUntil),
            ClosedDate = Day(ClosedDate),
            ClosedReason = ClosedReason is { } c && Enum.IsDefined((Core.Items.ClosedReason)c) ? (Core.Items.ClosedReason)c : null,
            PhotoId = photoId,
            PhotoSize = photoId is null ? 0 : photoSize,
            Version = VersionOf(UpdatedAtMs),
            UpdatedAt = DateTimeOffset.FromUnixTimeMilliseconds(UpdatedAtMs),
            IsDeleted = IsDeleted,
        };
    }

    internal sealed record OldMedicine(
        string Id, string? HomeId, string Person, string Name, string? ScheduleJson, string? DoseAmount, string? Unit, string? Stock,
        int RefillWarnDays, int StartDate, int? EndDate, long? FirstDoseFromTicks, string? Notes, string? AddedBy, long UpdatedAtMs, bool IsDeleted)
    {
        public static OldMedicine Read(SqliteDataReader r) => new(
            Text(r, "Id")!, Text(r, "HomeId"), Text(r, "Person") ?? "", Text(r, "Name") ?? "", Text(r, "ScheduleJson"), Text(r, "DoseAmount"),
            Text(r, "Unit"), Text(r, "Stock"), Int(r, "RefillWarnDays") ?? 5, Int(r, "StartDate") ?? 0, Int(r, "EndDate"),
            Long(r, "FirstDoseFromTicks"), Text(r, "Notes"), Text(r, "AddedBy"), Long(r, "UpdatedAtMs") ?? 0, Bool(r, "IsDeleted"));

        /// <summary>Null when the row can't be read (a damaged schedule): it's skipped rather than guessed.</summary>
        public Medicine? ToMedicine(string groupId)
        {
            DoseSchedule? schedule;
            try
            {
                schedule = ScheduleJson is null ? null : JsonSerializer.Deserialize<DoseSchedule>(ScheduleJson, UseItBeforeImport.ScheduleJson);
            }
            catch (JsonException)
            {
                schedule = null;
            }

            if (schedule is null || string.IsNullOrWhiteSpace(Name) || string.IsNullOrWhiteSpace(Person))
            {
                return null;
            }

            return new Medicine
            {
                Id = Id,
                FamilyId = groupId,
                Person = Person.Trim(),
                Name = Name.Trim(),
                Schedule = schedule,
                DoseAmount = decimal.TryParse(DoseAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var amount) && amount > 0 ? amount : 1,
                Unit = string.IsNullOrWhiteSpace(Unit) ? "tablet" : Unit,
                Stock = decimal.TryParse(Stock, NumberStyles.Number, CultureInfo.InvariantCulture, out var stock) ? stock : null,
                RefillWarnDays = RefillWarnDays,
                ReminderMemberId = null, // Use It Before named a phone by its old id; the dose reminders stay hidden for now
                StartDate = DateOnly.FromDayNumber(StartDate),
                EndDate = Day(EndDate),
                FirstDoseFrom = FirstDoseFromTicks is { } t ? new DateTime(t, DateTimeKind.Unspecified) : null,
                Notes = Notes,
                AddedBy = AddedBy,
                Version = VersionOf(UpdatedAtMs),
                UpdatedAt = DateTimeOffset.FromUnixTimeMilliseconds(UpdatedAtMs),
                IsDeleted = IsDeleted,
            };
        }
    }

    internal sealed record OldDose(string MedicineId, long ScheduledAtTicks, int Status, long RecordedAtMs, string? By, long? LaterUntilTicks)
    {
        public static OldDose Read(SqliteDataReader r) => new(
            Text(r, "MedicineId") ?? "", Long(r, "ScheduledAtTicks") ?? 0, Int(r, "Status") ?? 0, Long(r, "RecordedAtMs") ?? 0, Text(r, "By"), Long(r, "LaterUntilTicks"));

        public DoseEvent ToDose(string groupId)
        {
            var at = new DateTime(ScheduledAtTicks, DateTimeKind.Unspecified);
            return new DoseEvent(
                DoseEvent.IdFor(MedicineId, at),
                MedicineId,
                groupId,
                at,
                Enum.IsDefined((DoseStatus)Status) ? (DoseStatus)Status : DoseStatus.Missed,
                DateTimeOffset.FromUnixTimeMilliseconds(RecordedAtMs),
                By,
                LaterUntilTicks is { } t ? new DateTime(t, DateTimeKind.Unspecified) : null)
            {
                Version = VersionOf(RecordedAtMs),
                UpdatedAt = DateTimeOffset.FromUnixTimeMilliseconds(RecordedAtMs),
            };
        }
    }
}
