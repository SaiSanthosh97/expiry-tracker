using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HomeTracker.Core.Security;

namespace HomeTracker.Core.Households;

/// <summary>"This home has a new key": sent on the old channel when a phone is removed, and again to phones that missed it.</summary>
/// <param name="At">When the phone was removed.</param>
/// <param name="Removed">Device ids that are no longer in the home.</param>
/// <param name="Keys">The new key and channel, sealed separately for each remaining phone.</param>
/// <param name="Sig">The sender's signature: everyone in a home shares its key, so the key alone doesn't prove who wrote this.</param>
public sealed record RekeyBody(DateTimeOffset At, List<string> Removed, List<SealedKey> Keys, string Sig);

public sealed record SealedKey(string To, string Box);

/// <summary>An earlier channel of the home, still read for a while so phones that were off find the way to the new one.</summary>
/// <param name="Next">The channel that replaced it. If two phones remove someone at the same moment, the higher name wins.</param>
/// <param name="RemovedByMe">Who this phone removed in that change, so it can be repeated if the other change wins.</param>
public sealed record RetiredChannel(byte[] Key, string Topic, string Next, DateTimeOffset At, List<string> RemovedByMe, string? Since = null, DateTimeOffset? ReadAt = null);

/// <summary>A removal decided on this phone that the others haven't been told about yet.</summary>
public sealed record PendingRemoval(byte[] Key, string Topic, DateTimeOffset At, List<string> Devices);

/// <summary>What this phone remembers about a home's key changes.</summary>
public sealed record HomeChannels
{
    public List<RetiredChannel> Retired { get; init; } = [];

    public List<string> Removed { get; init; } = [];

    public PendingRemoval? Pending { get; init; }

    /// <summary>Removals chosen while an earlier one was still waiting for internet.</summary>
    public List<string> Waiting { get; init; } = [];

    /// <summary>A phone is leaving, or already left, as far as this phone is concerned.</summary>
    public bool IsLeaving(string deviceId) => Pending?.Devices.Contains(deviceId) == true || Waiting.Contains(deviceId);
}

public enum RekeyOutcome
{
    /// <summary>Not for us, not trustworthy, or already known.</summary>
    Ignored,

    /// <summary>The home now uses another key and channel.</summary>
    Followed,

    /// <summary>This phone was removed.</summary>
    Removed,
}

public sealed record RekeyResult(RekeyOutcome Outcome, Home Home, HomeChannels Channels);

/// <summary>
/// Removing a phone from a home. Every phone knows the home's one key, so the home gets a new key and channel, sent to
/// each remaining phone sealed with that phone's own public key; the removed phone can't open it. Nobody else's list is
/// touched, and the removed phone keeps its copy. Any phone may remove any other: there is no owner whose loss would
/// lock the family out.
/// </summary>
public static class HomeMembership
{
    /// <summary>How long phones that were off can still catch up by themselves.</summary>
    public static readonly TimeSpan KeepRetired = TimeSpan.FromDays(60);

    /// <summary>Sorts after every channel name: changes made on the losing side are not followed.</summary>
    private const string NobodyWins = "~";

    private sealed record NewKey(byte[] K, string T, string B);

    public static string KeysToText(DevicePublicKeys keys) => Convert.ToBase64String(keys.Signing) + "." + Convert.ToBase64String(keys.Agreement);

    public static DevicePublicKeys? KeysFromText(string? text)
    {
        if (text is not { Length: > 0 and < 600 } || text.Split('.') is not [var signing, var agreement])
        {
            return null;
        }

        try
        {
            var keys = new DevicePublicKeys(Convert.FromBase64String(signing), Convert.FromBase64String(agreement));
            using var check = ECDiffieHellman.Create();
            check.ImportSubjectPublicKeyInfo(keys.Agreement, out _);
            using var checkSigning = ECDsa.Create();
            checkSigning.ImportSubjectPublicKeyInfo(keys.Signing, out _);
            return keys;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return null;
        }
    }

