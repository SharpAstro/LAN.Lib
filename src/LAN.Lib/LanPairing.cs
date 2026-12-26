using System;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;

namespace LAN.Lib;

/// <summary>
/// The machine at the other end of a pairing, <b>not trusted yet</b>: <see cref="Peer"/> is who it says it is (it has the
/// signing key, and vouches for the agreement key, which only a <see cref="LanSession"/> proves). Two codes, which both ends
/// work out, say whether it is the machine the person means: <b>a person reads each on one machine and types it on the
/// other</b>, and that one compares it with its own (<see cref="LanCodeEntry"/>).
/// <para>The asking side shows <see cref="Code"/>. Once that was typed right on the answering side, it keeps the key, with
/// <see cref="LanGrants.GrantAsync(string, LanPeerKey, System.Threading.CancellationToken)"/>, and only then shows
/// <see cref="Reply"/>. Once that was typed right on the asking side, it keeps the key as well, beside the peer's address.</para>
/// <para><b>Each side has a code typed for itself</b>: a yes given on the other machine comes through whoever is in the
/// middle, and they can say yes too. And each shows its own code only, never the one it waits for.</para>
/// </summary>
/// <param name="Code">Six digits, for the asking side to show and a person to type on the answering side. When it is wrong
/// there and was typed as it is shown, somebody is between the two machines.</param>
public sealed record LanPairingCandidate(LanPeerKey Peer, string Code)
{
    /// <summary>Six digits as well, for the answering side to show once <see cref="Code"/> was typed right there, and a person
    /// to type on the asking side. Empty in a candidate that did not come of a pairing.</summary>
    public string Reply { get; init; } = "";
}

/// <summary>The messages a pairing is made of; docs/paired-encryption.md has them byte by byte.</summary>
internal static class LanPairing
{
    public const byte CommitmentType = 0x11;
    public const byte KeyType = 0x12;
    public const byte RevealType = 0x13;
    public const byte Suite = 1;
    public const int NonceBytes = 32;

    public const int HeaderBytes = 2;
    public const int CommitmentBytes = HeaderBytes + SHA384.HashSizeInBytes;

    /// <summary>A key message's or a reveal's signed part: the header, the keys and the nonce.</summary>
    public const int BodyBytes = HeaderBytes + LanPeerKey.Bytes + NonceBytes;
    public const int KeyMessageBytes = BodyBytes + P384.SignatureBytes;

    public const string AskerPurpose = LanPeerKey.OwnPurposes + "pairing 1 asker";
    public const string AnswererPurpose = LanPeerKey.OwnPurposes + "pairing 1 answerer";

    public static byte[] Body(byte type, LanPeerKey key, ReadOnlySpan<byte> nonce) => [type, Suite, .. key.AsSpan(), .. nonce];

    /// <summary>What the answering side says first: a hash that holds it to the reveal it will make, and gives none of it away.</summary>
    public static byte[] Commitment(ReadOnlySpan<byte> reveal) =>
        [CommitmentType, Suite, .. SHA384.HashData([.. "LAN.Lib pairing 1 commitment\0"u8, .. reveal])];

    /// <summary>
    /// <paramref name="peer"/> with the two codes, which both ends work out from everything said. The signatures are left out
    /// on purpose: whoever signs can make any number of signatures for the same message, and could try them until a code
    /// came out right.
    /// </summary>
    public static LanPairingCandidate Candidate(LanPeerKey peer, ReadOnlySpan<byte> commitment, ReadOnlySpan<byte> askerBody, ReadOnlySpan<byte> reveal)
    {
        byte[] said = [.. commitment, .. askerBody, .. reveal];
        return new LanPairingCandidate(peer, SixDigits("LAN.Lib pairing 1 code\0"u8, said)) { Reply = SixDigits("LAN.Lib pairing 1 reply\0"u8, said) };
    }

    private static string SixDigits(ReadOnlySpan<byte> label, ReadOnlySpan<byte> said) =>
        (BinaryPrimitives.ReadUInt64BigEndian(SHA384.HashData([.. label, .. said])) % 1_000_000).ToString("D6", CultureInfo.InvariantCulture);

