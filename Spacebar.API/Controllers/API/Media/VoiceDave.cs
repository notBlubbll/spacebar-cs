// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of discord-oss 5ca66ac src/webrtc/dave/{DaveSession,Mls,Tls}.ts and opcodes/Dave.ts.
//
// DAVE (Discord Audio Video Encryption) is an MLS (RFC 9420) group keyed per voice channel. The
// voice gateway is an *external sender*: it never decrypts media (the SFU relays ciphertext, and
// each client holds the group secrets) but it does broker group membership — it proposes adds and
// removes, validates client commits, announces transitions and tracks epochs.
//
// Crypto boundary (see .opencode-findings/voice-implementation.md): everything the pinned gateway
// does is ported, including the one signature it makes — an ECDSA P-256 signature over each
// external proposal's FramedContentTBS — using System.Security.Cryptography.ECDsa (the same
// prime256v1 curve and SHA-256 digest Node's crypto.sign produces). What this does NOT contain is
// an MLS *client*: tree hashing, HPKE welcome encryption and per-epoch key derivation are done by
// the clients. Upstream does not verify commit signatures either (readCommitMessage is structural),
// so parity holds; see "Where DAVE handling stops" in the findings file.
//
// External dependency for real media interop: discord/libdave (its MLS client and frame
// encryptor) on top of mlspp (HashRatchet / epoch exporter). Upstream gateway source has no
// such dependency: src/webrtc/dave/DaveSession.ts:4 imports only ./Mls, Mls.ts:143-179 is the
// ExternalSender, and package.json lists @spacebarchat/pion-webrtc (line 61) but no mlspp/libdave.
using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;

namespace Spacebar.Server;

/// <summary>Port of dave/Tls.ts: a big-endian TLS-variant reader and the matching writers.</summary>
internal sealed class MlsReader(ReadOnlyMemory<byte> buffer)
{
    internal int Offset;
    internal ReadOnlyMemory<byte> Buffer { get; } = buffer;
    internal int Remaining => Buffer.Length - Offset;

    internal ReadOnlyMemory<byte> Bytes(int length)
    {
        if (length < 0 || Offset + length > Buffer.Length) throw new InvalidDataException("TLS read out of bounds");
        var out_ = Buffer.Slice(Offset, length);
        Offset += length;
        return out_;
    }
    internal byte U8() => Bytes(1).Span[0];
    internal ushort U16() => BinaryPrimitives.ReadUInt16BigEndian(Bytes(2).Span);
    internal uint U32() => BinaryPrimitives.ReadUInt32BigEndian(Bytes(4).Span);
    internal ulong U64() => BinaryPrimitives.ReadUInt64BigEndian(Bytes(8).Span);
    internal ulong Varint()
    {
        if (Offset >= Buffer.Length) throw new InvalidDataException("TLS read out of bounds");
        int prefix = Buffer.Span[Offset] >> 6;
        if (prefix == 0) return (ulong)(U8() & 0x3f);
        if (prefix == 1) return (ulong)(U16() & 0x3fff);
        if (prefix == 2) return U32() & 0x3fffffffu;
        throw new InvalidDataException("Invalid MLS varint prefix");
    }
    internal ReadOnlyMemory<byte> Opaque() => Bytes(checked((int)Varint()));
    internal T[] Vector<T>(Func<MlsReader, T> read)
    {
        var reader = new MlsReader(Opaque());
        var items = new List<T>();
        while (reader.Remaining > 0) items.Add(read(reader));
        return [.. items];
    }
    internal byte[] Since(int start) => Buffer.Slice(start, Offset - start).ToArray();
}

internal static class MlsTls
{
    internal static byte[] U8(byte value) => [value];
    internal static byte[] U16(ushort value) { var o = new byte[2]; BinaryPrimitives.WriteUInt16BigEndian(o, value); return o; }
    internal static byte[] U32(uint value) { var o = new byte[4]; BinaryPrimitives.WriteUInt32BigEndian(o, value); return o; }
    internal static byte[] U64(ulong value) { var o = new byte[8]; BinaryPrimitives.WriteUInt64BigEndian(o, value); return o; }
    internal static byte[] Varint(int value) =>
        value < 0x40 ? [(byte)value] : value < 0x4000 ? U16((ushort)(value | 0x4000)) : value < 0x40000000 ? U32((uint)(value | 0x80000000)) : throw new InvalidDataException("Value too large for an MLS varint");
    internal static byte[] Opaque(byte[] data) => [.. Varint(data.Length), .. data];
    internal static byte[] Opaque(string data) => Opaque(System.Text.Encoding.UTF8.GetBytes(data));
    internal static byte[] Vector(params byte[][] items) => Opaque([.. items.SelectMany(i => i)]);
    internal static byte[] Concat(params byte[][] parts) => [.. parts.SelectMany(p => p)];
}

