using System.Text.Json;
using HomeTracker.Platform.Core.Common;
using HomeTracker.Platform.Core.Families;
using HomeTracker.Platform.Core.Relay;
using HomeTracker.Platform.Core.Security;
using HomeTracker.Platform.Core.Vault;

namespace HomeTracker.Platform.Core.Sync;

public sealed record SyncReport(int Received, int Sent, IReadOnlyList<string> Errors)
{
    public static readonly SyncReport Empty = new(0, 0, []);
}

/// <summary>
/// Serverless group sync (from Family Lists, with Travel Vault's file transfer). Every phone keeps all of its groups'
/// data; changes travel as signed, encrypted messages through a relay (ntfy). One cycle per group: fetch → verify →
/// apply → answer state and file requests → ask for a resend after being away → ask for missing files → flush the
/// outbox → check in. It is also the outbox writer: it listens to local changes, signs them and queues them.
/// <para>
/// Sync knows nothing about lists, food or tickets: each record kind is an <see cref="ISyncedRecords"/> and each
/// section's files an <see cref="ISyncedFiles"/>, registered here. Groups are "families" in this code.
/// </para>
/// </summary>
public sealed partial class FamilySync : IVaultChangeHandler
{
    internal const string FamilyType = RecordTypes.Family;

    private readonly VaultSession _session;
    private readonly IFamilyRepository _families;
    private readonly Dictionary<string, ISyncedRecords> _records;
    private readonly ISyncStore _store;
    private readonly SyncSettings _settings;
    private readonly IRelayFactory _relays;
    private readonly VaultEvents _events;
    private readonly SyncOptions _options;
    private readonly IReadOnlyList<ISyncedFiles> _files;
    private readonly string? _incomingFolder;
    private readonly SemaphoreSlim _cycleGate = new(1, 1);
    private readonly SemaphoreSlim _seqGate = new(1, 1);

    /// <param name="files">Each section's files (ticket PDFs, photos); none for sections without files.</param>
    /// <param name="incomingFolder">Where file chunks wait until every piece has arrived; required with <paramref name="files"/>.</param>
    public FamilySync(
        VaultSession session,
        IFamilyRepository families,
        IEnumerable<ISyncedRecords> records,
        ISyncStore store,
        ISettingsStore settings,
        IRelayFactory relays,
        VaultEvents events,
        SyncOptions? options = null,
        IEnumerable<ISyncedFiles>? files = null,
        string? incomingFolder = null)
    {
        _files = [.. files ?? []];
        _incomingFolder = _files.Count == 0 || incomingFolder is not null
            ? incomingFolder
            : throw new ArgumentException("Syncing files needs a folder for incoming pieces.", nameof(incomingFolder));
        _session = session;
        _families = families;
        _records = records.ToDictionary(r => r.Type, StringComparer.Ordinal);
        _store = store;
        _settings = new SyncSettings(settings);
        _relays = relays;
        _events = events;
        _options = options ?? new SyncOptions();
    }

    /// <summary>Things worth telling the user ("Asha joined", "You were removed from …").</summary>
    public event Action<string, string>? Notice;

    /// <summary>A sync step failed (network etc.); the cycle continues and retries later.</summary>
    public event Action<Exception>? Failed;

    /// <summary>A group's data is being deleted from this phone (left or removed): delete its records too.</summary>
    public Func<string, CancellationToken, Task>? DeleteGroupRecords { get; set; }

    // ------------------------------------------------------------------ cycle

    /// <summary>
    /// Syncs every group; with <paramref name="askForMissingFilesNow"/> (the person pulled to refresh) files this phone
    /// is missing are asked for straight away, instead of at most every <see cref="SyncOptions.FileRequestEvery"/>.
    /// </summary>
    public async Task<SyncReport> SyncAllAsync(bool askForMissingFilesNow, CancellationToken cancellationToken = default)
    {
        _askForFilesNow = askForMissingFilesNow;
        try
        {
            return await SyncAllAsync(cancellationToken);
        }
        finally
        {
            _askForFilesNow = false;
        }
    }

    private volatile bool _askForFilesNow;

    /// <summary>Syncs every group on this phone, then checks joins this phone requested.</summary>
    public async Task<SyncReport> SyncAllAsync(CancellationToken cancellationToken = default)
    {
        var received = 0;
        var sent = 0;
        var errors = new List<string>();
        foreach (var family in await _families.ListAsync(cancellationToken))
        {
            var report = await SyncFamilyAsync(family.Id, cancellationToken);
            received += report.Received;
            sent += report.Sent;
            errors.AddRange(report.Errors);
        }

        try
        {
            received += await CheckOutgoingJoinsAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            errors.Add(ex.Message);
            Failed?.Invoke(ex);
        }

        return new SyncReport(received, sent, errors);
    }

