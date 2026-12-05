using HomeTracker.Platform.Core.Security;
using HomeTracker.Platform.Core.Vault;

namespace HomeTracker.Platform.Core.Sync;

/// <summary>
/// Moving files between phones (from Travel Vault; there it was tied to travel documents, here any section's files
/// through <see cref="ISyncedFiles"/>). A file is encrypted with a key derived from the group key and the file id,
/// split into chunks below ntfy.sh's 2 MB attachment limit, and each chunk is sent as an attachment with a signed
/// message describing it. Receivers collect chunks (they may arrive over several cycles), check the whole file's
/// SHA-256, and hand it to the section that refers to it. Attachments expire after ~3 h, so a phone that missed
/// them asks again, and any phone that has the file answers.
/// </summary>
public sealed partial class FamilySync : IFileRequester
{
    /// <summary>Opening a file this phone doesn't have yet: ask the group right now instead of waiting for the next cycle.</summary>
    public async Task RequestFileAsync(string familyId, string fileId, CancellationToken cancellationToken = default)
    {
        if (_files.Count == 0 || !SafeId(fileId) || await _families.GetAsync(familyId, cancellationToken) is not { } family
            || !Admitted(family) || await IsRemovedAsync(familyId, cancellationToken))
        {
            return;
        }

        var ctx = await CycleAsync(family, cancellationToken);
        await PublishAsync(ctx, Kinds.FileRequest, new FileRequestBody([fileId]), cancellationToken);
        await _settings.SetTimeAsync(Keys.FileRequested(fileId), _session.Now, cancellationToken);
    }

    private async Task SendRequestedFilesAsync(Cycle ctx, CancellationToken ct)
    {
        foreach (var fileId in ctx.FilesAsked)
        {
            var sent = await _settings.GetTimeAsync(Keys.FileSent(fileId), ct);
            if (sent is not null && _session.Now - sent < _options.FileResendEvery)
            {
                continue; // several phones asked for the same file: send it once
            }

            await SendFileAsync(ctx, fileId, ct);
        }
    }

    private async Task RequestMissingFilesAsync(Cycle ctx, CancellationToken ct)
    {
        var missing = new List<string>();
        foreach (var section in _files)
        {
            foreach (var file in await section.MissingAsync(ctx.Family.Id, ct))
            {
                if (!SafeId(file.Id) || file.Size > _options.MaxSyncedFileSize || missing.Contains(file.Id))
                {
                    continue;
                }

                var asked = await _settings.GetTimeAsync(Keys.FileRequested(file.Id), ct);
                if (asked is null || _askForFilesNow || _session.Now - asked > _options.FileRequestEvery)
                {
                    missing.Add(file.Id);
                }
            }
        }

        foreach (var batch in missing.Chunk(60))
        {
            await PublishAsync(ctx, Kinds.FileRequest, new FileRequestBody([.. batch]), ct);
        }

        foreach (var id in missing)
        {
            await _settings.SetTimeAsync(Keys.FileRequested(id), _session.Now, ct);
        }
    }

    private async Task SendFileAsync(Cycle ctx, string fileId, CancellationToken ct)
    {
        var content = await ReadFileAsync(ctx.Family.Id, fileId, ct);
        if (content is null || content.LongLength > _options.MaxSyncedFileSize)
        {
            return; // not on this phone (another phone will answer), or too big to sync
        }

        var groupKey = await CurrentKeyAsync(ctx.Family, ct);
        var fileKey = FileKey(groupKey, fileId, ctx.Self.Dialect);
        var sha = Convert.ToHexStringLower(FileVault.Sha256(content));
        var count = Math.Max(1, (int)Math.Ceiling(content.Length / (double)_options.ChunkSize));
        for (var i = 0; i < count; i++)
        {
            var part = content.AsSpan(i * _options.ChunkSize, Math.Min(_options.ChunkSize, content.Length - (i * _options.ChunkSize)));
            var box = AeadBox.Seal(fileKey, part, ChunkLabel(ctx.Family.Id, fileId, i, count));
            await PublishAsync(ctx, Kinds.FileChunk, new FileChunkBody(fileId, i, count, content.LongLength, sha), ct, attachment: box);
        }

        await _settings.SetTimeAsync(Keys.FileSent(fileId), _session.Now, ct);
    }

