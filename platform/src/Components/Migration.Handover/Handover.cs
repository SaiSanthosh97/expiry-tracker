using System.IO.Compression;
using System.Text;
using System.Text.Json;
using HomeTracker.Platform.Core.Common;
using HomeTracker.Platform.Core.Families;
using HomeTracker.Platform.Core.Security;
using HomeTracker.Platform.Core.Sync;
using HomeTracker.Platform.Core.Vault;

namespace HomeTracker.Platform.Migration.Handover;

// ---------------------------------------------------------------------------------------------------------------
// The hand-over contract. Travel Vault's and Family Lists' last releases write exactly this (their own copies of
// these records, same JSON): a zip with "bundle.json" and "files/<id>", sealed with RecipientBox to the one-time
// public key this app sent, label "handover/v1", in the old app's dialect. Never change format 1: add format 2.
// ---------------------------------------------------------------------------------------------------------------

/// <param name="Format">1.</param>
/// <param name="App">"travelvault" or "familylists".</param>
/// <param name="Dialect">The old app's sync dialect: "tv" or "fl".</param>
/// <param name="CurrentGroupId">The group that was open in the old app.</param>
public sealed record HandoverBundle(
    int Format,
    string App,
    string Dialect,
    HandoverIdentity Identity,
    List<HandoverGroup> Groups,
    List<HandoverRecord> Records,
    List<HandoverFile> Files,
    string? CurrentGroupId);

/// <summary>The phone's identity in the old app: its member id, name and private keys (PKCS#8, base64).</summary>
public sealed record HandoverIdentity(string MemberId, string DisplayName, string Signing, string Agreement);

/// <param name="Family">The group record, as the old app's JSON.</param>
/// <param name="Keys">Group keys by epoch (base64).</param>
/// <param name="LastSequence">The last message number this phone used in the group.</param>
/// <param name="Changes">The signed changes the phone holds (JSON each), so it can still answer "send me everything".</param>
/// <param name="Removed">This phone was removed from the group: nothing of it comes over.</param>
public sealed record HandoverGroup(string Family, Dictionary<string, string> Keys, long LastSequence, List<string> Changes, bool Removed);

/// <summary>One record (a ticket, a traveller, a list, an item…) as the JSON sync sends; <paramref name="Type"/> is its sync tag.</summary>
public sealed record HandoverRecord(string Type, string FamilyId, string Id, string Json);

/// <param name="Kind">"file" (a ticket's original, shared with the group) or "bill-photo" (kept on this phone only).</param>
/// <param name="Entry">The file's name inside the zip.</param>
public sealed record HandoverFile(string Id, string FamilyId, string Kind, string Entry);

/// <summary>What came over.</summary>
public sealed record HandoverReport(int Groups, int Records, int Files, int Skipped, string? CurrentGroupId);