    public async Task<SyncReport> SyncFamilyAsync(string familyId, CancellationToken cancellationToken = default)
    {
        await _cycleGate.WaitAsync(cancellationToken);
        try
        {
            var family = await _families.GetAsync(familyId, cancellationToken);
            if (family is null || await IsRemovedAsync(familyId, cancellationToken))
            {
                return SyncReport.Empty;
            }

            var ctx = await CycleAsync(family, cancellationToken);
            var lastSync = await _settings.GetTimeAsync(Keys.LastSync(familyId), cancellationToken);
            var away = lastSync is null || _session.Now - lastSync > _options.AwayThreshold;

            await Step(ctx, () => FetchAllAsync(ctx, cancellationToken));
            if (await IsRemovedAsync(familyId, cancellationToken))
            {
                return ctx.Report();
            }

            if (ctx.NeedsRotation && ctx.Family.IsAdmin(ctx.Self.MemberId))
            {
                await Step(ctx, () => RotateAsync(ctx.Family, cancellationToken));
                ctx.Family = await _families.GetAsync(familyId, cancellationToken) ?? ctx.Family;
                ctx.Relay = _relays.For(ctx.Family.RelayServer);
            }

            if (ctx.Family.IsAdmin(ctx.Self.MemberId))
            {
                await Step(ctx, () => CheckRemoteJoinRequestsAsync(ctx.Family, cancellationToken));
            }

            if (Admitted(ctx.Family))
            {
                await Step(ctx, () => AnswerStateRequestsAsync(ctx, cancellationToken));
                if (away || ctx.JustAdmitted)
                {
                    await Step(ctx, () => PublishAsync(ctx, Kinds.StateRequest, new StateRequestBody(Ids.New()), cancellationToken));
                }

                if (_files.Count > 0)
                {
                    await Step(ctx, () => SendRequestedFilesAsync(ctx, cancellationToken));
                    await Step(ctx, () => RequestMissingFilesAsync(ctx, cancellationToken));
                }

                await Step(ctx, () => FlushOutboxAsync(ctx, cancellationToken));
                await Step(ctx, () => CheckInAsync(ctx, cancellationToken));
            }

            if (ctx.Errors.Count == 0)
            {
                await _settings.SetTimeAsync(Keys.LastSync(familyId), _session.Now, cancellationToken);
            }

            return ctx.Report();
        }
        finally
        {
            _cycleGate.Release();
        }
    }

    /// <summary>Sends pending local changes now (after an edit), without a full cycle.</summary>
    public async Task FlushAsync(string familyId, CancellationToken cancellationToken = default)
    {
        await _cycleGate.WaitAsync(cancellationToken);
        try
        {
            if (await _families.GetAsync(familyId, cancellationToken) is { } family && Admitted(family) && !await IsRemovedAsync(familyId, cancellationToken))
            {
                var ctx = await CycleAsync(family, cancellationToken);
                await Step(ctx, () => FlushOutboxAsync(ctx, cancellationToken));
            }
        }
        finally
        {
            _cycleGate.Release();
        }
    }

    /// <summary>The relay topic a group's phones talk on (watched while the app is open, for near-instant updates).</summary>
    public async Task<(string Server, string Topic)?> TopicAsync(string familyId, CancellationToken cancellationToken = default) =>
        await _families.GetAsync(familyId, cancellationToken) is { } family && !await IsRemovedAsync(familyId, cancellationToken)
            ? (family.RelayServer, family.RelayTopic)
            : null;

    public async Task<DateTimeOffset?> LastSyncAsync(string familyId, CancellationToken cancellationToken = default) =>
        await _settings.GetTimeAsync(Keys.LastSync(familyId), cancellationToken);

    public async Task<DateTimeOffset?> LastSeenAsync(string familyId, string memberId, CancellationToken cancellationToken = default) =>
        await _settings.GetTimeAsync(Keys.Seen(familyId, memberId), cancellationToken);

    public async Task<int> PendingCountAsync(string familyId, CancellationToken cancellationToken = default) =>
        (await _store.OutboxAsync(familyId, cancellationToken)).Count;

    public async Task<bool> IsRemovedAsync(string familyId, CancellationToken cancellationToken = default) =>
        await _settings.GetAsync(Keys.Removed(familyId), cancellationToken) == "1";

