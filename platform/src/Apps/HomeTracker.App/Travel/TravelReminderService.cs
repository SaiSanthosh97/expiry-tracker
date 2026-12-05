using HomeTracker.App.Services;
using HomeTracker.Platform.Core.Reminders;
using HomeTracker.Platform.Device.Reminders;

namespace HomeTracker.App.Travel;

/// <summary>
/// Travel reminders (from Travel Vault): re-plans every reminder from the open data and hands the plan to Android
/// through the shared planned reminders. Runs after local changes, after sync, and in the background job.
/// </summary>
public sealed class TravelReminderService(VaultHost host, AppSettings settings)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task ReplanAsync()
    {
        if (!host.IsOpen)
        {
            return;
        }

        await _gate.WaitAsync();
        try
        {
            var s = host.Services;
            var options = ReminderSettings.Default with { AllFamilyTravel = settings.AllTravelReminders };
            var all = new List<ScheduledReminder>();
            foreach (var family in await s.Families.ListAsync())
            {
                if (!family.Uses(HomeTracker.Platform.Core.Families.GroupSections.Travel) || await s.Sync.IsRemovedAsync(family.Id))
                {
                    continue;
                }

                var plan = ReminderPlanner.Plan(
                    await s.Documents.ListAsync(family.Id),
                    await s.Travelers.MapAsync(family.Id),
                    s.Session.MemberIdIn(family.Id),
                    options,
                    s.Session.Now,
                    TimeZoneInfo.Local);
                all.AddRange(plan.Select(r => new ScheduledReminder(r.Key, r.FireAtUtc, r.Title, r.Body, r.DocumentId)));
            }

            PlannedReminders.ScheduleAll(all);
        }
        finally
        {
            _gate.Release();
        }
    }
}