/// <summary>Port of dave/Mls.ts constants and the two structural parsers. No signature verification:
/// the pinned gateway reads a commit's structure only (readCommitMessage) and so does this.</summary>
internal static class Mls
{
    internal const ushort MlsVersion10 = 1;
    internal const ushort CipherSuiteP256Aes128GcmSha256P256 = 2;
    internal const ushort WireFormatPublicMessage = 1, WireFormatWelcome = 3, WireFormatKeyPackage = 5;
    internal const byte SenderTypeMember = 1, SenderTypeExternal = 2;
    internal const byte ContentTypeProposal = 2, ContentTypeCommit = 3;
    internal const ushort ProposalTypeAdd = 1, ProposalTypeRemove = 3;

    internal sealed record KeyPackage(byte[] Raw, ushort CipherSuite, byte[] Identity, byte[] SignatureKey, byte LeafSource, ulong NotBefore, ulong NotAfter);

    private static (byte[] signatureKey, byte[] identity, byte source, ulong notBefore, ulong notAfter) ReadLeafNode(MlsReader reader)
    {
        reader.Opaque();
        var signatureKey = reader.Opaque().ToArray();
        if (reader.U16() != 1) throw new InvalidDataException("Unsupported MLS credential type");
        var identity = reader.Opaque().ToArray();
        // Capabilities: versions, cipher_suites, extensions, proposals, credentials.
        for (int i = 0; i < 5; i++) reader.Opaque();
        byte source = reader.U8();
        ulong notBefore = 0, notAfter = 0;
        if (source == 1) { notBefore = reader.U64(); notAfter = reader.U64(); } // Lifetime
        else if (source == 3) reader.Opaque(); // parent_hash
        else if (source != 2) throw new InvalidDataException("Invalid leaf node source " + source);
        reader.Opaque(); // extensions
        reader.Opaque(); // signature
        return (signatureKey, identity, source, notBefore, notAfter);
    }

    private static KeyPackage ReadKeyPackage(MlsReader reader)
    {
        int start = reader.Offset;
        if (reader.U16() != MlsVersion10) throw new InvalidDataException("Unsupported MLS version");
        var cipherSuite = reader.U16();
        reader.Opaque();
        var (signatureKey, identity, source, notBefore, notAfter) = ReadLeafNode(reader);
        reader.Opaque();
        reader.Opaque();
        return new(reader.Since(start), cipherSuite, identity, signatureKey, source, notBefore, notAfter);
    }

