using Microsoft.Data.Sqlite;

namespace HomeTracker.Platform.Migration.UseItBefore.Tests;

/// <summary>
/// A Use It Before app folder as its last release leaves it: <c>items.db3</c> with sqlite-net's tables and columns
/// (names and types as sqlite-net writes them) and a <c>photos</c> folder. Each phone of a home has its own copy.
/// </summary>
internal sealed class OldUseItBefore : IDisposable
{
    public OldUseItBefore()
    {
        Directory.CreateDirectory(Folder);
        Run("""
            CREATE TABLE "Homes" ("Id" varchar primary key not null, "Name" varchar, "KeyBase64" varchar, "Topic" varchar, "RelayUrl" varchar, "CreatedAtMs" bigint);
            CREATE TABLE "Devices" ("Key" varchar primary key not null, "HomeId" varchar, "DeviceId" varchar, "Name" varchar, "LastSeenMs" bigint, "SilentAlertSentMs" bigint);
            CREATE TABLE "Items" ("Id" varchar primary key not null, "HomeId" varchar, "Name" varchar, "CategoryId" varchar, "Quantity" integer, "AddedBy" varchar,
              "Barcode" varchar, "AddedDate" integer, "PrintedExpiry" integer, "ManufactureDate" integer, "BestBeforeAmount" integer, "BestBeforeUnit" integer,
              "ShelfLifeAmount" integer, "ShelfLifeUnit" integer, "OpenedDate" integer, "AfterOpeningAmount" integer, "AfterOpeningUnit" integer,
              "ReminderLeadDays" integer, "SnoozedUntil" integer, "ClosedDate" integer, "ClosedReason" integer, "PhotoPath" varchar, "UpdatedAtMs" bigint, "IsDeleted" integer);
            CREATE TABLE "Medicines" ("Id" varchar primary key not null, "HomeId" varchar, "Person" varchar, "Name" varchar, "ScheduleJson" varchar, "DoseAmount" varchar,
              "Unit" varchar, "Stock" varchar, "RefillWarnDays" integer, "ReminderDeviceId" varchar, "StartDate" integer, "EndDate" integer, "FirstDoseFromTicks" bigint,
              "Notes" varchar, "AddedBy" varchar, "UpdatedAtMs" bigint, "IsDeleted" integer);
            CREATE TABLE "Doses" ("Id" varchar primary key not null, "MedicineId" varchar, "HomeId" varchar, "ScheduledAtTicks" bigint, "Status" integer,
              "RecordedAtMs" bigint, "By" varchar, "LaterUntilTicks" bigint);
            """);
    }

    public string Folder { get; } = Path.Combine(Path.GetTempPath(), "uib-old-" + Guid.NewGuid().ToString("N"));

    public string DatabasePath => Path.Combine(Folder, "items.db3");

    public string PhotosFolder => Path.Combine(Folder, "photos");

    public void Home(string id, string name, byte[]? key) =>
        Run("INSERT INTO Homes VALUES ($id, $name, $key, $topic, 'https://ntfy.sh/', 1767225600000)",
            ("$id", id), ("$name", name), ("$key", key is null ? null : Convert.ToBase64String(key)), ("$topic", key is null ? null : "htabcdefghijklmnopqrstuvwxyz"));

    public void Item(string id, string? homeId, string name, DateOnly expiry, long updatedAtMs, string? photo = null, byte[]? photoBytes = null)
    {
        Run(
            "INSERT INTO Items (Id, HomeId, Name, CategoryId, Quantity, AddedBy, AddedDate, PrintedExpiry, PhotoPath, UpdatedAtMs, IsDeleted) VALUES ($id, $home, $name, 'packaged-food', 1, 'Asha', $added, $expiry, $photo, $at, 0)",
            ("$id", id), ("$home", homeId), ("$name", name), ("$added", expiry.AddDays(-30).DayNumber), ("$expiry", expiry.DayNumber), ("$photo", photo), ("$at", updatedAtMs));
        if (photo is not null && photoBytes is not null)
        {
            Directory.CreateDirectory(PhotosFolder);
            File.WriteAllBytes(Path.Combine(PhotosFolder, photo), photoBytes);
        }
    }

    /// <summary>As Use It Before wrote it: enums as numbers, times as "HH:mm:ss".</summary>
    public void Medicine(string id, string homeId, long updatedAtMs) =>
        Run(
            """
            INSERT INTO Medicines (Id, HomeId, Person, Name, ScheduleJson, DoseAmount, Unit, Stock, RefillWarnDays, ReminderDeviceId, StartDate, UpdatedAtMs, IsDeleted)
            VALUES ($id, $home, 'Appa', 'Amlodipine 5 mg', '{"kind":0,"times":["09:00:00","21:00:00"],"intervalDays":1,"days":null}', '1', 'tablet', '20', 5, 'olddevice', $start, $at, 0)
            """,
            ("$id", id), ("$home", homeId), ("$start", new DateOnly(2026, 11, 1).DayNumber), ("$at", updatedAtMs));

    public void Dose(string medicineId, string homeId, DateTime at, int status, long recordedAtMs) =>
        Run(
            "INSERT INTO Doses VALUES ($id, $med, $home, $ticks, $status, $rec, 'Ravi', NULL)",
            ("$id", medicineId + "@" + at.ToString("yyyyMMddHHmm", System.Globalization.CultureInfo.InvariantCulture)), ("$med", medicineId), ("$home", homeId),
            ("$ticks", at.Ticks), ("$status", status), ("$rec", recordedAtMs));

    private void Run(string sql, params (string Name, object? Value)[] parameters)
    {
        using var connection = new SqliteConnection($"Data Source={DatabasePath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Folder, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