    /// <summary>What is wrong with the message's first two bytes and its length, if anything.</summary>
    public static LanRefusal CheckHeader(ReadOnlySpan<byte> message, byte type, int length) =>
        message.Length < HeaderBytes || message[0] != type ? LanRefusal.Malformed
        : message[1] != Suite ? LanRefusal.UnknownSuite
        : message.Length != length ? LanRefusal.Malformed
        : LanRefusal.None;
}

/// <summary>
/// The side of a pairing that is asked, a node say. It speaks first, with <see cref="Commitment"/>, and shows its key only
/// once it has the asker's.
/// <para><b>Why a commitment.</b> Six digits are few enough to search. Somebody in the middle who saw one side's key before
/// choosing its own could try a million until both screens agreed. Held to its hash, this side cannot choose late, and the
/// asker has shown its key before this side's is known, so neither end leaves anything to search: one try, one chance in a
/// million.</para>
/// <para><b>Few tries.</b> Somebody in the middle learns either side's code before a person does. They can keep one side
/// waiting and start over with the other until the codes match, and each time they break off looks like a failed connection.
/// So a machine gives out a few codes and then one a minute (<see cref="LanPairingLimit"/>). The rest is the application's:
/// it <b>has one pairing open at a time</b>, <b>ends it after five minutes</b> unless the right code was typed by then, and
/// <b>does not start a pairing again by itself</b>: a failed one is shown, and a person starts the next.</para>
/// <para><b>One use.</b> A second key for the same commitment is refused, since by then this side's half is known. Ask one at
/// a time (<see cref="LanInvites{T}"/>), so an ask nobody finishes costs a waiting slot and not memory without end.</para>
/// </summary>
public sealed class LanPairingAnswerer
{
    private readonly object _gate = new object();
    private readonly LanDeviceKey _own;
    private readonly LanPairingLimit _limit;
    private readonly byte[] _reveal;
    private readonly byte[] _commitment;
    private bool _used;

    /// <param name="own">This machine's key, which the asker will keep.</param>
    /// <param name="limit">This machine's one limit, the same for every pairing.</param>
    public LanPairingAnswerer(LanDeviceKey own, LanPairingLimit limit)
        : this(own, limit, RandomNumberGenerator.GetBytes(LanPairing.NonceBytes))
    {
    }

    internal LanPairingAnswerer(LanDeviceKey own, LanPairingLimit limit, ReadOnlySpan<byte> nonce)
    {
        ArgumentNullException.ThrowIfNull(own);
        ArgumentNullException.ThrowIfNull(limit);
        _own = own;
        _limit = limit;
        _reveal = LanPairing.Body(LanPairing.RevealType, own.Public, nonce);
        _commitment = LanPairing.Commitment(_reveal);
    }

    /// <summary>The first message, for the asker.</summary>
    public byte[] Commitment => [.. _commitment];

    /// <summary>
    /// Takes the asker's key: true with the <paramref name="reveal"/> to send back and the <paramref name="candidate"/>, whose
    /// <see cref="LanPairingCandidate.Code"/> a person types here.
    /// </summary>
    public bool TryReveal(
        ReadOnlySpan<byte> askerKey,
        [NotNullWhen(true)] out LanPairingCandidate? candidate,
        [NotNullWhen(true)] out byte[]? reveal,
        out LanRefusal why)
    {
        candidate = null;
        reveal = null;
        why = LanPairing.CheckHeader(askerKey, LanPairing.KeyType, LanPairing.KeyMessageBytes);
        if (why != LanRefusal.None)
        {
            return false;
        }
        var body = askerKey[..LanPairing.BodyBytes];
        if (!LanPeerKey.TryRead(body.Slice(LanPairing.HeaderBytes, LanPeerKey.Bytes), out var peer))
        {
            why = LanRefusal.Malformed;
            return false;
        }
        if (!peer.VerifyOwn(LanPairing.AskerPurpose, [.. _commitment, .. body], askerKey[LanPairing.BodyBytes..]))
        {
            why = LanRefusal.Altered;
            return false;
        }
        lock (_gate)
        {
            if (_used)
            {
                why = LanRefusal.AlreadyUsed;
                return false;
            }
            if (!_limit.TryTake())
            {
                why = LanRefusal.TooOften;
                return false;
            }
            _used = true;
        }
        reveal = [.. _reveal, .. _own.SignOwn(LanPairing.AnswererPurpose, [.. _commitment, .. body, .. _reveal])];
        candidate = LanPairing.Candidate(peer, _commitment, body, _reveal);
        return true;
    }
}