    /// <summary>parseKeyPackageMessage: a bare KeyPackage or a framed one (version+wire-format header).</summary>
    internal static KeyPackage ParseKeyPackageMessage(byte[] data)
    {
        var reader = new MlsReader(data);
        if (data.Length >= 4 && BinaryPrimitives.ReadUInt16BigEndian(data) == MlsVersion10 && BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(2)) == WireFormatKeyPackage) reader.Bytes(4);
        return ReadKeyPackage(reader);
    }

    internal sealed record CommitMessage(byte[] Raw, byte[] GroupId, ulong Epoch, byte SenderType, int SenderIndex, byte[][] ProposalRefs, int InlineProposals);

    private static (byte[]? reference, ushort inline) ReadProposalOrRef(MlsReader reader)
    {
        byte type = reader.U8();
        if (type == 2) return (reader.Opaque().ToArray(), 0);
        if (type != 1) throw new InvalidDataException("Invalid ProposalOrRef type " + type);
        var proposalType = reader.U16();
        if (proposalType == ProposalTypeAdd) ReadKeyPackage(reader);
        else if (proposalType == ProposalTypeRemove) reader.U32();
        else throw new InvalidDataException("Unsupported inline proposal type " + proposalType);
        return (null, proposalType);
    }

    internal static CommitMessage ReadCommitMessage(MlsReader reader)
    {
        int start = reader.Offset;
        if (reader.U16() != MlsVersion10) throw new InvalidDataException("Commit must be an MLS 1.0 PublicMessage");
        if (reader.U16() != WireFormatPublicMessage) throw new InvalidDataException("Commit must be an MLS 1.0 PublicMessage");
        var groupId = reader.Opaque().ToArray();
        var epoch = reader.U64();
        var senderType = reader.U8();
        var senderIndex = senderType is SenderTypeMember or SenderTypeExternal ? (int)reader.U32() : -1;
        reader.Opaque();
        if (reader.U8() != ContentTypeCommit) throw new InvalidDataException("Expected a commit");
        var proposals = reader.Vector(ReadProposalOrRef);
        if (reader.U8() == 1) { ReadLeafNode(reader); reader.Opaque(); }
        reader.Opaque();
        reader.Opaque();
        if (senderType == SenderTypeMember) reader.Opaque();
        return new(reader.Since(start), groupId, epoch, senderType, senderIndex,
            [.. proposals.Where(p => p.reference is not null).Select(p => p.reference!)], proposals.Count(p => p.inline != 0));
    }

    // refHash: SHA-256 over opaque(label) || opaque(value)
    private static byte[] RefHash(string label, byte[] value) => SHA256.HashData(MlsTls.Concat(MlsTls.Opaque(label), MlsTls.Opaque(value)));
    internal static byte[] KeyPackageRef(byte[] keyPackage) => RefHash("MLS 1.0 KeyPackage Reference", keyPackage);
    internal static byte[] ProposalRef(byte[] wireFormat, byte[] content, byte[] auth) => RefHash("MLS 1.0 Proposal Reference", MlsTls.Concat(wireFormat, content, auth));

    /// <summary>Splits an MLS Welcome into the targeted subset each welcomed member needs: the same
    /// encrypted group info and only that member's EncryptedGroupSecrets (matched by KeyPackageRef).
    /// Falls back to the whole welcome for a single recipient or bytes that are not a parseable
    /// multi-recipient Welcome, so a test stub or an unexpected encoding is never dropped.</summary>
    internal static Dictionary<string, byte[]> SplitWelcome(byte[] welcome, IReadOnlyDictionary<string, byte[]> keyPackages)
    {
        var whole = keyPackages.Keys.ToDictionary(user => user, _ => welcome, StringComparer.Ordinal);
        try
        {
            var reader = new MlsReader(welcome);
            var version = reader.U16();
            var cipherSuite = reader.U16();
            if (version != MlsVersion10) return whole;
            var secrets = reader.Opaque();
            var groupInfo = reader.Opaque().ToArray();
            if (reader.Remaining != 0) return whole;
            var byRef = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (user, package) in keyPackages) byRef[Convert.ToHexString(KeyPackageRef(package))] = user;
            var secretsReader = new MlsReader(secrets);
            var split = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            while (secretsReader.Remaining > 0)
            {
                int start = secretsReader.Offset;
                var reference = secretsReader.Opaque();
                secretsReader.Opaque();
                if (!byRef.TryGetValue(Convert.ToHexString(reference.Span), out var user)) return whole;
                split[user] = MlsTls.Concat(MlsTls.U16(version), MlsTls.U16(cipherSuite), MlsTls.Vector(secretsReader.Since(start)), MlsTls.Opaque(groupInfo));
            }
            return split.Count == keyPackages.Count && split.Count > 1 ? split : whole;
        }
        catch (InvalidDataException) { return whole; }
    }
}

/// <summary>Port of ExternalSender (Mls.ts): the gateway's own P-256 identity, which signs every
/// external proposal. One per process, like upstream's module-level instance.</summary>
internal sealed class MlsExternalSender
{
    private readonly ECDsa privateKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    internal byte[] PublicKey { get; }
    internal byte[] Identity { get; } = System.Text.Encoding.UTF8.GetBytes("spacebar-voice-gateway");

    internal MlsExternalSender()
    {
        // Uncompressed point: 0x04 || X || Y, exactly what Node's jwk x/y export concatenates to.
        var parameters = privateKey.ExportParameters(false);
        PublicKey = [0x04, .. parameters.Q.X!, .. parameters.Q.Y!];
    }

    internal byte[] Package => MlsTls.Concat(MlsTls.Opaque(PublicKey), MlsTls.U16(1), MlsTls.Opaque(Identity));