    /// <summary>Decides to remove a phone. Nothing changes for the home until the others have been told (<see cref="Complete"/>).</summary>
    public static HomeChannels Remove(HomeChannels channels, string deviceId, DateTimeOffset now) =>
        channels.IsLeaving(deviceId) ? channels
        : channels.Pending is null ? channels with { Pending = NewPending([deviceId], now) }
        : channels with { Waiting = [.. channels.Waiting, deviceId] };

    /// <summary>The messages' contents for a waiting removal, one key per remaining phone (the caller splits them up).</summary>
    public static IReadOnlyList<SealedKey> KeysFor(Home home, PendingRemoval pending, IEnumerable<FamilyDevice> devices, string me) =>
        devices
            .Where(d => d.DeviceId != me && !pending.Devices.Contains(d.DeviceId))
            .Select(d => SealFor(home.Id, home.Topic!, d.DeviceId, KeysFromText(d.Keys), new NewKey(pending.Key, pending.Topic, pending.Topic)))
            .OfType<SealedKey>()
            .ToList();

    public static RekeyBody Sign(string homeId, string channel, DateTimeOffset at, IEnumerable<string> removed, IEnumerable<SealedKey> keys, DeviceKeyPair mine)
    {
        var body = new RekeyBody(at, [.. removed], [.. keys], "");
        return body with { Sig = Convert.ToBase64String(mine.Sign(ToSign(homeId, channel, body))) };
    }

    /// <summary>The others have been told: this phone moves to the new key too.</summary>
    /// <param name="since">The last message read on the old channel.</param>
    public static (Home Home, HomeChannels Channels) Complete(Home home, HomeChannels channels, string? since, DateTimeOffset now)
    {
        var pending = channels.Pending ?? throw new InvalidOperationException("No removal is waiting.");
        return (home with { Key = pending.Key, Topic = pending.Topic }, channels with
        {
            Retired = [.. channels.Retired, new RetiredChannel(home.Key!, home.Topic!, pending.Topic, pending.At, pending.Devices, since)],
            Removed = [.. channels.Removed.Union(pending.Devices)],
            Pending = channels.Waiting.Count > 0 ? NewPending(channels.Waiting, now) : null,
            Waiting = [],
        });
    }

    /// <summary>Handles a key change received on <paramref name="channel"/> (the current channel or a retired one).</summary>
    /// <param name="senderKeys">The sender's remembered public keys; without them nothing is believed.</param>
    /// <param name="messageId">Id of the message, remembered as the last one read there.</param>
    public static RekeyResult Read(
        Home home, HomeChannels channels, string channel, string from, DevicePublicKeys? senderKeys, RekeyBody body,
        string me, DeviceKeyPair mine, string? messageId, DateTimeOffset now)
    {
        var ignored = new RekeyResult(RekeyOutcome.Ignored, home, channels);
        if (senderKeys is null || channels.Removed.Contains(from) || !IsSigned(home.Id, channel, body, senderKeys))
        {
            return ignored;
        }

        var isCurrent = channel == home.Topic;
        if (body.Removed.Contains(me))
        {
            // On a retired channel this phone has moved on with somebody; if it was removed there too, that arrives there.
            return isCurrent ? new RekeyResult(RekeyOutcome.Removed, home.StopSharing(), new HomeChannels()) : ignored;
        }

        if (body.Keys.FirstOrDefault(k => k.To == me) is not { } mineSealed || Open(home.Id, channel, me, mineSealed, mine) is not { } next
            || next.T == home.Topic || channels.Retired.Any(r => r.Topic == next.T))
        {
            return ignored;
        }

        var moved = home with { Key = next.K, Topic = next.T };
        var removed = channels.Removed.Union(body.Removed).ToList();
        if (isCurrent)
        {
            return new RekeyResult(RekeyOutcome.Followed, moved, channels with
            {
                Retired = [.. channels.Retired, new RetiredChannel(home.Key!, home.Topic!, next.B, body.At, [], messageId)],
                Removed = removed,
            });
        }

        // Two phones removed someone at the same moment: everyone takes the change with the higher channel name.
        if (channels.Retired.FirstOrDefault(r => r.Topic == channel) is not { } retired || string.CompareOrdinal(next.B, retired.Next) <= 0)
        {
            return ignored;
        }

        // The winner didn't know about our removal, so it is made again there.
        var again = retired.RemovedByMe.Except(body.Removed).ToList();
        return new RekeyResult(RekeyOutcome.Followed, moved, channels with
        {
            Retired =
            [
                .. channels.Retired.Select(r => r.Topic == channel ? r with { Next = next.B, RemovedByMe = [], Since = messageId } : r),
                new RetiredChannel(home.Key!, home.Topic!, NobodyWins, now, []),
            ],
            Removed = removed,
            Pending = again.Count > 0 ? NewPending(again, now) : null,
        });
    }

