using System.Security.Cryptography;
using System.Text;
using HomeTracker.Platform.Core.Common;
using HomeTracker.Platform.Core.Families;
using HomeTracker.Platform.Core.Security;
using HomeTracker.Platform.Core.Vault;

namespace HomeTracker.Platform.Core.Sync;

public enum JoinOutcome
{
    Waiting,
    Joined,
    Rejected,
    Expired,
}

/// <summary>
/// Families and membership without a server:
/// create; invite in person (QR with the key) or remotely (text without the key + admin approval after comparing a
/// safety code); remove (with key rotation); leave.
/// </summary>
public sealed partial class FamilySync
{
    private static string JoinRequestPrefix(SyncDialect d) => d.JoinPrefix + ".";

    private static string JoinApprovedPrefix(SyncDialect d) => d.JoinPrefix + "ok.";

    private static string JoinRejectedPrefix(SyncDialect d) => d.JoinPrefix + "no.";

    /// <summary>Creates a group with this phone as admin, a new key and topic.</summary>
    public async Task<Family> CreateFamilyAsync(string name, string relayServer = Family.DefaultRelay, CancellationToken cancellationToken = default)
    {
        var family = Family.Create(name, MeAsMember(Own(SyncDialect.FamilyLists)), _session.Now, relayServer);
        await SaveKeyAsync(family.Id, family.KeyEpoch, AeadBox.NewKey(), cancellationToken);
        _session.Stamp(family);
        await _families.SaveAsync(family, cancellationToken);
        await _events.PublishAsync(new VaultChange(family.Id, FamilyType, family.Id), cancellationToken);
        return family;
    }

    // ------------------------------------------------------------------ in person (QR)

    public async Task<InPersonInvite> CreateInPersonInviteAsync(string familyId, CancellationToken cancellationToken = default)
    {
        var (family, self) = await RequireAdminFamilyAsync(familyId, cancellationToken);
        var invite = new InPersonInvite(
            Ids.New(), InviteCodec.NewJoinSecret(), family.Id, family.Name, family.RelayServer, family.RelayTopic, family.KeyEpoch,
            await CurrentKeyAsync(family, cancellationToken), self.MemberId, self.Keys.Public.Signing, _session.Now + InviteCodec.InPersonLifetime)
        {
            Dialect = self.Dialect.Name,
        };
        await AddStoredInviteAsync(family.Id, new StoredInvite(invite.InviteId, false, null, invite.JoinSecret, invite.ExpiresAt), cancellationToken);
        return invite;
    }

    /// <summary>
    /// Joins from a scanned QR code. This phone stores a provisional copy of the family (just the inviting admin)
    /// and announces itself; the admin's phone checks the one-time invite and admits it, and the family record
    /// it then publishes completes the join on the next sync.
    /// </summary>
    public async Task<Family> JoinInPersonAsync(InPersonInvite invite, CancellationToken cancellationToken = default)
    {
        if (await _families.GetAsync(invite.FamilyId, cancellationToken) is { } existing)
        {
            return existing;
        }

        var self = Own(SyncDialect.Named(invite.Dialect));
        var provisional = new Family
        {
            Id = invite.FamilyId,
            Name = invite.FamilyName,
            RelayServer = invite.RelayServer,
            RelayTopic = invite.RelayTopic,
            KeyEpoch = invite.KeyEpoch,
            CreatedAt = _session.Now,
            Members =
            [
                new Member { MemberId = invite.InviterMemberId, DisplayName = "Admin", Role = MemberRole.Admin, SigningPublicKey = invite.InviterSigningKey, AgreementPublicKey = [] },
                MeAsMember(self),
            ],
        };

        await SaveKeyAsync(provisional.Id, provisional.KeyEpoch, invite.FamilyKey, cancellationToken);
        await SetDialectAsync(provisional.Id, self.Dialect, cancellationToken);
        await _families.SaveAsync(provisional, cancellationToken); // version zero = not admitted yet
        var card = MemberCard.Of(self.MemberId, self.DisplayName, self.Keys.Public);
        var ctx = new Cycle(provisional, _relays.For(provisional.RelayServer), self);
        await PublishAsync(ctx, Kinds.Join, new JoinBody(card, invite.InviteId, Proof(invite.JoinSecret, card)), cancellationToken);
        return provisional;
    }