    private byte[] Sign(string label, byte[] content) =>
        privateKey.SignData(MlsTls.Concat(MlsTls.Opaque("MLS 1.0 " + label), MlsTls.Opaque(content)),
            HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

    /// <summary>Builds one external proposal and its reference hash. Signature format is the
    /// ASN.1 DER ECDSA-Sig-Value (Rfc3279DerSequence), which is what mlspp/OpenSSL verify (and
    /// what libdave's own leaf signatures use). A raw r||s (IEEE P1363) signature, Node's default,
    /// is rejected by mlspp with "Message signature failed to verify".</summary>
    private (byte[] Message, byte[] Ref) Proposal(byte[] groupId, ulong epoch, byte[] proposal)
    {
        var content = MlsTls.Concat(MlsTls.Opaque(groupId), MlsTls.U64(epoch), MlsTls.U8(Mls.SenderTypeExternal), MlsTls.U32(0),
            MlsTls.Opaque(Array.Empty<byte>()), MlsTls.U8(Mls.ContentTypeProposal), proposal);
        var wireFormat = MlsTls.U16(Mls.WireFormatPublicMessage);
        var auth = MlsTls.Opaque(Sign("FramedContentTBS", MlsTls.Concat(MlsTls.U16(Mls.MlsVersion10), wireFormat, content)));
        return (MlsTls.Concat(MlsTls.U16(Mls.MlsVersion10), wireFormat, content, auth), Mls.ProposalRef(wireFormat, content, auth));
    }

    internal (byte[] Message, byte[] Ref) Add(byte[] groupId, ulong epoch, byte[] keyPackage) =>
        Proposal(groupId, epoch, MlsTls.Concat(MlsTls.U16(Mls.ProposalTypeAdd), keyPackage));

    internal (byte[] Message, byte[] Ref) Remove(byte[] groupId, ulong epoch, int leafIndex) =>
        Proposal(groupId, epoch, MlsTls.Concat(MlsTls.U16(Mls.ProposalTypeRemove), MlsTls.U32((uint)leafIndex)));
}

/// <summary>A pending add/remove proposal the gateway has issued and the clients it has been sent to.</summary>
internal sealed record MlsPendingProposal(byte[] Reference, byte[] Message, string UserId, bool IsAdd, int? Leaf, HashSet<string> SentTo);

internal sealed partial class VoiceEndpoint
{
    private const int DaveProtocolVersion = 1;
    private const int TransitionTimeoutMs = 3000;

    /// <summary>Port of DaveSession.ts: one per voice room (channel), created only once a session
    /// negotiates dave_protocol_version &gt; 0, discarded when the last member leaves.</summary>
    private sealed class DaveSession
    {
        internal readonly byte[] GroupId;
        internal readonly string RoomId;
        private readonly Dictionary<string, VoiceSession> sockets = new(StringComparer.Ordinal);
        private readonly Dictionary<string, byte[]> keyPackages = new(StringComparer.Ordinal);
        private readonly List<string?> leaves = [];
        private ulong epoch;
        private bool established;
        private readonly List<MlsPendingProposal> proposals = [];
        private readonly Dictionary<int, HashSet<string>> transitions = [];
        private int nextTransitionId = 1;
        internal readonly VoiceEndpoint Endpoint;
        internal readonly MlsExternalSender ExternalSender;
        // Upstream is a single-threaded Node process, so every DaveSession mutation is implicitly
        // serialized. Here each voice connection runs its own socket loop, and two key packages
        // arriving together raced in Update() (the same member proposed twice) and in the shared
        // proposal list (a null element in MlsTls.Concat). One async gate per group restores the
        // upstream ordering without blocking the other rooms.
        private readonly SemaphoreSlim gate = new(1, 1);

        internal async Task Serialize(Func<Task> action)
        {
            await gate.WaitAsync();
            try { await action(); }
            finally { gate.Release(); }
        }

        internal DaveSession(VoiceEndpoint endpoint, string roomId, string channelId, MlsExternalSender externalSender)
        { Endpoint = endpoint; RoomId = roomId; GroupId = MlsTls.U64((ulong)long.Parse(channelId, System.Globalization.CultureInfo.InvariantCulture)); ExternalSender = externalSender; }

        internal int MemberCount => Members().Length;
        private string[] Members()
        {
            var list = new List<string>();
            foreach (var userId in leaves) if (userId is not null && sockets.ContainsKey(userId)) list.Add(userId);
            return [.. list];
        }

        private Task Send(string userId, int op, byte[] payload) => sockets.TryGetValue(userId, out var s) ? Endpoint.SendBinary(s, op, payload, CancellationToken.None) : Task.CompletedTask;
        private Task SendJson(string userId, int op, object d) => sockets.TryGetValue(userId, out var s) ? Endpoint.Notify(s, op, d, CancellationToken.None) : Task.CompletedTask;

        /// <summary>Announce (SelectProtocol.ts): register the socket, then send the gateway's external
        /// sender package (opcode 25, binary) so clients can verify our proposals.</summary>
        internal async Task Join(VoiceSession socket)
        {
            sockets[socket.UserId.ToString(System.Globalization.CultureInfo.InvariantCulture)] = socket;
            await Endpoint.SendBinary(socket, 25, ExternalSender.Package, CancellationToken.None);
        }

