using System;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;

namespace LAN.Lib;

/// <summary>
/// An encrypted conversation between two machines that have paired, over whatever carries bytes: an HTTP body, a
/// WebSocket, a row in a database. Nothing here sends anything.
/// <para><b>Starting one</b> takes one round trip: the asker's <see cref="LanSessionAsk.Hello"/>, answered by
/// <see cref="TryAnswer(LanDeviceKey, ReadOnlySpan{byte}, Func{LanPeerKey, bool}, out LanSession, out byte[], out LanRefusal)"/>, finished by <see cref="LanSessionAsk.TryOpen"/>. Its keys are fresh and are kept nowhere, so a
/// machine's key stolen later opens no message that was recorded earlier. (A recorded hello then does show who asked.)</para>
/// <para><b>A hello is not yet a request.</b> Somebody who recorded one can send it again and be answered, and can do nothing
/// with the answer. So act on a message that opens, never on a hello, and bound how many sessions are kept.</para>
/// <para><b>Messages open in the order they were sealed.</b> One that was changed, comes twice or comes early is refused and
/// leaves the session as it was, so the right message still opens afterwards. What a session cannot say is <i>when</i>: a
/// relay can hold a message back and deliver it late, in order. Put a time in a message for which that matters.</para>
/// <para><b>A pairing revoked does not end the sessions it began.</b> Ask <see cref="LanGrants.TryFind"/> for
/// <see cref="Peer"/> on every message, as a token is asked for on every request.</para>
/// <para>Safe to use from several threads; each direction seals or opens one message at a time.</para>
/// </summary>
public sealed class LanSession : IDisposable
{
    internal const byte HelloType = 0x01;
    internal const byte AnswerType = 0x02;
    internal const byte MessageType = 0x03;
    internal const byte Suite = 1;
    internal const string Noise = "Noise_IK_P384_AESGCM_SHA512";

    /// <summary>How much one session seals before another must be started: 64 GiB. AES-GCM's margin shrinks with the square
    /// of what one key has encrypted, and this keeps it far from mattering.</summary>
    public const long MostBytes = 64L << 30;

    /// <summary>How many bytes longer a sealed message is than what is in it.</summary>
    public const int Overhead = MessageHeaderBytes + NoiseIk.TagBytes;

    internal const int HeaderBytes = 2;
    internal const int HelloBytes = HeaderBytes + P384.PublicKeyBytes + (P384.PublicKeyBytes + NoiseIk.TagBytes) + (P384.PublicKeyBytes + NoiseIk.TagBytes);
    internal const int AnswerBytes = HeaderBytes + P384.PublicKeyBytes + NoiseIk.TagBytes;

    private const int MessageHeaderBytes = 1 + sizeof(ulong);

    private readonly object _sealing = new object();
    private readonly object _opening = new object();
    private readonly AesGcm _send;
    private readonly AesGcm _receive;
    private ulong _nextToSeal;
    private ulong _nextToOpen;
    private bool _disposed;

    internal LanSession(NoiseIk handshake, LanPeerKey peer)
    {
        Peer = peer;
        Id = Convert.ToHexStringLower(handshake.HandshakeHash.AsSpan(0, 16));
        (_send, _receive) = handshake.Split();
    }

    /// <summary>The same at both ends and different for every session: what an application finds this session by. Not a secret.</summary>
    public string Id { get; }

    /// <summary>
    /// The machine at the other end: it holds this key's agreement half, and both ends mean the same two keys. So it is the
    /// machine this key was paired as, and not another one whose agreement key that machine showed as its own.
    /// </summary>
    public LanPeerKey Peer { get; }

    /// <summary>How many bytes this end has sealed, against <see cref="MostBytes"/>.</summary>
    public long BytesSealed { get; internal set; }

