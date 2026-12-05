using System.Text.Json;
using HomeTracker.Platform.Core.Common;
using HomeTracker.Platform.Core.Vault;

namespace HomeTracker.Platform.Core.Medicines;

/// <summary>Sync handlers for medicines and dose records: last writer wins, and nothing points into another group.</summary>
public static class MedicineSync
{
    public static IEnumerable<ISyncedRecords> Handlers(IMedicineRepository repo) => [new Medicines(repo), new Doses(repo)];

    private static T? Read<T>(string json)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonDefaults.Options);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static string Write<T>(T value) => JsonSerializer.Serialize(value, JsonDefaults.Options);

    private sealed class Medicines(IMedicineRepository repo) : ISyncedRecords
    {
        public string Type => RecordTypes.Medicine;

        public async Task<SyncedRecord?> LoadAsync(string id, CancellationToken ct = default) =>
            await repo.GetAsync(id, ct) is { } m ? new SyncedRecord(m.FamilyId, Write(m), m.Version) : null;

        public async Task<bool> ApplyAsync(string familyId, string id, string payload, CancellationToken ct = default)
        {
            if (Read<Medicine>(payload) is not { } incoming || incoming.Id != id || incoming.FamilyId != familyId || !IsSane(incoming))
            {
                return false;
            }

            var local = await repo.GetAsync(id, ct);
            if (local is not null && (local.FamilyId != familyId || !Versioning.Wins(incoming, local)))
            {
                return false;
            }

            await repo.SaveAsync(incoming, ct);
            return true;
        }

        private static bool IsSane(Medicine m) =>
            m.Name is { Length: > 0 and <= MedicineService.MaxNameLength }
            && m.Person is { Length: > 0 and <= MedicineService.MaxPersonLength }
            && m.Notes is null or { Length: <= MedicineService.MaxNotesLength }
            && m.Unit is { Length: > 0 and <= 20 }
            && m.Schedule is { Times.Count: <= 24, IntervalDays: >= 1 and <= 366 }
            && m.Schedule.Days is null or { Count: <= 7 }
            && m.DoseAmount is > 0 and < 1000
            && m.Stock is null or (>= 0 and < 100000)
            && m.RefillWarnDays is >= 0 and <= 365;
    }

    private sealed class Doses(IMedicineRepository repo) : ISyncedRecords
    {
        public string Type => RecordTypes.Dose;

        public async Task<SyncedRecord?> LoadAsync(string id, CancellationToken ct = default) =>
            await repo.GetDoseAsync(id, ct) is { } d ? new SyncedRecord(d.FamilyId, Write(d), d.Version) : null;

        public async Task<bool> ApplyAsync(string familyId, string id, string payload, CancellationToken ct = default)
        {
            // The id is made from the medicine and the dose time, so a record can't overwrite another dose.
            if (Read<DoseEvent>(payload) is not { } incoming || incoming.Id != id || incoming.FamilyId != familyId
                || id != DoseEvent.IdFor(incoming.MedicineId, incoming.ScheduledAt)
                || !Enum.IsDefined(incoming.Status) || incoming.By is { Length: > 80 })
            {
                return false;
            }

            // The medicine may not have arrived yet; if it has, it must be in the same group.
            if (await repo.GetAsync(incoming.MedicineId, ct) is { } medicine && medicine.FamilyId != familyId)
            {
                return false;
            }

            var local = await repo.GetDoseAsync(id, ct);
            if (local is not null && (local.FamilyId != familyId || !Versioning.Wins(incoming, local)))
            {
                return false;
            }

            await repo.SaveDoseAsync(incoming, ct);
            return true;
        }
    }
}