        internal void Rebind(string userId, VoiceSession from, VoiceSession to)
        {
            if (sockets.TryGetValue(userId, out var current) && ReferenceEquals(current, from)) sockets[userId] = to;
        }

        /// <summary>VoiceSessions.end -> leave: drop the member, revoke its pending add, and when the
        /// group becomes empty delete it; otherwise re-propose for the remaining members.</summary>
        internal async Task Leave(string userId, VoiceSession? socket)
        {
            if (socket is not null && sockets.TryGetValue(userId, out var current) && !ReferenceEquals(current, socket)) return;
            sockets.Remove(userId);
            keyPackages.Remove(userId);
            foreach (var waiting in transitions.Values) waiting.Remove(userId);
            FlushTransitions();
            if (sockets.Count == 0)
            {
                // Execute removes the transition, so snapshot the keys first.
                foreach (var id in transitions.Keys.ToArray()) Execute(id);
                Endpoint.daveSessions.Remove(RoomId);
                return;
            }
            var revoked = proposals.Where(p => p.IsAdd && p.UserId == userId).ToArray();
            foreach (var p in revoked) proposals.Remove(p);
            await Revoke(revoked);
            if (!established) return;
            if (Members().Length <= 1) await Reset();
            await Update();
        }

        /// <summary>Only one member left: start a fresh epoch so it re-keys alone (reset).</summary>
        private async Task Reset()
        {
            var sole = Members().FirstOrDefault();
            established = false; epoch = 0; leaves.Clear(); proposals.Clear();
            if (sole is null) return;
            // Keep the sole member's key package: the fresh epoch still needs it proposed, and the
            // client only sends op 26 once per join.
            await SendJson(sole, 24, new { protocol_version = DaveProtocolVersion, epoch = 1 });
            await SendJson(sole, 21, new { protocol_version = DaveProtocolVersion, transition_id = 0 });
        }

        /// <summary>onKeyPackage: validate the structure the pinned gateway validates (ciphersuite,
        /// leaf identity == authenticated user), store it and propose the member's addition.</summary>
        internal async Task OnKeyPackage(VoiceSession socket, byte[] data)
        {
            var keyPackage = Mls.ParseKeyPackageMessage(data);
            if (keyPackage.CipherSuite != Mls.CipherSuiteP256Aes128GcmSha256P256) throw new InvalidDataException($"Unexpected ciphersuite {keyPackage.CipherSuite}");
            // The key package lifetime must span the maximum allowed time (RFC 9420 / DAVE). A
            // leaf parsed with a non-key-package source is tolerated structurally, as upstream's
            // readKeyPackage does not reject it either.
            if (keyPackage.LeafSource == 1 && (keyPackage.NotBefore != 0 || keyPackage.NotAfter != ulong.MaxValue))
                throw new InvalidDataException("Key package lifetime must span the maximum allowed time");
            string userId = socket.UserId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (keyPackage.Identity.Length != 8 || BinaryPrimitives.ReadUInt64BigEndian(keyPackage.Identity).ToString(System.Globalization.CultureInfo.InvariantCulture) != userId)
                throw new InvalidDataException("Key package identity does not match the authenticated user");
            sockets[userId] = socket;
            keyPackages[userId] = keyPackage.Raw;
            Console.WriteLine($"[DAVE/{RoomId}] keypackage user={userId} kp={keyPackages.Count} established={established} epoch={epoch}");
            var stale = proposals.Where(p => p.IsAdd && p.UserId == userId).ToArray();
            foreach (var p in stale) proposals.Remove(p);
            await Revoke(stale);
            await Update();
        }

