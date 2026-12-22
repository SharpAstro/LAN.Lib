using System;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace LAN.Lib;

/// <summary>
/// The Noise protocol's IK handshake (https://noiseprotocol.org/noise.html, revision 34) with AES-GCM and SHA-512: two
/// messages between an initiator who knows the responder's long-term key and a responder who learns the initiator's.
/// <code>
/// &lt;- s
/// ...
/// -&gt; e, es, s, ss
/// &lt;- e, ee, se
/// </code>
/// Written after the specification and checked against its published vectors, so nothing here is to be improved upon: the
/// order of every mix is the protocol.
/// </summary>
internal sealed class NoiseIk : IDisposable
{
    public const int TagBytes = 16;

    private const int HashBytes = 64;

    /// <summary>An AES-256 key: the first half of a derived one, which the specification cuts to this length.</summary>
    private const int KeyBytes = 32;

    private readonly bool _initiator;
    private readonly IAgreementKey _own;
    private readonly IAgreementKey _ephemeral;
    private readonly byte[] _chainingKey = new byte[HashBytes];
    private readonly byte[] _hash = new byte[HashBytes];
    private readonly int _keyBytes;
    private byte[]? _key;
    private ulong _nonce;
    private byte[]? _peer;
    private byte[]? _peerEphemeral;

    /// <param name="peer">The responder's long-term key, for the initiator; null for the responder, who reads its peer's.</param>
    /// <param name="ephemeral">A fresh key pair for this handshake alone, disposed with it.</param>
    public NoiseIk(string protocolName, ReadOnlySpan<byte> prologue, IAgreementKey own, IAgreementKey ephemeral, byte[]? peer)
    {
        _initiator = peer is not null;
        _own = own;
        _ephemeral = ephemeral;
        _peer = peer;
        _keyBytes = own.PublicKey.Length;

        var name = Encoding.ASCII.GetBytes(protocolName);
        if (name.Length <= HashBytes)
        {
            name.CopyTo(_hash, 0);
        }
        else
        {
            SHA512.HashData(name, _hash);
        }
        _hash.CopyTo(_chainingKey, 0);
        MixHash(prologue);
        MixHash(peer ?? own.PublicKey);
    }

    /// <summary>The initiator's long-term key, once the responder has read the first message.</summary>
    public byte[] Peer => _peer ?? throw new InvalidOperationException("The first message has not been read");

    /// <summary>The hash of everything said, the same at both ends once the second message is through.</summary>
    public byte[] HandshakeHash => [.. _hash];

    public byte[] WriteFirst(ReadOnlySpan<byte> payload)
    {
        MixHash(_ephemeral.PublicKey);
        MixAgreement(_ephemeral, Peer);
        var own = EncryptAndHash(_own.PublicKey);
        MixAgreement(_own, Peer);
        return [.. _ephemeral.PublicKey, .. own, .. EncryptAndHash(payload)];
    }

    /// <summary>The first message's payload. Throws <see cref="CryptographicException"/> for one that does not check out.</summary>
    public byte[] ReadFirst(ReadOnlySpan<byte> message)
    {
        _peerEphemeral = message[.._keyBytes].ToArray();
        MixHash(_peerEphemeral);
        MixAgreement(_own, _peerEphemeral);
        _peer = DecryptAndHash(message.Slice(_keyBytes, _keyBytes + TagBytes));
        MixAgreement(_own, _peer);
        return DecryptAndHash(message[(_keyBytes + _keyBytes + TagBytes)..]);
    }

    public byte[] WriteSecond(ReadOnlySpan<byte> payload)
    {
        MixHash(_ephemeral.PublicKey);
        MixAgreement(_ephemeral, _peerEphemeral);
        MixAgreement(_ephemeral, _peer);
        return [.. _ephemeral.PublicKey, .. EncryptAndHash(payload)];
    }

    /// <summary>The second message's payload. Throws <see cref="CryptographicException"/> for one that does not check out.</summary>
    public byte[] ReadSecond(ReadOnlySpan<byte> message)
    {
        var peerEphemeral = message[.._keyBytes];
        MixHash(peerEphemeral);
        MixAgreement(_ephemeral, peerEphemeral);
        MixAgreement(_own, peerEphemeral);
        return DecryptAndHash(message[_keyBytes..]);
    }