    private async Task HandleJoinAsync(Cycle ctx, Envelope envelope, byte[] box, byte[] signature, CancellationToken ct)
    {
        if (envelope.BodyAs<JoinBody>() is not { } body || body.Member.MemberId != envelope.From || !ctx.Family.IsAdmin(ctx.Self.MemberId))
        {
            return;
        }

        var keys = body.Member.Keys;
        if (!Signatures.Verify(keys.Signing, box, signature))
        {
            return;
        }

        var invites = await StoredInvitesAsync(ctx.Family.Id, ct);
        var invite = invites.FirstOrDefault(i => i.InviteId == body.InviteId && !i.Remote && !i.Used && i.ExpiresAt > _session.Now);
        if (invite is null || !CryptographicOperations.FixedTimeEquals(Convert.FromBase64String(body.Proof), Convert.FromBase64String(Proof(invite.JoinSecret, body.Member))))
        {
            return;
        }

        if (invite.Upgrade && ctx.Family.Find(body.Member.MemberId) is not null)
        {
            return; // already in (a phone repeats its announcement when it admits someone)
        }

        try
        {
            await AdmitAsync(ctx.Self, ctx.Family, body.Member, invite, ct);
        }
        catch (FamilyRuleException) when (invite.Upgrade)
        {
            return; // e.g. a removed phone: the home's secret doesn't bring it back
        }

        ctx.Family = await _families.GetAsync(ctx.Family.Id, ct) ?? ctx.Family;
        if (invite.Upgrade)
        {
            // The newcomer doesn't know this phone yet: announce again, so it admits this phone back.
            await AnnounceUpgradeAsync(ctx.Family, ctx.Self, ct);
        }
    }

    // ------------------------------------------------------------------ remote (text + approval)

    public async Task<RemoteInvite> CreateRemoteInviteAsync(string familyId, TimeSpan? lifetime = null, CancellationToken cancellationToken = default)
    {
        var (family, self) = await RequireAdminFamilyAsync(familyId, cancellationToken);
        var invite = new RemoteInvite(
            Ids.New(), family.Id, family.Name, family.RelayServer, Family.NewTopic(), InviteCodec.NewJoinSecret(),
            self.MemberId, self.Keys.Public.Signing, self.Keys.Public.Agreement, _session.Now + (lifetime ?? InviteCodec.RemoteDefaultLifetime))
        {
            Dialect = self.Dialect.Name,
        };
        await AddStoredInviteAsync(family.Id, new StoredInvite(invite.InviteId, true, invite.JoinTopic, invite.JoinSecret, invite.ExpiresAt), cancellationToken);
        return invite;
    }

    /// <summary>
    /// Sends this phone's keys to the admin (sealed so only the admin can read them).
    /// Returns the safety code to read out to the admin, who sees the same code before approving.
    /// </summary>
    public async Task<string> RequestRemoteJoinAsync(RemoteInvite invite, CancellationToken cancellationToken = default)
    {
        var self = Own(SyncDialect.Named(invite.Dialect));
        var card = MemberCard.Of(self.MemberId, self.DisplayName, self.Keys.Public);
        var request = new JoinRequest(invite.InviteId, card, Proof(invite.JoinSecret, card));
        var sealedRequest = RecipientBox.Seal(invite.AdminAgreementKey, Encoding.UTF8.GetBytes(Json(request)), "join/" + invite.InviteId, self.Dialect);
        await _relays.For(invite.RelayServer).PublishAsync(invite.JoinTopic, JoinRequestPrefix(self.Dialect) + WireCodec.B64(sealedRequest), cancellationToken);

        var outgoing = await _settings.GetJsonAsync<List<OutgoingJoin>>(Keys.OutgoingJoins, cancellationToken) ?? [];
        outgoing.RemoveAll(o => o.Invite.InviteId == invite.InviteId);
        outgoing.Add(new OutgoingJoin(invite, _session.Now, self.Dialect.Name));
        await _settings.SetJsonAsync(Keys.OutgoingJoins, outgoing, cancellationToken);
        return SafetyCode.Compute(new DevicePublicKeys(invite.AdminSigningKey, invite.AdminAgreementKey), self.Keys.Public, invite.JoinSecret);
    }