        /// <summary>update: propose every pending key package not yet proposed; before the group is
        /// established each proposal goes to every *other* key holder, after it to all members.</summary>
        private async Task Update()
        {
            if (!established)
            {
                var proposed = new HashSet<string>(proposals.Select(p => p.UserId), StringComparer.Ordinal);
                foreach (var (userId, keyPackage) in keyPackages)
                    if (!proposed.Contains(userId))
                    {
                        var (message, reference) = ExternalSender.Add(GroupId, epoch, keyPackage);
                        proposals.Add(new(reference, message, userId, true, null, []));
                    }
                foreach (var recipient in keyPackages.Keys.ToArray())
                {
                    var unsent = proposals.Where(p => p.UserId != recipient && !p.SentTo.Contains(recipient)).ToArray();
                    if (unsent.Length == 0) continue;
                    foreach (var p in unsent) p.SentTo.Add(recipient);
                    Console.WriteLine($"[DAVE/{RoomId}] proposal to {recipient} n={unsent.Length}");
                    await Send(recipient, 27, EncodeAppend(unsent));
                }
                return;
            }
            var fresh = new List<MlsPendingProposal>();
            var proposedRemovals = new HashSet<int?>(proposals.Where(p => !p.IsAdd).Select(p => p.Leaf));
            var proposedAdds = new HashSet<string>(proposals.Where(p => p.IsAdd).Select(p => p.UserId), StringComparer.Ordinal);
            foreach (var (userId, leafIndex) in leaves.Select((u, i) => (u, i)))
            {
                if (userId is null || proposedRemovals.Contains(leafIndex)) continue;
                if (sockets.ContainsKey(userId) && !keyPackages.ContainsKey(userId)) continue;
                var (message, reference) = ExternalSender.Remove(GroupId, epoch, leafIndex);
                fresh.Add(new(reference, message, userId, false, leafIndex, []));
            }
            foreach (var (userId, keyPackage) in keyPackages)
            {
                if (proposedAdds.Contains(userId)) continue;
                var (message, reference) = ExternalSender.Add(GroupId, epoch, keyPackage);
                fresh.Add(new(reference, message, userId, true, null, []));
            }
            if (fresh.Count == 0) return;
            proposals.AddRange(fresh);
            var recipients = Members();
            foreach (var p in fresh) foreach (var r in recipients) p.SentTo.Add(r);
            await Broadcast(recipients, EncodeAppend(fresh));
        }

        /// <summary>onCommitWelcome: the structural validation the pinned gateway performs before
        /// accepting a client's commit: group, epoch, sender index, no inline proposals, and every
        /// referenced proposal must be one we issued.</summary>
        internal async Task OnCommitWelcome(VoiceSession socket, byte[] data)
        {
            var reader = new MlsReader(data);
            var commit = Mls.ReadCommitMessage(reader);
            var welcome = reader.Buffer.Slice(reader.Offset).ToArray();
            string userId = socket.UserId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!commit.GroupId.AsSpan().SequenceEqual(GroupId)) throw new InvalidDataException("Commit is for another group");
            if (commit.Epoch != epoch) { Console.Error.WriteLine($"[DAVE/{RoomId}] ignoring commit from {userId} for epoch {commit.Epoch}, current epoch is {epoch}"); return; }
            if (commit.SenderType != Mls.SenderTypeMember) throw new InvalidDataException("Commit sender must be a member");
            if (!established)
            {
                if (commit.SenderIndex != 0) throw new InvalidDataException("Commit sender does not match the authenticated user");
            }
            else if (commit.SenderIndex < 0 || commit.SenderIndex >= leaves.Count || leaves[commit.SenderIndex] != userId)
                throw new InvalidDataException("Commit sender does not match the authenticated user");
            if (commit.InlineProposals > 0) throw new InvalidDataException("Commit contains inline proposals");
            if (!established && leaves.Count == 0 && !keyPackages.ContainsKey(userId)) throw new InvalidDataException("Committer has no pending group");

            // Voice Gateway Commit Validity (DAVE protocol): one or more references, no duplicates,
            // only proposals issued in this epoch, every unrevoked proposal referenced, and a
            // welcome whenever the commit adds members. Invalid commits are refused, not broadcast.
            if (commit.ProposalRefs.Length == 0) { Console.Error.WriteLine($"[DAVE/{RoomId}] ignoring commit from {userId} with no proposal references"); return; }
            if (commit.ProposalRefs.Select(Convert.ToHexString).Distinct(StringComparer.Ordinal).Count() != commit.ProposalRefs.Length)
            { Console.Error.WriteLine($"[DAVE/{RoomId}] ignoring commit from {userId} with duplicate proposal references"); return; }
            var applied = commit.ProposalRefs.Select(reference => proposals.FirstOrDefault(p => p.Reference.AsSpan().SequenceEqual(reference))).ToArray();
            if (applied.Any(p => p is null)) { Console.Error.WriteLine($"[DAVE/{RoomId}] ignoring commit from {userId} with unknown proposals"); return; }
            if (proposals.Any(p => p.SentTo.Contains(userId) && !commit.ProposalRefs.Any(reference => p.Reference.AsSpan().SequenceEqual(reference))))
            { Console.Error.WriteLine($"[DAVE/{RoomId}] ignoring commit from {userId} that omits unrevoked proposals"); return; }
            if (applied.Any(p => p is { IsAdd: true }) && welcome.Length == 0)
            { Console.Error.WriteLine($"[DAVE/{RoomId}] ignoring commit from {userId} that adds members without a welcome"); return; }