    /// <summary>
    /// A group record received from an admin (version above zero) means this phone has been admitted.
    /// A joiner's provisional copy (from the QR code) has version zero until then.
    /// </summary>
    public static bool Admitted(Family family) => family.Version > HybridTimestamp.Zero;

    private async Task FetchAllAsync(Cycle ctx, CancellationToken ct)
    {
        var topics = new List<string> { ctx.Family.RelayTopic };
        var old = await _settings.GetJsonAsync<List<OldTopic>>(Keys.OldTopics(ctx.Family.Id), ct) ?? [];
        old = old.Where(o => o.Until > _session.Now).ToList();
        await _settings.SetJsonAsync(Keys.OldTopics(ctx.Family.Id), old, ct);
        topics.AddRange(old.Select(o => o.Topic).Where(t => t != ctx.Family.RelayTopic));

        foreach (var topic in topics)
        {
            var lastKey = Keys.LastId(ctx.Family.Id, topic);
            var messages = await ctx.Relay.FetchAsync(topic, await _settings.GetAsync(lastKey, ct), ct);
            foreach (var message in messages)
            {
                await HandleMessageAsync(ctx, topic, message, ct);
                await _settings.SetAsync(lastKey, message.Id, ct);
            }
        }
    }

    private async Task HandleMessageAsync(Cycle ctx, string topic, RelayMessage message, CancellationToken ct)
    {
        var epoch = WireCodec.EpochOf(message.Text, ctx.Self.Dialect);
        if (epoch is null || await KeyAsync(ctx.Family.Id, epoch.Value, ct) is not { } key)
        {
            return;
        }

        if (WireCodec.Decode(message.Text, ctx.Family.Id, key, ctx.Self.Dialect) is not { } decoded)
        {
            return; // not ours, damaged, or tampered with: ignore silently
        }

        var (envelope, box, signature) = decoded;
        if (envelope.From == ctx.Self.MemberId)
        {
            return;
        }

        if (envelope.Kind == Kinds.Join)
        {
            await HandleJoinAsync(ctx, envelope, box, signature, ct);
            return;
        }

        var sender = ctx.Family.Find(envelope.From);
        if (sender is not { IsActive: true } || sender.SigningPublicKey.Length == 0 || !Signatures.Verify(sender.SigningPublicKey, box, signature))
        {
            return;
        }

        // Replay protection: every phone numbers its messages, and each number is accepted once (in any order).
        var windowKey = Keys.TheirWindow(ctx.Family.Id, envelope.From);
        var window = await _settings.GetJsonAsync<ReplayWindow>(windowKey, ct);
        if (window is null)
        {
            var old = await _settings.GetLongAsync(Keys.TheirSeq(ctx.Family.Id, envelope.From), ct);
            window = new ReplayWindow { Floor = old, Max = old };
        }

        if (!window.Accept(envelope.Seq))
        {
            return;
        }

        await _settings.SetJsonAsync(windowKey, window, ct);
        await _settings.SetTimeAsync(Keys.Seen(ctx.Family.Id, envelope.From), _session.Now, ct);
        if (HybridTimestamp.TryParse(envelope.Sent, out var sent))
        {
            _session.Versions.Observe(sent);
        }

        switch (envelope.Kind)
        {
            case Kinds.Changes when envelope.BodyAs<ChangesBody>() is { } body:
                // The group record first, so a member added in the same batch can be verified as an author.
                foreach (var change in body.Changes.OrderBy(c => c.Type == FamilyType ? 0 : 1))
                {
                    await ApplyChangeAsync(ctx, change, ct);
                }

                if (body.ForRequest is not null)
                {
                    ctx.AnsweredRequests.Add(body.ForRequest);
                }

                break;
            case Kinds.StateRequest when envelope.BodyAs<StateRequestBody>() is { } request:
                ctx.PendingRequests.Add(request.RequestId);
                break;
            case Kinds.Rekey when envelope.BodyAs<RekeyBody>() is { } rekey && ctx.Family.IsAdmin(envelope.From):
                await HandleRekeyAsync(ctx, topic, sender, rekey, ct);
                break;
            case Kinds.FileRequest when _files.Count > 0 && envelope.BodyAs<FileRequestBody>() is { } files:
                ctx.FilesAsked.UnionWith(files.Files.Where(SafeId).Take(200));
                break;
            case Kinds.FileChunk when _files.Count > 0 && envelope.BodyAs<FileChunkBody>() is { } chunk:
                await HandleChunkAsync(ctx, chunk, message.AttachmentUrl, epoch.Value, ct);
                break;
        }
    }