    /// <summary>Admin side: reads join requests sent to this family's open remote invites.</summary>
    private async Task CheckRemoteJoinRequestsAsync(Family family, CancellationToken ct)
    {
        var invites = (await StoredInvitesAsync(family.Id, ct)).Where(i => i.Remote && !i.Used && i.ExpiresAt > _session.Now && i.JoinTopic is not null).ToList();
        if (invites.Count == 0)
        {
            return;
        }

        var self = await SelfAsync(family.Id, ct);
        var relay = _relays.For(family.RelayServer);
        var pending = await PendingJoinsAsync(family.Id, ct);
        foreach (var invite in invites)
        {
            foreach (var message in await relay.FetchAsync(invite.JoinTopic!, null, ct))
            {
                if (!message.Text.StartsWith(JoinRequestPrefix(self.Dialect), StringComparison.Ordinal))
                {
                    continue;
                }

                byte[]? opened;
                try
                {
                    opened = self.Keys.OpenSealed(WireCodec.FromB64(message.Text[JoinRequestPrefix(self.Dialect).Length..]), "join/" + invite.InviteId, self.Dialect);
                }
                catch (FormatException)
                {
                    continue;
                }

                if (opened is null || FromJson<JoinRequest>(Encoding.UTF8.GetString(opened)) is not { } request || request.InviteId != invite.InviteId
                    || !CryptographicOperations.FixedTimeEquals(Convert.FromBase64String(request.Proof), Convert.FromBase64String(Proof(invite.JoinSecret, request.Member)))
                    || pending.Any(p => p.Member.MemberId == request.Member.MemberId) || family.Find(request.Member.MemberId) is not null)
                {
                    continue;
                }

                var code = SafetyCode.Compute(self.Keys.Public, request.Member.Keys, invite.JoinSecret);
                pending.Add(new PendingJoin(invite.InviteId, request.Member, code, _session.Now));
                Tell(family.Id, $"{request.Member.DisplayName} wants to join {family.Name}. Compare the code {code} before approving.");
            }
        }

        await _settings.SetJsonAsync(Keys.PendingJoins(family.Id), pending, ct);
    }

    public async Task<List<PendingJoin>> PendingJoinsAsync(string familyId, CancellationToken cancellationToken = default) =>
        await _settings.GetJsonAsync<List<PendingJoin>>(Keys.PendingJoins(familyId), cancellationToken) ?? [];

    /// <summary>
    /// Admin approves after comparing the safety code: the member is added and receives the family key. Safe to
    /// repeat: if sending the approval failed (no connection), approving again re-sends it to the same member.
    /// </summary>
    public async Task ApproveJoinAsync(string familyId, string memberId, CancellationToken cancellationToken = default)
    {
        var (family, self) = await RequireAdminFamilyAsync(familyId, cancellationToken);
        var pending = await PendingJoinsAsync(familyId, cancellationToken);
        var join = pending.FirstOrDefault(p => p.Member.MemberId == memberId) ?? throw new InvalidOperationException("No such join request.");
        var invite = (await StoredInvitesAsync(familyId, cancellationToken)).FirstOrDefault(i => i.InviteId == join.InviteId)
            ?? throw new InvalidOperationException("The invite has expired.");

        // Admitted by an earlier attempt whose approval never left the phone: only send it again.
        var alreadyIn = family.Find(memberId) is { IsActive: true } member && member.SigningPublicKey.AsSpan().SequenceEqual(join.Member.Keys.Signing);
        if (!alreadyIn)
        {
            if (invite.Used)
            {
                throw new InvalidOperationException("The invite was already used.");
            }

            await AdmitAsync(self, family, join.Member, invite, cancellationToken);
            family = (await _families.GetAsync(familyId, cancellationToken))!;
        }

        // The signed group record once (the joiner reads the group from it), compressed: an ntfy.sh message holds
        // at most ~3.8 KB of text, and a group's member list with everyone's keys is most of that.
        var familyChange = await _store.GetChangeAsync(FamilyType, family.Id, cancellationToken)
            ?? SignedChange.Create(FamilyType, family.Id, family.Id, family.Version, self.MemberId, Json(family), self.Keys);
        var key = Convert.ToBase64String(await CurrentKeyAsync(family, cancellationToken));
        var content = self.Dialect.CompactJoinApproval
            ? WireCodec.Gzip(Encoding.UTF8.GetBytes(Json(new JoinApproval(family.KeyEpoch, key, familyChange))))
            : Encoding.UTF8.GetBytes(Json(new LegacyJoinApproval(Json(family), family.KeyEpoch, key, familyChange))); // Travel Vault's form
        var box = RecipientBox.Seal(join.Member.Keys.Agreement, content, "join-ok/" + invite.InviteId, self.Dialect);
        await _relays.For(family.RelayServer).PublishAsync(invite.JoinTopic!, $"{JoinApprovedPrefix(self.Dialect)}{WireCodec.B64(box)}.{WireCodec.B64(self.Keys.Sign(box))}", cancellationToken);

        pending.RemoveAll(p => p.Member.MemberId == memberId);
        await _settings.SetJsonAsync(Keys.PendingJoins(familyId), pending, cancellationToken);
        await FlushAsync(familyId, cancellationToken);
    }

