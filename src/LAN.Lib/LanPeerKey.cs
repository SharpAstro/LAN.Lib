using System;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;

namespace LAN.Lib;

/// <summary>
/// Who a paired machine is: its two public keys, one it agrees session keys with (<see cref="LanSession"/>) and one it
/// signs with (<see cref="LanDeviceKey.Sign"/>). Nothing in it is secret, but <b>which</b> keys a machine trusts is what
/// pairing decides, so keep them where another user cannot write.
/// </summary>
/// <remarks>Its text (<see cref="ToString"/>, <see cref="TryParse"/>) names the algorithms: <c>p256.</c> and the bytes in
/// base64url. There is one set so far, P-256 for both keys, with AES-256-GCM and SHA-256.</remarks>
public sealed class LanPeerKey : IEquatable<LanPeerKey>
{
    internal const int Bytes = 2 * P256.PublicKeyBytes;

    /// <summary>The purposes this library signs for itself, which no application may sign under.</summary>
    internal const string OwnPurposes = "LAN.Lib ";

    private const string Prefix = "p256.";
    private static readonly byte[] SignatureDomain = "LAN.Lib signature 1\0"u8.ToArray();

    private readonly byte[] _keys;

    private LanPeerKey(byte[] keys) => _keys = keys;

    internal LanPeerKey(ReadOnlySpan<byte> agreement, ReadOnlySpan<byte> signing) => _keys = [.. agreement, .. signing];

    internal ReadOnlySpan<byte> AsSpan() => _keys;

    internal ReadOnlySpan<byte> Agreement => _keys.AsSpan(0, P256.PublicKeyBytes);

    internal ReadOnlySpan<byte> Signing => _keys.AsSpan(P256.PublicKeyBytes);

    /// <summary>Reads the text <see cref="ToString"/> gives; false for anything else, a key that is no key included.</summary>
    public static bool TryParse(string? text, [NotNullWhen(true)] out LanPeerKey? key)
    {
        key = null;
        if (text is null || !text.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }
        var digits = text.AsSpan(Prefix.Length);
        return Base64Url.IsValid(digits, out var length) && length == Bytes && TryRead(Base64Url.DecodeFromChars(digits), out key);
    }

    internal static bool TryRead(ReadOnlySpan<byte> bytes, [NotNullWhen(true)] out LanPeerKey? key)
    {
        key = bytes.Length == Bytes && P256.IsPublicKey(bytes[..P256.PublicKeyBytes]) && P256.IsPublicKey(bytes[P256.PublicKeyBytes..])
            ? new LanPeerKey(bytes.ToArray())
            : null;
        return key is not null;
    }

    /// <summary>
    /// Whether this machine signed <paramref name="data"/> for <paramref name="purpose"/> (<see cref="LanDeviceKey.Sign"/>).
    /// A signature says who, never when or how often: put the target, a time and a number used once in the data, and
    /// remember the number, not the signature, since a second valid signature can be made from a first.
    /// </summary>
    public bool Verify(string purpose, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        ThrowIfOwnPurpose(purpose);
        return VerifyOwn(purpose, data, signature);
    }

    internal bool VerifyOwn(string purpose, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        if (signature.Length != P256.SignatureBytes)
        {
            return false;
        }
        using var key = ECDsa.Create(P256.Import(Signing));
        return key.VerifyHash(HashToSign(purpose, data), signature);
    }

    internal static void ThrowIfOwnPurpose(string purpose)
    {
        ArgumentException.ThrowIfNullOrEmpty(purpose);
        if (purpose.StartsWith(OwnPurposes, StringComparison.Ordinal))
        {
            throw new ArgumentException($"A purpose that starts with \"{OwnPurposes}\" is this library's own", nameof(purpose));
        }
    }

    /// <summary>The purpose goes in with its length, so no purpose and data can be read as another purpose and data.</summary>
    internal static byte[] HashToSign(string purpose, ReadOnlySpan<byte> data)
    {
        var name = Encoding.UTF8.GetBytes(purpose);
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, name.Length);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(SignatureDomain);
        hash.AppendData(length);
        hash.AppendData(name);
        hash.AppendData(data);
        return hash.GetHashAndReset();
    }

    /// <summary>The key as text, to keep or to show; <see cref="TryParse"/> reads it back.</summary>
    public override string ToString() => Prefix + Base64Url.EncodeToString(_keys);

    /// <inheritdoc/>
    public bool Equals(LanPeerKey? other) => other is not null && _keys.AsSpan().SequenceEqual(other._keys);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => Equals(obj as LanPeerKey);

    /// <inheritdoc/>
    public override int GetHashCode() => BinaryPrimitives.ReadInt32LittleEndian(_keys.AsSpan(1));

    public static bool operator ==(LanPeerKey? left, LanPeerKey? right) => left is null ? right is null : left.Equals(right);

    public static bool operator !=(LanPeerKey? left, LanPeerKey? right) => !(left == right);
}