    /// <summary>
    /// Answers a <paramref name="hello"/>: true with the <paramref name="session"/> and the <paramref name="answer"/> to send
    /// back. Only a machine that already has this one's public key can make a hello that gets as far as
    /// <paramref name="isPaired"/>, which says whether the asker is one to talk to. By then the asker has proven its
    /// agreement key and named its signing key, so <b>look up the whole key</b>: that the two belong together is what
    /// pairing proved.
    /// </summary>
    public static bool TryAnswer(
        LanDeviceKey own,
        ReadOnlySpan<byte> hello,
        Func<LanPeerKey, bool> isPaired,
        [NotNullWhen(true)] out LanSession? session,
        [NotNullWhen(true)] out byte[]? answer,
        out LanRefusal why)
    {
        ArgumentNullException.ThrowIfNull(own);
        ArgumentNullException.ThrowIfNull(isPaired);
        return TryAnswer(own, ephemeral: null, hello, isPaired, out session, out answer, out why);
    }

    internal static bool TryAnswer(
        LanDeviceKey own,
        IAgreementKey? ephemeral,
        ReadOnlySpan<byte> hello,
        Func<LanPeerKey, bool> isPaired,
        [NotNullWhen(true)] out LanSession? session,
        [NotNullWhen(true)] out byte[]? answer,
        out LanRefusal why)
    {
        session = null;
        answer = null;
        why = CheckHeader(hello, HelloType, HelloBytes);
        if (why != LanRefusal.None)
        {
            return false;
        }

        using var handshake = new NoiseIk(Noise, Prologue(own.Public), own.Agreement, ephemeral ?? P384AgreementKey.Create(), peer: null);
        LanPeerKey? peer;
        try
        {
            // The asker's signing key travels inside, so that the whole of its key can be looked up and not half of it.
            var signing = handshake.ReadFirst(hello[HeaderBytes..]);
            if (!LanPeerKey.TryRead([.. handshake.Peer, .. signing], out peer))
            {
                why = LanRefusal.Malformed;
                return false;
            }
        }
        catch (CryptographicException)
        {
            why = LanRefusal.Altered;
            return false;
        }
        if (!isPaired(peer))
        {
            why = LanRefusal.NotPaired;
            return false;
        }

        answer = [AnswerType, Suite, .. handshake.WriteSecond([])];
        session = new LanSession(handshake, peer);
        return true;
    }

    /// <summary>Encrypts <paramref name="message"/> for the other end, <see cref="Overhead"/> bytes longer than it was.</summary>
    /// <exception cref="InvalidOperationException">This session has sealed <see cref="MostBytes"/>: start another.</exception>
    public byte[] Seal(ReadOnlySpan<byte> message)
    {
        var sealedMessage = new byte[MessageHeaderBytes + message.Length + NoiseIk.TagBytes];
        sealedMessage[0] = MessageType;
        Span<byte> nonce = stackalloc byte[12];
        lock (_sealing)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (BytesSealed > MostBytes - message.Length)
            {
                throw new InvalidOperationException("This session has sealed all that one key should; start another");
            }
            // Counted before it is used: a number must never encrypt twice, even if this one throws.
            var number = _nextToSeal++;
            BytesSealed += message.Length;
            BinaryPrimitives.WriteUInt64BigEndian(sealedMessage.AsSpan(1), number);
            NoiseIk.WriteNonce(nonce, number);
            _send.Encrypt(nonce, message, sealedMessage.AsSpan(MessageHeaderBytes, message.Length), sealedMessage.AsSpan(MessageHeaderBytes + message.Length));
        }
        return sealedMessage;
    }

    /// <summary>Decrypts the next message from the other end: true with it, false with <paramref name="why"/> not.</summary>
    public bool TryOpen(ReadOnlySpan<byte> sealedMessage, [NotNullWhen(true)] out byte[]? message, out LanRefusal why)
    {
        message = null;
        if (sealedMessage.Length < Overhead || sealedMessage[0] != MessageType)
        {
            why = LanRefusal.Malformed;
            return false;
        }
        var number = BinaryPrimitives.ReadUInt64BigEndian(sealedMessage[1..]);
        var body = sealedMessage[MessageHeaderBytes..];
        var plain = new byte[body.Length - NoiseIk.TagBytes];
        Span<byte> nonce = stackalloc byte[12];
        NoiseIk.WriteNonce(nonce, number);
        lock (_opening)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            try
            {
                // Before the number is judged, so only a message the other end really sealed is called repeated or early.
                _receive.Decrypt(nonce, body[..plain.Length], body[plain.Length..], plain);
            }
            catch (AuthenticationTagMismatchException)
            {
                why = LanRefusal.Altered;
                return false;
            }
            if (number != _nextToOpen)
            {
                why = number < _nextToOpen ? LanRefusal.Repeated : LanRefusal.OutOfOrder;
                CryptographicOperations.ZeroMemory(plain);
                return false;
            }
            _nextToOpen++;
        }
        message = plain;
        why = LanRefusal.None;
        return true;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_sealing)
        {
            lock (_opening)
            {
                _disposed = true;
                _send.Dispose();
                _receive.Dispose();
            }
        }
    }

    /// <summary>
    /// Mixed into the handshake at both ends, so two that mean different things never agree on a key: another version, or
    /// <b>another machine</b>. The handshake by itself knows the answerer by its agreement key alone. A machine that paired
    /// with that key of somebody else's beside its own signing key could then pass a hello on to its real owner, and a
    /// command meant for the one would be carried out by the other.
    /// </summary>
    internal static byte[] Prologue(LanPeerKey answerer) => [.. "LAN.Lib session 1\0"u8, .. answerer.AsSpan()];

    internal static LanRefusal CheckHeader(ReadOnlySpan<byte> message, byte type, int length) =>
        message.Length < HeaderBytes || message[0] != type ? LanRefusal.Malformed
        : message[1] != Suite ? LanRefusal.UnknownSuite
        : message.Length != length || !P384.IsPublicKey(message.Slice(HeaderBytes, P384.PublicKeyBytes)) ? LanRefusal.Malformed
        : LanRefusal.None;
}