    public async Task RejectJoinAsync(string familyId, string memberId, CancellationToken cancellationToken = default)
    {
        var (family, self) = await RequireAdminFamilyAsync(familyId, cancellationToken);
        var pending = await PendingJoinsAsync(familyId, cancellationToken);
        if (pending.FirstOrDefault(p => p.Member.MemberId == memberId) is not { } join)
        {
            return;
        }

        var invites = await StoredInvitesAsync(familyId, cancellationToken);
        if (invites.FirstOrDefault(i => i.InviteId == join.InviteId) is { JoinTopic: { } topic })
        {
            var signature = self.Keys.Sign(Encoding.UTF8.GetBytes($"reject|{join.InviteId}|{memberId}"));
            await _relays.For(family.RelayServer).PublishAsync(topic, $"{JoinRejectedPrefix(self.Dialect)}{memberId}.{WireCodec.B64(signature)}", cancellationToken);
            await SetInvitesAsync(familyId, invites.Select(i => i.InviteId == join.InviteId ? i with { Used = true } : i).ToList(), cancellationToken);
        }

        pending.RemoveAll(p => p.Member.MemberId == memberId);
        await _settings.SetJsonAsync(Keys.PendingJoins(familyId), pending, cancellationToken);
    }

    /// <summary>Joiner side: looks for the admin's answer on each invite this phone used.</summary>
    public async Task<JoinOutcome> CheckJoinAsync(string inviteId, CancellationToken cancellationToken = default)
    {
        var outgoing = await _settings.GetJsonAsync<List<OutgoingJoin>>(Keys.OutgoingJoins, cancellationToken) ?? [];
        if (outgoing.FirstOrDefault(o => o.Invite.InviteId == inviteId) is not { } join)
        {
            return await _families.GetAsync(inviteId, cancellationToken) is null ? JoinOutcome.Expired : JoinOutcome.Joined;
        }

        var outcome = await CheckOneJoinAsync(join, cancellationToken);
        if (outcome != JoinOutcome.Waiting)
        {
            outgoing.RemoveAll(o => o.Invite.InviteId == inviteId);
            await _settings.SetJsonAsync(Keys.OutgoingJoins, outgoing, cancellationToken);
        }

        return outcome;
    }

    private async Task<int> CheckOutgoingJoinsAsync(CancellationToken ct)
    {
        var outgoing = await _settings.GetJsonAsync<List<OutgoingJoin>>(Keys.OutgoingJoins, ct) ?? [];
        var joined = 0;
        foreach (var join in outgoing.ToList())
        {
            if (await CheckJoinAsync(join.Invite.InviteId, ct) == JoinOutcome.Joined)
            {
                joined++;
            }
        }

        return joined;
    }