/// <summary>
/// The side of a pairing that asks, a client say: it answers the commitment with its key, then checks that what is revealed
/// is what was committed to. See <see cref="LanPairingAnswerer"/> for why it goes in that order, and for what the application
/// has to do itself, on this side too.
/// </summary>
public sealed class LanPairingAsker
{
    private readonly object _gate = new object();
    private readonly LanDeviceKey _own;
    private readonly LanPairingLimit _limit;
    private readonly byte[] _body;
    private byte[]? _commitment;

    /// <param name="own">This machine's key, which the other side will keep.</param>
    /// <param name="limit">This machine's one limit, the same for every pairing.</param>
    public LanPairingAsker(LanDeviceKey own, LanPairingLimit limit)
        : this(own, limit, RandomNumberGenerator.GetBytes(LanPairing.NonceBytes))
    {
    }

    internal LanPairingAsker(LanDeviceKey own, LanPairingLimit limit, ReadOnlySpan<byte> nonce)
    {
        ArgumentNullException.ThrowIfNull(own);
        ArgumentNullException.ThrowIfNull(limit);
        _own = own;
        _limit = limit;
        _body = LanPairing.Body(LanPairing.KeyType, own.Public, nonce);
    }

    /// <summary>Takes the other side's <paramref name="commitment"/>: true with this machine's <paramref name="key"/> to send. Once only.</summary>
    public bool TryShowKey(ReadOnlySpan<byte> commitment, [NotNullWhen(true)] out byte[]? key, out LanRefusal why)
    {
        key = null;
        why = LanPairing.CheckHeader(commitment, LanPairing.CommitmentType, LanPairing.CommitmentBytes);
        if (why != LanRefusal.None)
        {
            return false;
        }
        lock (_gate)
        {
            if (_commitment is not null)
            {
                why = LanRefusal.AlreadyUsed;
                return false;
            }
            if (!_limit.TryTake())
            {
                why = LanRefusal.TooOften;
                return false;
            }
            _commitment = commitment.ToArray();
        }
        key = [.. _body, .. _own.SignOwn(LanPairing.AskerPurpose, [.. _commitment, .. _body])];
        return true;
    }

    /// <summary>
    /// Takes what the other side <paramref name="reveal"/>s: true with the <paramref name="candidate"/>, whose
    /// <see cref="LanPairingCandidate.Code"/> this side shows, and whose <see cref="LanPairingCandidate.Reply"/> a person types here.
    /// </summary>
    public bool TryFinish(ReadOnlySpan<byte> reveal, [NotNullWhen(true)] out LanPairingCandidate? candidate, out LanRefusal why)
    {
        candidate = null;
        byte[] commitment;
        lock (_gate)
        {
            commitment = _commitment ?? throw new InvalidOperationException("The other side's commitment comes first");
        }
        why = LanPairing.CheckHeader(reveal, LanPairing.RevealType, LanPairing.KeyMessageBytes);
        if (why != LanRefusal.None)
        {
            return false;
        }
        var body = reveal[..LanPairing.BodyBytes];
        if (!LanPeerKey.TryRead(body.Slice(LanPairing.HeaderBytes, LanPeerKey.Bytes), out var peer))
        {
            why = LanRefusal.Malformed;
            return false;
        }
        if (!LanPairing.Commitment(body).AsSpan().SequenceEqual(commitment)
            || !peer.VerifyOwn(LanPairing.AnswererPurpose, [.. commitment, .. _body, .. body], reveal[LanPairing.BodyBytes..]))
        {
            why = LanRefusal.Altered;
            return false;
        }
        candidate = LanPairing.Candidate(peer, commitment, _body, body);
        return true;
    }
}
