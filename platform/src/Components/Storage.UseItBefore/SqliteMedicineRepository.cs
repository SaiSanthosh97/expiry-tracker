using System.Globalization;
using HomeTracker.Platform.Core.Medicines;
using HomeTracker.Platform.Storage.Sqlite;
using static HomeTracker.Platform.Storage.Sqlite.SqlHelpers;

namespace HomeTracker.Platform.Storage.UseItBefore;

public sealed class SqliteMedicineRepository(VaultDatabase db) : IMedicineRepository
{
    public Task<Medicine?> GetAsync(string id, CancellationToken cancellationToken = default) =>
        db.UseAsync(c => c.Query("SELECT json FROM medicines WHERE id = $id", r => FromJson<Medicine>(r.GetString(0)), ("$id", id)).FirstOrDefault(), cancellationToken);

    public Task<IReadOnlyList<Medicine>> MedicinesAsync(string? familyId, bool includeDeleted = false, CancellationToken cancellationToken = default) =>
        db.UseAsync<IReadOnlyList<Medicine>>(
            c => c.Query(
                $"SELECT json FROM medicines WHERE ($f IS NULL OR family_id = $f){(includeDeleted ? "" : " AND is_deleted = 0")}",
                r => FromJson<Medicine>(r.GetString(0)),
                ("$f", familyId))
                .OrderBy(m => m.Person, StringComparer.CurrentCultureIgnoreCase).ThenBy(m => m.Name, StringComparer.CurrentCultureIgnoreCase).ToList(),
            cancellationToken);

    public Task SaveAsync(Medicine m, CancellationToken cancellationToken = default) =>
        db.UseAsync(c => c.Run(
            """
            INSERT INTO medicines (id, family_id, version, is_deleted, json) VALUES ($id, $f, $v, $del, $json)
            ON CONFLICT (id) DO UPDATE SET version = $v, is_deleted = $del, json = $json
            """,
            null,
            ("$id", m.Id), ("$f", m.FamilyId), ("$v", m.Version.ToString()), ("$del", Bool(m.IsDeleted)), ("$json", ToJson(m))), cancellationToken);

    public Task<DoseEvent?> GetDoseAsync(string id, CancellationToken cancellationToken = default) =>
        db.UseAsync(c => c.Query("SELECT json FROM doses WHERE id = $id", r => FromJson<DoseEvent>(r.GetString(0)), ("$id", id)).FirstOrDefault(), cancellationToken);

    public Task<IReadOnlyList<DoseEvent>> DosesAsync(string? familyId, DateTime from, CancellationToken cancellationToken = default) =>
        db.UseAsync<IReadOnlyList<DoseEvent>>(
            c => c.Query(
                "SELECT json FROM doses WHERE scheduled_at >= $from AND ($f IS NULL OR family_id = $f) ORDER BY scheduled_at",
                r => FromJson<DoseEvent>(r.GetString(0)),
                ("$from", Local(from)), ("$f", familyId)),
            cancellationToken);

    public Task SaveDoseAsync(DoseEvent d, CancellationToken cancellationToken = default) =>
        db.UseAsync(c => c.Run(
            """
            INSERT INTO doses (id, family_id, medicine_id, scheduled_at, version, json) VALUES ($id, $f, $m, $at, $v, $json)
            ON CONFLICT (id) DO UPDATE SET version = $v, json = $json
            """,
            null,
            ("$id", d.Id), ("$f", d.FamilyId), ("$m", d.MedicineId), ("$at", Local(d.ScheduledAt)), ("$v", d.Version.ToString()), ("$json", ToJson(d))), cancellationToken);

    /// <summary>Dose times are wall-clock times: stored as sortable local text, never converted.</summary>
    private static string Local(DateTime at) => at.ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture);
}