    private async Task<JoinOutcome> CheckOneJoinAsync(OutgoingJoin join, CancellationToken ct)
    {
        var invite = join.Invite;
        var self = Own(SyncDialect.Named(join.Dialect));
        foreach (var message in await _relays.For(invite.RelayServer).FetchAsync(invite.JoinTopic, null, ct))
        {
            if (message.Text.StartsWith(JoinRejectedPrefix(self.Dialect), StringComparison.Ordinal))
            {
                var parts = message.Text[JoinRejectedPrefix(self.Dialect).Length..].Split('.');
                if (parts.Length == 2 && parts[0] == self.MemberId
                    && Signatures.Verify(invite.AdminSigningKey, Encoding.UTF8.GetBytes($"reject|{invite.InviteId}|{self.MemberId}"), WireCodec.FromB64(parts[1])))
                {
                    return JoinOutcome.Rejected;
                }

                continue;
            }

            if (!message.Text.StartsWith(JoinApprovedPrefix(self.Dialect), StringComparison.Ordinal))
            {
                continue;
            }

            var body = message.Text[JoinApprovedPrefix(self.Dialect).Length..].Split('.');
            if (body.Length != 2)
            {
                continue;
            }

            JoinApproval? approval;
            try
            {
                var box = WireCodec.FromB64(body[0]);
                approval = Signatures.Verify(invite.AdminSigningKey, box, WireCodec.FromB64(body[1]))
                    && self.Keys.OpenSealed(box, "join-ok/" + invite.InviteId, self.Dialect) is { } opened
                    ? self.Dialect.CompactJoinApproval
                        ? FromJson<JoinApproval>(Encoding.UTF8.GetString(WireCodec.Gunzip(opened)))
                        : FromJson<LegacyJoinApproval>(Encoding.UTF8.GetString(opened)) is { FamilyChange: { } legacyChange } legacy
                            ? new JoinApproval(legacy.Epoch, legacy.Key, legacyChange)
                            : null
                    : null;
            }
            catch (Exception ex) when (ex is FormatException or InvalidDataException)
            {
                continue;
            }

            if (approval?.FamilyChange is not { } change
                || FromJson<Family>(change.Payload) is not { } family
                || family.Id != invite.FamilyId || change.Id != family.Id || !family.IsActiveMember(self.MemberId))
            {
                continue;
            }

            await SaveKeyAsync(family.Id, approval.Epoch, Convert.FromBase64String(approval.Key), ct);
            await SetDialectAsync(family.Id, self.Dialect, ct);
            await _families.SaveAsync(family, ct);
            await _store.SaveChangeAsync(change, ct);

            Tell(family.Id, $"You joined {family.Name}");
            await _events.PublishAsync(new VaultChange(family.Id, FamilyType, family.Id, FromSync: true), ct);
            return JoinOutcome.Joined;
        }

        return _session.Now > invite.ExpiresAt + TimeSpan.FromDays(1) ? JoinOutcome.Expired : JoinOutcome.Waiting;
    }

    // ------------------------------------------------------------------ removal, rotation, leaving

    /// <summary>Admin removes a member: new key + topic, sealed to each remaining member; the removed phone gets nothing new.</summary>
    public async Task RemoveMemberAsync(string familyId, string memberId, CancellationToken cancellationToken = default)
    {
        var (family, self) = await RequireAdminFamilyAsync(familyId, cancellationToken);
        family.RemoveMember(memberId, self.MemberId, _session.Now);
        await RetireUpgradeInviteAsync(familyId, cancellationToken);
        await RotateAsync(family, cancellationToken);
    }

    /// <summary>
    /// Key rotation: epoch+1 with a fresh random key and topic. The new key is sealed separately to every remaining
    /// member's device key and announced on the OLD topic (where everyone still listens); members switch over.
    /// The removed device can read the announcement's envelope but not the key inside it.
    /// </summary>
    private async Task RotateAsync(Family family, CancellationToken ct)
    {
        var self = await SelfAsync(family.Id, ct);
        var oldTopic = family.RelayTopic;
        var oldEpoch = family.KeyEpoch;
        var oldKey = await CurrentKeyAsync(family, ct);

        family.RotateKeys(self.MemberId);
        var newKey = AeadBox.NewKey();
        await SaveKeyAsync(family.Id, family.KeyEpoch, newKey, ct);
        _session.Stamp(family);
        await _families.SaveAsync(family, ct);

        var familyChange = SignedChange.Create(FamilyType, family.Id, family.Id, family.Version, self.MemberId, Json(family), self.Keys);
        await _store.SaveChangeAsync(familyChange, ct);

        var sealedKeys = family.ActiveMembers
            .Where(m => m.MemberId != self.MemberId && m.AgreementPublicKey.Length > 0)
            .ToDictionary(m => m.MemberId, m => Convert.ToBase64String(RecipientBox.Seal(m.AgreementPublicKey, newKey, RekeyLabel(family.Id, family.KeyEpoch), self.Dialect)));
        // Each announcement carries the signed group record and as many members' sealed keys as fit in one relay
        // message; a big group gets several. A phone acts on the one holding its key and ignores the rest.
        var relay = _relays.For(family.RelayServer);
        foreach (var keys in SplitRekeyKeys(self, family, familyChange, sealedKeys, oldKey))
        {
            var announcement = await EncodeAsync(self, family, Kinds.Rekey, new RekeyBody(family.KeyEpoch, family.RelayTopic, keys, familyChange), ct, oldEpoch, oldKey);
            await relay.PublishAsync(oldTopic, announcement, ct);
        }

        await RememberOldTopicAsync(family.Id, oldTopic, ct);
        await _events.PublishAsync(new VaultChange(family.Id, FamilyType, family.Id, FromSync: true), ct);
    }