    private async Task AnswerStateRequestsAsync(Cycle ctx, CancellationToken ct)
    {
        var open = ctx.PendingRequests.Except(ctx.AnsweredRequests).ToList();
        if (open.Count == 0)
        {
            return;
        }

        // Another phone may already have answered (we saw its reply in this batch); otherwise answer once for all.
        var changes = await _store.ListChangesAsync(ctx.Family.Id, ct);
        await PublishChangesAsync(ctx, changes, open[0], ct);
    }

    private async Task FlushOutboxAsync(Cycle ctx, CancellationToken ct)
    {
        var items = await _store.OutboxAsync(ctx.Family.Id, ct);
        var changeItems = items.Where(i => i.Kind == "change").ToList();
        if (changeItems.Count > 0)
        {
            // Several edits of one record (ticking and unticking) only need the newest version sent.
            var changes = changeItems
                .Select(i => JsonSerializer.Deserialize<SignedChange>(i.Payload, JsonDefaults.Options)!)
                .GroupBy(c => (c.Type, c.Id))
                .Select(g => g.MaxBy(c => c.VersionValue)!)
                .ToList();
            await PublishChangesAsync(ctx, changes, null, ct);
            await _store.RemoveOutboxAsync(changeItems.Select(i => i.Id), ct);
        }

        // Files after the records that refer to them, one at a time: a failed send keeps the rest queued.
        foreach (var item in items.Where(i => i.Kind == "file"))
        {
            if (_files.Count > 0)
            {
                await SendFileAsync(ctx, item.Payload, ct);
            }

            await _store.RemoveOutboxAsync([item.Id], ct);
        }

        var other = items.Where(i => i.Kind is not ("change" or "file")).Select(i => i.Id).ToList();
        if (other.Count > 0)
        {
            await _store.RemoveOutboxAsync(other, ct);
        }
    }

    private async Task CheckInAsync(Cycle ctx, CancellationToken ct)
    {
        var last = await _settings.GetTimeAsync(Keys.LastCheckIn(ctx.Family.Id), ct);
        if (last is null || _session.Now - last > _options.CheckInEvery)
        {
            await PublishAsync(ctx, Kinds.CheckIn, new CheckInBody(ctx.Self.DisplayName), ct);
            await _settings.SetTimeAsync(Keys.LastCheckIn(ctx.Family.Id), _session.Now, ct);
        }
    }

    // ------------------------------------------------------------------ outbox writer (local changes)

    /// <summary>Every local change is signed by this device and queued for the relay.</summary>
    public async Task HandleAsync(VaultChange change, CancellationToken cancellationToken = default)
    {
        if (change.FromSync || await _families.GetAsync(change.FamilyId, cancellationToken) is not { } family || await IsRemovedAsync(family.Id, cancellationToken))
        {
            return;
        }

        var self = await SelfAsync(family.Id, cancellationToken);
        string payload;
        HybridTimestamp version;
        IReadOnlyList<string> newFiles = [];
        if (change.Type == FamilyType)
        {
            (payload, version) = (Json(family), family.Version);
        }
        else if (_records.TryGetValue(change.Type, out var kind)
                 && await kind.LoadAsync(change.RecordId, cancellationToken) is { } record
                 && record.FamilyId == family.Id)
        {
            (payload, version, newFiles) = (record.Payload, record.Version, record.NewFiles ?? []);
        }
        else
        {
            return;
        }

        var signed = SignedChange.Create(change.Type, change.RecordId, family.Id, version, self.MemberId, payload, self.Keys);
        await _store.SaveChangeAsync(signed, cancellationToken);
        await _store.EnqueueAsync(family.Id, "change", Json(signed), cancellationToken);

        // A file this phone just added goes out once, right after the record; later copies only when asked.
        foreach (var fileId in newFiles.Where(SafeId))
        {
            if (_files.Count > 0 && await _settings.GetAsync(Keys.FileSent(fileId), cancellationToken) is null)
            {
                await _store.EnqueueAsync(family.Id, "file", fileId, cancellationToken);
                await _settings.SetTimeAsync(Keys.FileSent(fileId), DateTimeOffset.MinValue, cancellationToken);
            }
        }
    }

    // ------------------------------------------------------------------ publishing helpers

