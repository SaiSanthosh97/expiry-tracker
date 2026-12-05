using System.Text.Json;
using HomeTracker.Platform.Core.Security;
using HomeTracker.Platform.Core.Sync;
using HomeTracker.Platform.Lists.Sync.Tests;
using Fl = FamilyLists;
using ListsPhone = HomeTracker.Platform.Lists.Sync.Tests.Phone;
using Pl = HomeTracker.Platform;

namespace HomeTracker.Platform.Interop.Tests;

/// <summary>Family Lists' relay interface over the shared in-memory relay.</summary>
internal sealed class FlRelay(InMemoryRelay relay) : Fl.Core.Relay.IRelay, Fl.Core.Relay.IRelayFactory
{
    public Fl.Core.Relay.IRelay For(string serverUrl) => this;

    public Task<string> PublishAsync(string topic, string text, CancellationToken cancellationToken = default) => relay.PublishAsync(topic, text, cancellationToken);

    public Task<string> PublishFileAsync(string topic, byte[] file, string text, CancellationToken cancellationToken = default) =>
        relay.PublishFileAsync(topic, file, text, cancellationToken);

    public async Task<IReadOnlyList<Fl.Core.Relay.RelayMessage>> FetchAsync(string topic, string? since, CancellationToken cancellationToken = default) =>
        (await relay.FetchAsync(topic, since, cancellationToken)).Select(m => new Fl.Core.Relay.RelayMessage(m.Id, m.Time, m.Text, m.AttachmentUrl)).ToList();

    public Task<byte[]> DownloadAsync(Uri attachmentUrl, CancellationToken cancellationToken = default) => relay.DownloadAsync(attachmentUrl, cancellationToken);
}

/// <summary>
/// A Family Lists family where one phone moves to this app while the other still runs Family Lists (the real code).
/// Family Lists' dialect is this app's own, so only the identity and the records have to come across.
/// </summary>
public sealed class FamilyListsInteropTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 11, 22, 9, 0, 0, TimeSpan.Zero);
    private readonly Pl.Core.Common.ManualClock _clock = new(Start);
    private readonly Fl.Core.Common.ManualClock _flClock = new(Start);
    private readonly InMemoryRelay _relay;
    private readonly FlRelay _flRelay;
    private readonly List<IDisposable> _phones = [];

    public FamilyListsInteropTests()
    {
        _relay = new InMemoryRelay(_clock);
        _flRelay = new FlRelay(_relay);
    }

    private static async Task Rounds(FlPhone old, ListsPhone moved)
    {
        for (var i = 0; i < 3; i++)
        {
            await old.SyncAsync();
            await moved.SyncAsync();
        }
    }

    [Fact]
    public async Task A_moved_phone_keeps_its_lists_and_keeps_syncing_with_family_lists_both_ways()
    {
        var asha = Track(new FlPhone("Asha", _flClock, _flRelay));
        var raviBefore = Track(new FlPhone("Ravi", _flClock, _flRelay));
        var group = await asha.Sync.CreateFamilyAsync("Our home");
        await asha.SyncAsync();
        var qr = Fl.Core.Families.InviteCodec.Encode(await asha.Sync.CreateInPersonInviteAsync(group.Id));
        await raviBefore.Sync.JoinInPersonAsync((Fl.Core.Families.InPersonInvite)Fl.Core.Families.InviteCodec.Decode(qr, _flClock.UtcNow)!);
        var list = await asha.Lists.CreateListAsync(group.Id, "Groceries", Fl.Core.Lists.ListKind.Monthly);
        var month = await asha.Lists.StartMonthAsync(list.Id, "2026-11");
        await asha.Lists.AddItemAsync(list.Id, month.Id, "Milk");
        for (var i = 0; i < 4; i++)
        {
            await asha.SyncAsync();
            await raviBefore.SyncAsync();
        }

        // Ravi's phone moves to this app.
        var ravi = Track(new ListsPhone("Ravi (new app)", _clock, _relay));
        await MoveAsync(raviBefore, ravi, group.Id);
        Assert.Equal(["Milk"], await ravi.NamesAsync(list.Id, "2026-11"));

        // Family Lists → moved phone, and back.
        await asha.Lists.AddItemAsync(list.Id, month.Id, "Bananas");
        await Rounds(asha, ravi);
        Assert.Equal(["Milk", "Bananas"], await ravi.NamesAsync(list.Id, "2026-11"));

        var onRavi = (await ravi.Lists.MonthAsync(list.Id, "2026-11"))!;
        await ravi.Lists.AddItemAsync(list.Id, onRavi.Id, "Basmati rice 5kg");
        await Rounds(asha, ravi);
        Assert.Equal(["Milk", "Bananas", "Basmati rice 5kg"], await asha.NamesAsync(list.Id, "2026-11"));
        Assert.Equal(2, (await asha.Families.GetAsync(group.Id))!.ActiveMembers.Count()); // still Ravi: nobody joined again
        Assert.Empty(asha.Failures.Concat(ravi.Failures));
    }

    /// <summary>What the hand-over does for a Family Lists phone (the app's own dialect; its identity carries over).</summary>
    private static async Task MoveAsync(FlPhone from, ListsPhone to, string familyId)
    {
        var keys = new Dictionary<int, byte[]>();
        foreach (var (epoch, wrapped) in await from.Families.GetAllKeysAsync(familyId))
        {
            keys[epoch] = from.Session.KeyRing.Unprotect(wrapped, $"family/{familyId}/{epoch}")!;
        }

        var (signing, agreement) = from.Session.DeviceKeys.ExportPrivate();
        var seq = long.Parse(await new Fl.Storage.Sqlite.SqliteSettings(from.Database).GetAsync($"family.{familyId}.seq") ?? "0", System.Globalization.CultureInfo.InvariantCulture);
        var changes = (await new Fl.Storage.Sqlite.SqliteSyncStore(from.Database).ListChangesAsync(familyId)).Select(Convert<Pl.Core.Sync.SignedChange>).ToList();
        await to.Sync.ImportGroupAsync(new GroupImport(
            Convert<Pl.Core.Families.Family>((await from.Families.GetAsync(familyId))!),
            keys,
            SyncDialect.FamilyLists,
            new GroupIdentity(from.Session.MemberId, from.Session.DisplayName, signing, agreement),
            seq,
            changes));

        // The records: every list, month and item, through the same checks sync uses.
        var handlers = Pl.Core.Lists.ListSync.Handlers(to.ListRepo).ToDictionary(h => h.Type);
        foreach (var list in await from.ListRepo.ListsAsync(familyId))
        {
            await handlers["lst"].ApplyAsync(familyId, list.Id, FlJson(list));
            foreach (var month in await from.ListRepo.MonthsAsync(list.Id))
            {
                await handlers["mon"].ApplyAsync(familyId, month.Id, FlJson(month));
            }

            foreach (var item in await from.ListRepo.AllItemsAsync(list.Id))
            {
                await handlers["itm"].ApplyAsync(familyId, item.Id, FlJson(item));
            }
        }
    }

    private T Track<T>(T phone)
        where T : IDisposable
    {
        _phones.Add(phone);
        return phone;
    }

    private static string FlJson<T>(T value) => JsonSerializer.Serialize(value, Fl.Core.Common.JsonDefaults.Options);

    private static T Convert<T>(object value) =>
        JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, value.GetType(), Fl.Core.Common.JsonDefaults.Options), Pl.Core.Common.JsonDefaults.Options)!;

    public void Dispose()
    {
        foreach (var phone in _phones)
        {
            phone.Dispose();
        }
    }
}