    private static List<Dictionary<string, string>> SplitRekeyKeys(GroupSelf self, Family family, SignedChange familyChange, Dictionary<string, string> sealedKeys, byte[] oldKey)
    {
        bool Fits(Dictionary<string, string> keys) => WireCodec.Fits(
            Envelope.Create(family.Id, self.MemberId, 9_999_999_999, HybridTimestamp.Zero, Kinds.Rekey, new RekeyBody(family.KeyEpoch, family.RelayTopic, keys, familyChange)),
            oldKey,
            self.Keys,
            self.Dialect);

        var parts = new List<Dictionary<string, string>>();
        var current = new Dictionary<string, string>();
        foreach (var (memberId, key) in sealedKeys)
        {
            current[memberId] = key;
            if (current.Count > 1 && !Fits(current))
            {
                current.Remove(memberId);
                parts.Add(current);
                current = new Dictionary<string, string> { [memberId] = key };
            }
        }

        parts.Add(current); // also when nobody else is left: the announcement still moves this phone's own record
        return parts;
    }

    private async Task HandleRekeyAsync(Cycle ctx, string topic, Member sender, RekeyBody rekey, CancellationToken ct)
    {
        if (rekey.Epoch <= ctx.Family.KeyEpoch || !rekey.Family.Verify(sender.SigningPublicKey))
        {
            return;
        }

        if (rekey.Keys.TryGetValue(ctx.Self.MemberId, out var sealedKey)
            && ctx.Self.Keys.OpenSealed(Convert.FromBase64String(sealedKey), RekeyLabel(ctx.Family.Id, rekey.Epoch), ctx.Self.Dialect) is { } newKey)
        {
            await SaveKeyAsync(ctx.Family.Id, rekey.Epoch, newKey, ct);
            await ApplyChangeAsync(ctx, rekey.Family, ct);
            await RememberOldTopicAsync(ctx.Family.Id, topic, ct);
            return;
        }

        // No key for us: if the signed family record shows us removed, say so and stop syncing this family.
        if (FromJson<Family>(rekey.Family.Payload) is { } family && family.Id == ctx.Family.Id && family.Find(ctx.Self.MemberId) is { IsActive: false })
        {
            await MarkRemovedAsync(family, ct);
        }
    }

    /// <summary>Leaves a family: tells the others, then deletes this family's data and keys from this phone.</summary>
    public async Task LeaveFamilyAsync(string familyId, CancellationToken cancellationToken = default)
    {
        var family = await _families.GetAsync(familyId, cancellationToken) ?? throw new InvalidOperationException("Not a member of this group.");
        if (Admitted(family) && family.ActiveMembers.Count() > 1 && !await IsRemovedAsync(familyId, cancellationToken))
        {
            var self = await SelfAsync(familyId, cancellationToken);
            family.RemoveMember(self.MemberId, self.MemberId, _session.Now); // throws if this is the last admin
            _session.Stamp(family);
            var change = SignedChange.Create(FamilyType, family.Id, family.Id, family.Version, self.MemberId, Json(family), self.Keys);
            var ctx = new Cycle(family, _relays.For(family.RelayServer), self);
            await PublishAsync(ctx, Kinds.Changes, new ChangesBody([change]), cancellationToken);
        }

        await DeleteFamilyDataAsync(familyId, cancellationToken);
    }

    /// <summary>Removes everything about a family from this phone (after leaving or being removed).</summary>
    public async Task DeleteFamilyDataAsync(string familyId, CancellationToken cancellationToken = default)
    {
        await _families.DeleteEverythingAsync(familyId, cancellationToken);
        ForgetSelf(familyId);
        await _store.DeleteFamilyAsync(familyId, cancellationToken);
        DeleteIncoming(familyId);
        if (DeleteGroupRecords is { } deleteRecords)
        {
            await deleteRecords(familyId, cancellationToken);
        }

        await _events.PublishAsync(new VaultChange(familyId, FamilyType, familyId, FromSync: true), cancellationToken);
    }