/// <summary>Brings a hand-over bundle into this app.</summary>
/// <param name="records">Every section's sync handlers: each record goes through the same checks a synced one does.</param>
/// <param name="files">Every section's files.</param>
/// <param name="keepBillPhoto">Stores a Family Lists bill photo (only on this phone, like there).</param>
public sealed class HandoverImport(
    FamilySync sync,
    IEnumerable<ISyncedRecords> records,
    IEnumerable<ISyncedFiles> files,
    VaultEvents events,
    Func<string, string, byte[], CancellationToken, Task>? keepBillPhoto = null)
{
    public const int Format = 1;
    public const string SealLabel = "handover/v1";
    public const int MaxBundleSize = 200 * 1024 * 1024;

    private readonly Dictionary<string, ISyncedRecords> _records = records.ToDictionary(r => r.Type, StringComparer.Ordinal);
    private readonly IReadOnlyList<ISyncedFiles> _files = [.. files];

    /// <summary>Opens what the old app sealed to this app's one-time key; null if it isn't a bundle for that key.</summary>
    public static byte[]? Open(byte[] sealedBundle, DeviceKeyPair oneTimeKey, SyncDialect dialect) =>
        sealedBundle.Length is 0 or > MaxBundleSize ? null : oneTimeKey.OpenSealed(sealedBundle, SealLabel, dialect);

    /// <param name="expectedApp">"travelvault" or "familylists": the app this bundle was asked from.</param>
    public async Task<HandoverReport> RunAsync(byte[] zip, string expectedApp, CancellationToken ct = default)
    {
        using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        var bundle = Read<HandoverBundle>(archive, "bundle.json") ?? throw new InvalidDataException("This isn't a hand-over bundle.");
        if (bundle.Format != Format || bundle.App != expectedApp)
        {
            throw new InvalidDataException($"Unexpected bundle: format {bundle.Format} from {bundle.App}.");
        }

        var dialect = SyncDialect.Named(bundle.Dialect);
        if (dialect.Name != bundle.Dialect)
        {
            throw new InvalidDataException($"Unknown dialect {bundle.Dialect}.");
        }

        var identity = new GroupIdentity(
            bundle.Identity.MemberId,
            bundle.Identity.DisplayName,
            Convert.FromBase64String(bundle.Identity.Signing),
            Convert.FromBase64String(bundle.Identity.Agreement));

        // Groups first: records are only accepted into groups that came over.
        var groups = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in bundle.Groups.Where(g => !g.Removed))
        {
            var family = JsonSerializer.Deserialize<Family>(group.Family, JsonDefaults.Options) ?? throw new InvalidDataException("A group can't be read.");
            var keys = group.Keys.ToDictionary(k => int.Parse(k.Key, System.Globalization.CultureInfo.InvariantCulture), k => Convert.FromBase64String(k.Value));
            var changes = group.Changes.Select(c => JsonSerializer.Deserialize<SignedChange>(c, JsonDefaults.Options)!).Where(c => c is not null).ToList();
            await sync.ImportGroupAsync(new GroupImport(family, keys, dialect, identity, group.LastSequence, changes), ct);
            groups.Add(family.Id);
        }

        // Records through the same checks sync uses (right group, nothing pointing elsewhere, valid content).
        var applied = 0;
        var skipped = 0;
        foreach (var record in bundle.Records)
        {
            if (!groups.Contains(record.FamilyId) || !_records.TryGetValue(record.Type, out var handler)
                || !await handler.ApplyAsync(record.FamilyId, record.Id, record.Json, ct))
            {
                skipped++;
                continue;
            }

            applied++;
            await events.PublishAsync(new VaultChange(record.FamilyId, record.Type, record.Id, FromSync: true), ct); // screens, search
        }

        // Files: each to the section whose record refers to it (and checks it).
        var fileCount = 0;
        foreach (var file in bundle.Files.Where(f => groups.Contains(f.FamilyId)))
        {
            if (archive.GetEntry(file.Entry) is not { } entry)
            {
                continue;
            }

            var content = ReadAll(entry);
            if (file.Kind == "bill-photo")
            {
                if (keepBillPhoto is not null)
                {
                    await keepBillPhoto(file.FamilyId, file.Id, content, ct);
                    fileCount++;
                }

                continue;
            }

            foreach (var section in _files)
            {
                if (await section.StoreAsync(file.FamilyId, file.Id, content, ct) is { } owner)
                {
                    fileCount++;
                    await events.PublishAsync(new VaultChange(file.FamilyId, owner.Type, owner.RecordId, FromSync: true), ct);
                    break;
                }
            }
        }

        return new HandoverReport(groups.Count, applied, fileCount, skipped, bundle.CurrentGroupId is { } current && groups.Contains(current) ? current : groups.FirstOrDefault());
    }

    private static T? Read<T>(ZipArchive archive, string name) =>
        archive.GetEntry(name) is { } entry ? JsonSerializer.Deserialize<T>(Encoding.UTF8.GetString(ReadAll(entry)), JsonDefaults.Options) : default;

    private static byte[] ReadAll(ZipArchiveEntry entry)
    {
        if (entry.Length > MaxBundleSize)
        {
            throw new InvalidDataException("A file in the bundle is too large.");
        }

        using var stream = entry.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }
}