    /// <summary>The way to the current key for a phone that is still on a retired channel, or null when its keys aren't known.</summary>
    public static RekeyBody? CatchUp(Home home, HomeChannels channels, RetiredChannel retired, FamilyDevice device, DeviceKeyPair mine) =>
        channels.Removed.Contains(device.DeviceId) || channels.IsLeaving(device.DeviceId)
        || SealFor(home.Id, retired.Topic, device.DeviceId, KeysFromText(device.Keys), new NewKey(home.Key!, home.Topic!, retired.Next)) is not { } key
            ? null
            : Sign(home.Id, retired.Topic, retired.At, channels.Removed, [key], mine);

    /// <summary>A phone was heard on the current channel: if it was removed before, it has been invited again.</summary>
    public static HomeChannels Heard(HomeChannels channels, string deviceId) =>
        channels.Removed.Contains(deviceId) ? channels with { Removed = channels.Removed.Where(d => d != deviceId).ToList() } : channels;

    public static HomeChannels Prune(HomeChannels channels, DateTimeOffset now) =>
        channels.Retired.Any(r => now - r.At > KeepRetired) ? channels with { Retired = channels.Retired.Where(r => now - r.At <= KeepRetired).ToList() } : channels;

    private static PendingRemoval NewPending(IEnumerable<string> devices, DateTimeOffset now) =>
        new(RandomNumberGenerator.GetBytes(32), Home.NewTopic(), now, [.. devices]);

    private static string Label(string homeId, string channel, string to) => $"rekey/{homeId}/{channel}/{to}";

    private static SealedKey? SealFor(string homeId, string channel, string to, DevicePublicKeys? keys, NewKey key) =>
        keys is null ? null : new SealedKey(to, Convert.ToBase64String(RecipientBox.Seal(keys.Agreement, JsonSerializer.SerializeToUtf8Bytes(key), Label(homeId, channel, to))));

    private static NewKey? Open(string homeId, string channel, string me, SealedKey box, DeviceKeyPair mine)
    {
        try
        {
            return mine.OpenSealed(Convert.FromBase64String(box.Box), Label(homeId, channel, me)) is { } json
                && JsonSerializer.Deserialize<NewKey>(json) is { K.Length: 32, T.Length: > 0, B.Length: > 0 } key ? key : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return null;
        }
    }

    private static bool IsSigned(string homeId, string channel, RekeyBody body, DevicePublicKeys sender)
    {
        try
        {
            return Signatures.Verify(sender.Signing, ToSign(homeId, channel, body), Convert.FromBase64String(body.Sig));
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static byte[] ToSign(string homeId, string channel, RekeyBody body) =>
        Encoding.UTF8.GetBytes(string.Join('\n',
            ["hometracker-rekey/1", homeId, channel, body.At.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture),
             "removed", .. body.Removed, "keys", .. body.Keys.Select(k => k.To + " " + k.Box)]));
}