    // ------------------------------------------------------------------ helpers

    private async Task AdmitAsync(GroupSelf self, Family family, MemberCard card, StoredInvite invite, CancellationToken ct)
    {
        var keys = card.Keys;
        var added = family.AddMember(
            new Member
            {
                MemberId = card.MemberId,
                DisplayName = string.IsNullOrWhiteSpace(card.DisplayName) ? "Family member" : card.DisplayName.Trim(),
                SigningPublicKey = keys.Signing,
                AgreementPublicKey = keys.Agreement,
                JoinedAt = _session.Now,
            },
            self.MemberId);

        if (added && invite.Upgrade)
        {
            family.SetRole(card.MemberId, MemberRole.Admin, self.MemberId); // everyone in a Use It Before home was equal
        }

        if (!invite.Upgrade)
        {
            var invites = await StoredInvitesAsync(family.Id, ct);
            await SetInvitesAsync(family.Id, invites.Select(i => i.InviteId == invite.InviteId ? i with { Used = true } : i).ToList(), ct);
        }
        if (!added)
        {
            return;
        }

        _session.Stamp(family);
        await _families.SaveAsync(family, ct);
        await _events.PublishAsync(new VaultChange(family.Id, FamilyType, family.Id), ct); // signs + queues the family record
        Tell(family.Id, $"{card.DisplayName} joined {family.Name}");
    }

    private async Task<(Family Family, GroupSelf Self)> RequireAdminFamilyAsync(string familyId, CancellationToken ct)
    {
        var family = await _families.GetAsync(familyId, ct) ?? throw new InvalidOperationException("Not a member of this group.");
        var self = await SelfAsync(familyId, ct);
        return family.IsAdmin(self.MemberId) ? (family, self) : throw new FamilyRuleException("Only a group admin can do this.");
    }

    private Member MeAsMember(GroupSelf self) => new()
    {
        MemberId = self.MemberId,
        DisplayName = self.DisplayName,
        SigningPublicKey = self.Keys.Public.Signing,
        AgreementPublicKey = self.Keys.Public.Agreement,
        JoinedAt = _session.Now,
    };

    private async Task<List<StoredInvite>> StoredInvitesAsync(string familyId, CancellationToken ct) =>
        await _settings.GetJsonAsync<List<StoredInvite>>(Keys.Invites(familyId), ct) ?? [];

    private async Task AddStoredInviteAsync(string familyId, StoredInvite invite, CancellationToken ct)
    {
        var invites = (await StoredInvitesAsync(familyId, ct)).Where(i => i.ExpiresAt > _session.Now - TimeSpan.FromDays(7)).ToList();
        invites.Add(invite);
        await SetInvitesAsync(familyId, invites, ct);
    }

    private Task SetInvitesAsync(string familyId, List<StoredInvite> invites, CancellationToken ct) => _settings.SetJsonAsync(Keys.Invites(familyId), invites, ct);

    private async Task RememberOldTopicAsync(string familyId, string topic, CancellationToken ct)
    {
        var old = await _settings.GetJsonAsync<List<OldTopic>>(Keys.OldTopics(familyId), ct) ?? [];
        old.RemoveAll(o => o.Topic == topic);
        old.Add(new OldTopic(topic, _session.Now + _options.OldTopicKeptFor));
        await _settings.SetJsonAsync(Keys.OldTopics(familyId), old, ct);
    }

    /// <summary>Proof of holding the invite secret, bound to the joiner's keys (HMAC-SHA256).</summary>
    private static string Proof(byte[] joinSecret, MemberCard card) =>
        Convert.ToBase64String(HMACSHA256.HashData(joinSecret, Encoding.UTF8.GetBytes($"{card.MemberId}|{card.SigningKey}|{card.AgreementKey}")));

    private static string RekeyLabel(string familyId, int epoch) => $"rekey/{familyId}/{epoch}";

    private sealed record JoinRequest(string InviteId, MemberCard Member, string Proof);

    /// <summary>Sent to an approved joiner, sealed to its device and gzipped. The group is read from the signed change.</summary>
    private sealed record JoinApproval(int Epoch, string Key, SignedChange FamilyChange);

    /// <summary>Travel Vault's approval (not compressed, and the group also as plain JSON).</summary>
    private sealed record LegacyJoinApproval(string Family, int Epoch, string Key, SignedChange? FamilyChange);
}
