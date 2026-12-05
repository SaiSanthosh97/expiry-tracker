using HomeTracker.Platform.Core.Vault;

namespace HomeTracker.Platform.Core.Medicines;

public interface IMedicineRepository
{
    /// <summary>The medicine, including a deleted one (sync compares versions), or null.</summary>
    Task<Medicine?> GetAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>A group's medicines, or every group's when <paramref name="familyId"/> is null (reminders).</summary>
    Task<IReadOnlyList<Medicine>> MedicinesAsync(string? familyId, bool includeDeleted = false, CancellationToken cancellationToken = default);

    /// <summary>Insert or replace.</summary>
    Task SaveAsync(Medicine medicine, CancellationToken cancellationToken = default);

    Task<DoseEvent?> GetDoseAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>Dose records due on or after <paramref name="from"/>, of one group or of every group.</summary>
    Task<IReadOnlyList<DoseEvent>> DosesAsync(string? familyId, DateTime from, CancellationToken cancellationToken = default);

    /// <summary>Insert or replace (one record per dose).</summary>
    Task SaveDoseAsync(DoseEvent dose, CancellationToken cancellationToken = default);
}

public sealed class MedicineRuleException(string message) : Exception(message);

/// <summary>
/// Medicines and their doses: adding, marking doses, stock. Every change is stamped and announced as a
/// <see cref="VaultChange"/>, so the group sees it and the reminders are set again.
/// </summary>
public sealed class MedicineService(VaultSession session, IMedicineRepository repo, VaultEvents events)
{
    public const int MaxNameLength = 100;
    public const int MaxPersonLength = 40;
    public const int MaxNotesLength = 500;

    /// <summary>Local time (dose times are wall-clock times).</summary>
    public DateTime Now => session.Now.ToLocalTime().DateTime;

    public Task<IReadOnlyList<Medicine>> MedicinesAsync(string familyId, CancellationToken ct = default) =>
        repo.MedicinesAsync(familyId, includeDeleted: false, ct);

    public async Task<Medicine?> GetAsync(string id, CancellationToken ct = default) =>
        await repo.GetAsync(id, ct) is { IsDeleted: false } medicine ? medicine : null;

    /// <summary>Today's doses of a group's medicines, in time order.</summary>
    public async Task<IReadOnlyList<DoseSlot>> TodayAsync(string familyId, CancellationToken ct = default) =>
        DoseRules.Today(await MedicinesAsync(familyId, ct), await repo.DosesAsync(familyId, Now.Date.AddDays(-3), ct), Now);

    /// <summary>Medicines that ring on this phone, in every group: set to this phone, or to no phone in particular.</summary>
    public async Task<IReadOnlyList<Medicine>> MineAsync(CancellationToken ct = default) =>
        (await repo.MedicinesAsync(null, includeDeleted: false, ct))
            .Where(m => m.ReminderMemberId is null || m.ReminderMemberId == session.MemberIdIn(m.FamilyId))
            .ToList();

    /// <summary>Dose records from the last few days, every group (enough for "today" and late-night doses).</summary>
    public Task<IReadOnlyList<DoseEvent>> RecentDosesAsync(CancellationToken ct = default) =>
        repo.DosesAsync(null, Now.Date.AddDays(-3), ct);

    public async Task<Medicine> SaveAsync(Medicine medicine, CancellationToken ct = default)
    {
        var name = (medicine.Name ?? "").Trim();
        var person = (medicine.Person ?? "").Trim();
        if (name.Length == 0 || person.Length == 0)
        {
            throw new MedicineRuleException("Give the medicine a name and say who takes it.");
        }

        if (medicine.Schedule.Kind != ScheduleKind.AsNeeded && medicine.Schedule.Times.Count == 0)
        {
            throw new MedicineRuleException("Add at least one time to take it.");
        }

        if (await repo.GetAsync(medicine.Id, ct) is { } existing && existing.FamilyId != medicine.FamilyId)
        {
            throw new MedicineRuleException("That medicine belongs to another group.");
        }

        var clean = medicine with
        {
            Name = Cut(name, MaxNameLength),
            Person = Cut(person, MaxPersonLength),
            Notes = medicine.Notes is { } notes ? Cut(notes.Trim(), MaxNotesLength) : null,
            AddedBy = string.IsNullOrEmpty(medicine.AddedBy) ? session.DisplayName : medicine.AddedBy,
        };
        await StoreAsync(clean, ct);
        return clean;
    }

    public async Task DeleteAsync(string id, CancellationToken ct = default)
    {
        if (await GetAsync(id, ct) is { } medicine)
        {
            await StoreAsync(medicine with { IsDeleted = true }, ct);
        }
    }

    /// <summary>Adds bought tablets to the stock.</summary>
    public async Task AddStockAsync(string id, decimal amount, CancellationToken ct = default)
    {
        if (await GetAsync(id, ct) is { } medicine && amount > 0)
        {
            await StoreAsync(medicine with { Stock = (medicine.Stock ?? 0) + amount }, ct);
        }
    }

    /// <summary>
    /// Records Taken / Skipped / Missed / Later for one dose. Taking a dose lowers the stock once (marking the same
    /// dose taken twice doesn't count twice).
    /// </summary>
    public async Task<DoseEvent> RecordAsync(Medicine medicine, DateTime scheduledAt, DoseStatus status, DateTime? laterUntil = null, CancellationToken ct = default)
    {
        var id = DoseEvent.IdFor(medicine.Id, scheduledAt);
        var previous = await repo.GetDoseAsync(id, ct);
        var dose = new DoseEvent(id, medicine.Id, medicine.FamilyId, scheduledAt, status, session.Now, session.DisplayName, laterUntil);
        session.Stamp(dose);
        await repo.SaveDoseAsync(dose, ct);
        await events.PublishAsync(new VaultChange(dose.FamilyId, Vault.RecordTypes.Dose, dose.Id), ct);

        if (status == DoseStatus.Taken && previous?.Status != DoseStatus.Taken
            && await GetAsync(medicine.Id, ct) is { Stock: not null } current)
        {
            await StoreAsync(DoseStock.AfterTaken(current), ct);
        }

        return dose;
    }

    /// <summary>A when-needed medicine taken now.</summary>
    public Task<DoseEvent> TakeNowAsync(Medicine medicine, CancellationToken ct = default)
    {
        var now = Now;
        return RecordAsync(medicine, new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0), DoseStatus.Taken, ct: ct);
    }

    private async Task StoreAsync(Medicine medicine, CancellationToken ct)
    {
        session.Stamp(medicine);
        await repo.SaveAsync(medicine, ct);
        await events.PublishAsync(new VaultChange(medicine.FamilyId, Vault.RecordTypes.Medicine, medicine.Id), ct);
    }

    private static string Cut(string text, int max) => text.Length > max ? text[..max].TrimEnd() : text;
}