            var previousMembers = established ? Members() : [userId];
            var nextLeaves = established ? new List<string?>(this.leaves) : [userId];
            foreach (var p in applied) if (p is { IsAdd: false }) nextLeaves[p.Leaf!.Value] = null;
            var added = new List<string>();
            var addedKeyPackages = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var p in applied)
            {
                if (p is not { IsAdd: true }) continue;
                int blank = nextLeaves.IndexOf(null);
                if (blank == -1) nextLeaves.Add(p.UserId); else nextLeaves[blank] = p.UserId;
                added.Add(p.UserId);
                if (keyPackages.Remove(p.UserId, out var addedPackage)) addedKeyPackages[p.UserId] = addedPackage;
            }
            while (nextLeaves.Count > 0 && nextLeaves[^1] is null) nextLeaves.RemoveAt(nextLeaves.Count - 1);
            if (!established) keyPackages.Remove(userId);
            this.leaves.Clear(); this.leaves.AddRange(nextLeaves);
            epoch += 1; established = true; proposals.Clear();

            int transitionId = nextTransitionId;
            nextTransitionId = (nextTransitionId % 0xffff) + 1;
            transitions[transitionId] = [.. Members()];
            _ = ExecuteAfter(transitionId, TransitionTimeoutMs);
            await Broadcast(previousMembers.Where(id => sockets.ContainsKey(id) && !added.Contains(id)), MlsTls.Concat(MlsTls.U16((ushort)transitionId), commit.Raw), 29);
            if (welcome.Length > 0)
            {
                // A Welcome carries one group-info blob plus one encrypted secret per new member.
                // Send each welcomed member only its own secret (whole welcome as a safe fallback).
                var targeted = addedKeyPackages.Count == added.Count ? Mls.SplitWelcome(welcome, addedKeyPackages) : null;
                foreach (var addedUser in added)
                    await Send(addedUser, 30, MlsTls.Concat(MlsTls.U16((ushort)transitionId), targeted?.GetValueOrDefault(addedUser) ?? welcome));
            }
            await Update();
        }

        /// <summary>onReadyForTransition (opcode 23).</summary>
        internal void OnReadyForTransition(string userId, int transitionId)
        {
            if (!transitions.TryGetValue(transitionId, out var waiting)) return;
            waiting.Remove(userId);
            FlushTransitions();
        }

        /// <summary>onInvalidCommitWelcome (opcode 31): the client could not process the welcome, so
        /// drop its key package and, in an established group, propose its removal.</summary>
        internal async Task OnInvalidCommitWelcome(string userId, int transitionId)
        {
            // Only a transition this gateway announced can be reported invalid; a stale or unknown
            // id is a no-op (it must not remove the member's key package).
            if (!transitions.TryGetValue(transitionId, out var waiting) || !waiting.Remove(userId)) return;
            FlushTransitions();
            keyPackages.Remove(userId);
            if (!established) return;
            int leaf = leaves.IndexOf(userId);
            if (leaf < 0) return;
            if (proposals.Any(p => !p.IsAdd && p.Leaf == leaf)) return;
            var (message, reference) = ExternalSender.Remove(GroupId, epoch, leaf);
            var recipients = Members().Where(id => id != userId).ToArray();
            var proposal = new MlsPendingProposal(reference, message, userId, false, leaf, [.. recipients]);
            proposals.Add(proposal);
            await Broadcast(recipients, EncodeAppend([proposal]));
        }

        private void FlushTransitions()
        {
            foreach (var id in transitions.Where(kv => kv.Value.Count == 0).Select(kv => kv.Key).ToArray()) Execute(id);
        }

        /// <summary>execute: once every member is ready (or the timeout fires) tell all of them to
        /// switch epochs (opcode 22), then fire the transition listeners (keyframe refresh).</summary>
        private void Execute(int transitionId)
        {
            if (!transitions.Remove(transitionId)) return;
            foreach (var userId in Members()) SendJson(userId, 22, new { transition_id = transitionId });
            Endpoint.OnTransitionExecuted?.Invoke(RoomId);
        }

        private async Task ExecuteAfter(int transitionId, int delay)
        {
            try { await Task.Delay(delay); } catch { return; }
            await gate.WaitAsync();
            try { Execute(transitionId); }
            finally { gate.Release(); }
        }