/// <summary>The asking half of a session's start: send <see cref="Hello"/>, give what comes back to <see cref="TryOpen"/>.</summary>
public sealed class LanSessionAsk : IDisposable
{
    private readonly object _gate = new object();
    private readonly NoiseIk _handshake;
    private readonly LanPeerKey _peer;
    private readonly byte[] _hello;
    private bool _used;

    /// <param name="own">This machine's key.</param>
    /// <param name="peer">The machine to talk to, as pairing left it: nobody else can read the hello or answer it.</param>
    public LanSessionAsk(LanDeviceKey own, LanPeerKey peer)
        : this(own, peer, P384AgreementKey.Create())
    {
    }

    internal LanSessionAsk(LanDeviceKey own, LanPeerKey peer, IAgreementKey ephemeral)
    {
        ArgumentNullException.ThrowIfNull(own);
        ArgumentNullException.ThrowIfNull(peer);
        _peer = peer;
        _handshake = new NoiseIk(LanSession.Noise, LanSession.Prologue(peer), own.Agreement, ephemeral, peer.Agreement.ToArray());
        _hello = [LanSession.HelloType, LanSession.Suite, .. _handshake.WriteFirst(own.Public.Signing)];
    }

    /// <summary>The first message, for the other end's <see cref="LanSession.TryAnswer(LanDeviceKey, ReadOnlySpan{byte}, Func{LanPeerKey, bool}, out LanSession, out byte[], out LanRefusal)"/>.</summary>
    public byte[] Hello => [.. _hello];

    /// <summary>
    /// Takes the <paramref name="answer"/>: true with the <paramref name="session"/>. An ask is good for one answer: one that
    /// does not check out ends it, so start another.
    /// </summary>
    public bool TryOpen(ReadOnlySpan<byte> answer, [NotNullWhen(true)] out LanSession? session, out LanRefusal why)
    {
        session = null;
        why = LanSession.CheckHeader(answer, LanSession.AnswerType, LanSession.AnswerBytes);
        if (why != LanRefusal.None)
        {
            return false;
        }
        lock (_gate)
        {
            if (_used)
            {
                why = LanRefusal.AlreadyUsed;
                return false;
            }
            _used = true;
            try
            {
                _handshake.ReadSecond(answer[LanSession.HeaderBytes..]);
            }
            catch (CryptographicException)
            {
                why = LanRefusal.Altered;
                return false;
            }
            session = new LanSession(_handshake, _peer);
            return true;
        }
    }

    /// <inheritdoc/>
    public void Dispose() => _handshake.Dispose();
}