    /// <summary>The two keys the session goes on with, one for each direction, so nothing said can be sent back as an answer.</summary>
    public (AesGcm Send, AesGcm Receive) Split()
    {
        Span<byte> keys = stackalloc byte[2 * HashBytes];
        Derive([], keys);
        var fromInitiator = new AesGcm(keys[..KeyBytes], TagBytes);
        var fromResponder = new AesGcm(keys.Slice(HashBytes, KeyBytes), TagBytes);
        CryptographicOperations.ZeroMemory(keys);
        return _initiator ? (fromInitiator, fromResponder) : (fromResponder, fromInitiator);
    }

    /// <summary>The nonce of message <paramref name="number"/>: four zero bytes, then the number, big-endian.</summary>
    public static void WriteNonce(Span<byte> nonce, ulong number)
    {
        nonce[..4].Clear();
        BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], number);
    }

    public void Dispose()
    {
        _ephemeral.Dispose();
        CryptographicOperations.ZeroMemory(_chainingKey);
        CryptographicOperations.ZeroMemory(_key);
    }

    private void MixHash(ReadOnlySpan<byte> data)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        hash.AppendData(_hash);
        hash.AppendData(data);
        hash.GetHashAndReset(_hash);
    }

    private void MixAgreement(IAgreementKey own, ReadOnlySpan<byte> peer)
    {
        var secret = own.Agree(peer);
        Span<byte> mixed = stackalloc byte[2 * HashBytes];
        Derive(secret, mixed);
        CryptographicOperations.ZeroMemory(secret);
        mixed[..HashBytes].CopyTo(_chainingKey);
        CryptographicOperations.ZeroMemory(_key);
        _key = mixed.Slice(HashBytes, KeyBytes).ToArray();
        _nonce = 0;
        CryptographicOperations.ZeroMemory(mixed);
    }

    /// <summary>
    /// The specification's HKDF (section 4.3) from the chaining key and <paramref name="secret"/>, as the three HMACs it is.
    /// Not <see cref="HKDF"/>, which on OpenSSL refuses the empty secret the last step takes.
    /// </summary>
    private void Derive(ReadOnlySpan<byte> secret, Span<byte> twoKeys)
    {
        Span<byte> temporary = stackalloc byte[HashBytes];
        HMACSHA512.HashData(_chainingKey, secret, temporary);
        HMACSHA512.HashData(temporary, [1], twoKeys[..HashBytes]);
        Span<byte> second = stackalloc byte[HashBytes + 1];
        twoKeys[..HashBytes].CopyTo(second);
        second[HashBytes] = 2;
        HMACSHA512.HashData(temporary, second, twoKeys[HashBytes..]);
        CryptographicOperations.ZeroMemory(temporary);
        CryptographicOperations.ZeroMemory(second);
    }

    private byte[] EncryptAndHash(ReadOnlySpan<byte> plain)
    {
        var sealedBytes = new byte[plain.Length + TagBytes];
        Span<byte> nonce = stackalloc byte[12];
        WriteNonce(nonce, _nonce++);
        using var aes = new AesGcm(_key!, TagBytes);
        aes.Encrypt(nonce, plain, sealedBytes.AsSpan(0, plain.Length), sealedBytes.AsSpan(plain.Length), _hash);
        MixHash(sealedBytes);
        return sealedBytes;
    }

    private byte[] DecryptAndHash(ReadOnlySpan<byte> sealedBytes)
    {
        var plain = new byte[sealedBytes.Length - TagBytes];
        Span<byte> nonce = stackalloc byte[12];
        WriteNonce(nonce, _nonce++);
        using var aes = new AesGcm(_key!, TagBytes);
        aes.Decrypt(nonce, sealedBytes[..plain.Length], sealedBytes[plain.Length..], plain, _hash);
        MixHash(sealedBytes);
        return plain;
    }
}