        private byte[] EncodeAppend(IReadOnlyList<MlsPendingProposal> items) => MlsTls.Concat(MlsTls.U8(0), MlsTls.Vector([.. items.Select(p => p.Message)]));
        private byte[] EncodeRevoke(byte[][] refs) => MlsTls.Concat(MlsTls.U8(1), MlsTls.Vector([.. refs.Select(MlsTls.Opaque)]));

        private async Task Revoke(MlsPendingProposal[] items)
        {
            foreach (var p in items)
                foreach (var recipient in p.SentTo)
                    await Send(recipient, 27, EncodeRevoke([p.Reference]));
        }

        private async Task Broadcast(IEnumerable<string> userIds, byte[] payload, int op = 27)
        {
            foreach (var userId in userIds) await Send(userId, op, payload);
        }
    }

    // One DAVE group per voice room; a P-256 external sender shared by all of them.
    private readonly Dictionary<string, DaveSession> daveSessions = new(StringComparer.Ordinal);
    private readonly MlsExternalSender externalSender = new();
    internal event Action<string>? OnTransitionExecuted;

    /// <summary>How many DAVE groups are live (upstream DaveSession.count, reported as dave_sessions).</summary>
    internal int DaveSessionCount => daveSessions.Count;

    /// <summary>The endpoint's DAVE facade (DaveSession.get/find + per-session entry points).
    /// The SFU path keys the group by the Pion room id. The two-peer fallback has no SFU client,
    /// so the same group is keyed by the channel (or the Go Live stream id), which is what
    /// upstream uses as voiceRoomId when a media server is present.</summary>
    private sealed class DaveFacade(VoiceEndpoint endpoint)
    {
        private static string Room(VoiceSession s) => s.PionClient?.RoomId ?? (s.Type == VoiceSessionType.Stream ? s.ServerId : s.ChannelId).ToString(System.Globalization.CultureInfo.InvariantCulture);
        private VoiceEndpoint.DaveSession? Find(VoiceSession s) => s.DaveVersion > 0 ? endpoint.FindDave(Room(s)) : null;

        /// <summary>SelectProtocol.ts announce: `if (daveVersion > 0) DaveSession.get(voiceRoomId, channelId).join(socket)`.</summary>
        internal Task Join(VoiceSession s)
        {
            if (s.DaveVersion <= 0) return Task.CompletedTask;
            var room = Room(s);
            if (!endpoint.daveSessions.TryGetValue(room, out var session))
            {
                // Group id is the channel id (upstream tls.u64(channel_id)). A Go Live stream's
                // upstream channel_id is streamId-1; natively the row stores the real channel.
                var channel = s.ChannelId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                endpoint.daveSessions[room] = session = new(endpoint, room, channel, endpoint.externalSender);
            }
            return session.Serialize(() => session.Join(s));
        }
        internal void Rebind(VoiceSession from, VoiceSession to)
        {
            if (!endpoint.daveSessions.TryGetValue(Room(to), out var session)) return;
            var userId = from.UserId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            _ = session.Serialize(() => { session.Rebind(userId, from, to); return Task.CompletedTask; });
        }
        internal Task Leave(VoiceSession s) => Find(s) is { } session
            ? session.Serialize(() => session.Leave(s.UserId.ToString(System.Globalization.CultureInfo.InvariantCulture), s))
            : Task.CompletedTask;
        internal Task OnKeyPackage(VoiceSession s, byte[] data) => Find(s) is { } session
        ? session.Serialize(() => session.OnKeyPackage(s, data))
        : Task.CompletedTask;
        internal Task OnCommitWelcome(VoiceSession s, byte[] data) => Find(s) is { } session
            ? session.Serialize(() => session.OnCommitWelcome(s, data))
            : Task.CompletedTask;
        internal void OnReadyForTransition(VoiceSession s, int transitionId)
        {
            if (Find(s) is not { } session) return;
            var userId = s.UserId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            _ = session.Serialize(() => { session.OnReadyForTransition(userId, transitionId); return Task.CompletedTask; });
        }
        internal void OnInvalidCommitWelcome(VoiceSession s, int transitionId)
        {
            if (Find(s) is not { } session) return;
            var userId = s.UserId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            _ = session.Serialize(() => session.OnInvalidCommitWelcome(userId, transitionId));
        }
    }
    private VoiceEndpoint.DaveSession? FindDave(string roomId) => daveSessions.GetValueOrDefault(roomId);
    private readonly DaveFacade voiceDave;
}