    private async Task HandleChunkAsync(Cycle ctx, FileChunkBody chunk, Uri? attachment, int epoch, CancellationToken ct)
    {
        if (attachment is null || !SafeId(chunk.File) || chunk.Count is < 1 or > 32 || chunk.Index < 0 || chunk.Index >= chunk.Count
            || chunk.Size < 0 || chunk.Size > _options.MaxSyncedFileSize || chunk.Sha256 is not { Length: 64 }
            || await HasFileAsync(chunk.File, ct))
        {
            return;
        }

        var folder = Path.Combine(_incomingFolder!, ctx.Family.Id, chunk.File);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"{chunk.Index}.{chunk.Count}.{epoch}.part");
        if (!File.Exists(path))
        {
            byte[] box;
            try
            {
                box = await ctx.Relay.DownloadAsync(attachment, ct);
            }
            catch (HttpRequestException)
            {
                return; // expired (ntfy.sh keeps files ~3 h): asked for again later
            }

            await File.WriteAllBytesAsync(path, box, ct);
        }

        await TryAssembleAsync(ctx, chunk, folder, ct);
    }

    private async Task TryAssembleAsync(Cycle ctx, FileChunkBody chunk, string folder, CancellationToken ct)
    {
        var parts = new Dictionary<int, string>();
        foreach (var path in Directory.GetFiles(folder, $"*.{chunk.Count}.*.part"))
        {
            if (int.TryParse(Path.GetFileName(path).Split('.')[0], out var index))
            {
                parts[index] = path;
            }
        }

        if (parts.Count < chunk.Count)
        {
            return;
        }

        using var whole = new MemoryStream();
        for (var i = 0; i < chunk.Count; i++)
        {
            var epoch = int.Parse(Path.GetFileName(parts[i]).Split('.')[2], System.Globalization.CultureInfo.InvariantCulture);
            var groupKey = await KeyAsync(ctx.Family.Id, epoch, ct);
            var box = await File.ReadAllBytesAsync(parts[i], ct);
            if (groupKey is null || AeadBox.Open(FileKey(groupKey, chunk.File, ctx.Self.Dialect), box, ChunkLabel(ctx.Family.Id, chunk.File, i, chunk.Count)) is not { } plain)
            {
                Directory.Delete(folder, recursive: true); // tampered or wrong: discard and ask again later
                return;
            }

            whole.Write(plain);
        }

        var content = whole.ToArray();
        Directory.Delete(folder, recursive: true);
        if (content.LongLength != chunk.Size || Convert.ToHexStringLower(FileVault.Sha256(content)) != chunk.Sha256.ToLowerInvariant())
        {
            return; // integrity check failed
        }

        foreach (var section in _files)
        {
            if (await section.StoreAsync(ctx.Family.Id, chunk.File, content, ct) is { } owner)
            {
                ctx.Received++;
                await _events.PublishAsync(new VaultChange(ctx.Family.Id, owner.Type, owner.RecordId, FromSync: true), ct);
                return;
            }
        }
    }

    private async Task<byte[]?> ReadFileAsync(string familyId, string fileId, CancellationToken ct)
    {
        foreach (var section in _files)
        {
            if (await section.ReadAsync(familyId, fileId, ct) is { } content)
            {
                return content;
            }
        }

        return null;
    }

    private async Task<bool> HasFileAsync(string fileId, CancellationToken ct)
    {
        foreach (var section in _files)
        {
            if (await section.HasAsync(fileId, ct))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>A group being deleted from this phone: drop any half-received files.</summary>
    private void DeleteIncoming(string familyId)
    {
        if (_incomingFolder is null)
        {
            return;
        }

        var folder = Path.Combine(_incomingFolder, familyId);
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static byte[] FileKey(byte[] groupKey, string fileId, SyncDialect dialect) => KeyDerivation.Derive(groupKey, "file/" + fileId, dialect);

    private static string ChunkLabel(string familyId, string fileId, int index, int count) => $"chunk/{familyId}/{fileId}/{index}/{count}";
}
