using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HomeTracker.Platform.Core.Families;

/// <summary>
/// In-person invite, shown as a QR code. Contains the family key: anyone scanning it joins immediately.
/// Safe because it is only shown on screen with both people present, and it expires quickly.
/// </summary>
public sealed record InPersonInvite(
    string InviteId,
    byte[] JoinSecret,
    string FamilyId,
    string FamilyName,
    string RelayServer,
    string RelayTopic,
    int KeyEpoch,
    byte[] FamilyKey,
    string InviterMemberId,
    byte[] InviterSigningKey,
    DateTimeOffset ExpiresAt)
{
    /// <summary>The group's sync dialect ("fl" or "tv"), from the invite's prefix; not part of the invite text.</summary>
    [JsonIgnore]
    public string Dialect { get; init; } = InviteCodec.FamilyLists;
}

/// <summary>
/// Remote invite, sent as text (WhatsApp, SMS). Contains NO family key — only how to reach the admin and a
/// one-time secret. The joiner sends its keys to the admin; after both compare the safety code, the admin
/// approves and sends the family key sealed to the joiner's device.
/// </summary>
public sealed record RemoteInvite(
    string InviteId,
    string FamilyId,
    string FamilyName,
    string RelayServer,
    string JoinTopic,
    byte[] JoinSecret,
    string AdminMemberId,
    byte[] AdminSigningKey,
    byte[] AdminAgreementKey,
    DateTimeOffset ExpiresAt)
{
    /// <summary>The group's sync dialect ("fl" or "tv"), from the invite's prefix; not part of the invite text.</summary>
    [JsonIgnore]
    public string Dialect { get; init; } = InviteCodec.FamilyLists;
}

/// <summary>
/// Turns invites into short text/QR payloads and back. Format: <c>fl1:q:</c> or <c>fl1:r:</c> + base64url(JSON);
/// a group carried over from Travel Vault keeps Travel Vault's <c>tv1:</c>, so its phones that haven't moved yet can
/// still read the invite. The prefix lets the app recognise an invite pasted from anywhere.
/// </summary>
public static class InviteCodec
{
    public const string FamilyLists = "fl";
    public const string TravelVault = "tv";

    private static string InPersonPrefix(string dialect) => dialect + "1:q:";

    private static string RemotePrefix(string dialect) => dialect + "1:r:";

    public static readonly TimeSpan InPersonLifetime = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan RemoteDefaultLifetime = TimeSpan.FromHours(24);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string Encode(InPersonInvite invite) => InPersonPrefix(invite.Dialect) + Base64Url(JsonSerializer.SerializeToUtf8Bytes(invite, Json));

    public static string Encode(RemoteInvite invite) => RemotePrefix(invite.Dialect) + Base64Url(JsonSerializer.SerializeToUtf8Bytes(invite, Json));

    /// <summary>A friendly message to paste into WhatsApp, with the code on its own line.</summary>
    public static string ShareText(RemoteInvite invite) =>
        $"Join our group \"{invite.FamilyName}\" in our family app.\nOpen the app → Join a group → paste this code:\n\n{Encode(invite)}";

    /// <summary>Finds and decodes an invite inside any text (the whole pasted message is fine).</summary>
    /// <returns>An <see cref="InPersonInvite"/>, a <see cref="RemoteInvite"/>, or null if none / expired / malformed.</returns>
    public static object? Decode(string? text, DateTimeOffset now) => Decode(text, now, out _);

    /// <param name="problem">Why nothing was returned (for the log; contains no secrets), or null on success.</param>
    public static object? Decode(string? text, DateTimeOffset now, out string? problem)
    {
        problem = "no invite in the text";
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        foreach (var word in text.Split([' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                foreach (var dialect in (string[])[FamilyLists, TravelVault])
                {
                    if (word.StartsWith(InPersonPrefix(dialect), StringComparison.Ordinal))
                    {
                        var invite = JsonSerializer.Deserialize<InPersonInvite>(FromBase64Url(word[InPersonPrefix(dialect).Length..]), Json);
                        problem = invite is null ? "empty" : invite.ExpiresAt <= now ? $"expired at {invite.ExpiresAt:O} (now {now:O})" : !Valid(invite) ? "fields missing or wrong" : null;
                        return problem is null ? invite! with { Dialect = dialect } : null;
                    }

                    if (word.StartsWith(RemotePrefix(dialect), StringComparison.Ordinal))
                    {
                        var invite = JsonSerializer.Deserialize<RemoteInvite>(FromBase64Url(word[RemotePrefix(dialect).Length..]), Json);
                        problem = invite is null ? "empty" : invite.ExpiresAt <= now ? $"expired at {invite.ExpiresAt:O} (now {now:O})" : !Valid(invite) ? "fields missing or wrong" : null;
                        return problem is null ? invite! with { Dialect = dialect } : null;
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or NotSupportedException)
            {
                problem = $"{ex.GetType().Name}: {ex.Message}";
                return null;
            }
        }

        return null;
    }

    public static byte[] NewJoinSecret() => RandomNumberGenerator.GetBytes(16);

    private static bool Valid(InPersonInvite i) =>
        i.FamilyKey is { Length: 32 } && i.JoinSecret is { Length: 16 } && IsHttps(i.RelayServer) && i.RelayTopic.Length is > 10 and <= 64 && i.InviterSigningKey.Length > 0;

    private static bool Valid(RemoteInvite i) =>
        i.JoinSecret is { Length: 16 } && IsHttps(i.RelayServer) && i.JoinTopic.Length is > 10 and <= 64 && i.AdminAgreementKey.Length > 0;

    private static bool IsHttps(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps;

    private static string Base64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string text)
    {
        var s = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s + new string('=', (4 - s.Length % 4) % 4));
    }

    /// <summary>For logs and UI: never print secrets.</summary>
    public static string Describe(object invite) => invite switch
    {
        InPersonInvite q => $"In-person invite to {q.FamilyName}",
        RemoteInvite r => $"Remote invite to {r.FamilyName}",
        _ => "Invite",
    };
}