    private async Task PublishChangesAsync(Cycle ctx, IReadOnlyList<SignedChange> changes, string? forRequest, CancellationToken ct)
    {
        var key = await CurrentKeyAsync(ctx.Family, ct);
        var probe = (IReadOnlyList<SignedChange> batch) =>
            WireCodec.Fits(Envelope.Create(ctx.Family.Id, ctx.Self.MemberId, 9_999_999_999, HybridTimestamp.Zero, Kinds.Changes, new ChangesBody([.. batch], forRequest)), key, ctx.Self.Keys, ctx.Self.Dialect);
        foreach (var batch in WireCodec.Batch(changes, probe))
        {
            await PublishAsync(ctx, Kinds.Changes, new ChangesBody([.. batch], forRequest), ct);
        }
    }

    private async Task PublishAsync<T>(Cycle ctx, string kind, T body, CancellationToken ct, string? topic = null, byte[]? attachment = null)
    {
        var text = await EncodeAsync(ctx.Self, ctx.Family, kind, body, ct);
        if (attachment is null)
        {
            await ctx.Relay.PublishAsync(topic ?? ctx.Family.RelayTopic, text, ct);
        }
        else
        {
            await ctx.Relay.PublishFileAsync(topic ?? ctx.Family.RelayTopic, attachment, text, ct);
        }

        ctx.Sent++;
    }

    private async Task<string> EncodeAsync<T>(GroupSelf self, Family family, string kind, T body, CancellationToken ct, int? epoch = null, byte[]? key = null)
    {
        var envelope = Envelope.Create(family.Id, self.MemberId, await NextSeqAsync(family.Id, ct), _session.Versions.Next(), kind, body);
        return WireCodec.Encode(envelope, key ?? await CurrentKeyAsync(family, ct), epoch ?? family.KeyEpoch, self.Keys, self.Dialect);
    }

    private async Task<long> NextSeqAsync(string familyId, CancellationToken ct)
    {
        await _seqGate.WaitAsync(ct);
        try
        {
            var next = await _settings.GetLongAsync(Keys.MySeq(familyId), ct) + 1;
            await _settings.SetLongAsync(Keys.MySeq(familyId), next, ct);
            return next;
        }
        finally
        {
            _seqGate.Release();
        }
    }

    // ------------------------------------------------------------------ keys

    internal async Task<byte[]?> KeyAsync(string familyId, int epoch, CancellationToken ct) =>
        await _families.GetKeyAsync(familyId, epoch, ct) is { } wrapped ? _session.KeyRing.Unprotect(wrapped, KeyLabel(familyId, epoch)) : null;

    internal async Task SaveKeyAsync(string familyId, int epoch, byte[] key, CancellationToken ct) =>
        await _families.SaveKeyAsync(familyId, epoch, _session.KeyRing.Protect(key, KeyLabel(familyId, epoch)), ct);

    private async Task<byte[]> CurrentKeyAsync(Family family, CancellationToken ct) =>
        await KeyAsync(family.Id, family.KeyEpoch, ct) ?? throw new InvalidOperationException("The group key is missing on this phone.");

    private static string KeyLabel(string familyId, int epoch) => $"family/{familyId}/{epoch}";

    // ------------------------------------------------------------------ misc

    private async Task Step(Cycle ctx, Func<Task> step)
    {
        try
        {
            await step();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Network errors, rate limits, a relay outage: keep going with the other steps; the outbox keeps
            // unsent changes and everything is retried on the next cycle.
            ctx.Errors.Add(ex.Message);
            Failed?.Invoke(ex);
        }
    }

    private void Tell(string familyId, string message) => Notice?.Invoke(familyId, message);

    internal static string Json<T>(T value) => JsonSerializer.Serialize(value, JsonDefaults.Options);

    internal static T? FromJson<T>(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonDefaults.Options);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    internal static bool SafeId(string? id) => id is { Length: > 0 and <= 64 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>State of one sync cycle for one group.</summary>
    private sealed class Cycle(Family family, IRelay relay, GroupSelf self)
    {
        /// <summary>This phone in the group: its member id, keys and the group's dialect.</summary>
        public GroupSelf Self { get; } = self;

        public Family Family { get; set; } = family;

        public IRelay Relay { get; set; } = relay;

        public HashSet<string> PendingRequests { get; } = [];

        public HashSet<string> AnsweredRequests { get; } = [];

        public HashSet<string> FilesAsked { get; } = [];

        public bool JustAdmitted { get; set; }

        public bool NeedsRotation { get; set; }

        public int Received { get; set; }

        public int Sent { get; set; }

        public List<string> Errors { get; } = [];

        public SyncReport Report() => new(Received, Sent, Errors);
    }
}
