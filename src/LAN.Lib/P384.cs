using System;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;

namespace LAN.Lib;

/// <summary>A key pair two parties agree a secret with; behind an interface so the handshake can be checked against the
/// Noise project's published test vectors, which are for another curve.</summary>
internal interface IAgreementKey : IDisposable
{
    /// <summary>The public key as it goes over the wire.</summary>
    byte[] PublicKey { get; }

    /// <summary>The secret shared with the holder of <paramref name="peerPublicKey"/>, which must be a valid key.</summary>
    byte[] Agree(ReadOnlySpan<byte> peerPublicKey);
}

/// <summary>
/// NIST P-384: public keys as uncompressed X9.62 points (<c>04 || X || Y</c>). Not P-256 or Curve25519: since December
/// 2026 the 256-bit curves are under suspicion (docs/paired-encryption.md), and .NET has this one wherever it has P-256.
/// </summary>
internal static class P384
{
    public const int PublicKeyBytes = 97;
    public const int SignatureBytes = 96;

    private const int CoordinateBytes = 48;

    private static readonly BigInteger P = Hex("fffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffeffffffff0000000000000000ffffffff");
    private static readonly BigInteger B = Hex("b3312fa7e23ee7e4988e056be3f82d19181d9c6efe8141120314088f5013875ac656398d8a2ed19d2a85c8edd3ec2aef");

    /// <summary>
    /// Whether <paramref name="key"/> is a point on the curve. Checked here rather than left to the platform's import: an
    /// agreement with a point that is not on it can give the private key away, and what each platform checks is its own
    /// affair. P-384 has no small subgroup, so on the curve is all there is to check.
    /// </summary>
    public static bool IsPublicKey(ReadOnlySpan<byte> key)
    {
        if (key.Length != PublicKeyBytes || key[0] != 4)
        {
            return false;
        }
        var x = new BigInteger(key.Slice(1, CoordinateBytes), isUnsigned: true, isBigEndian: true);
        var y = new BigInteger(key.Slice(1 + CoordinateBytes, CoordinateBytes), isUnsigned: true, isBigEndian: true);
        return x < P && y < P && (((y * y) - ((((x * x) - 3) * x) + B)) % P).IsZero;
    }

    public static ECParameters Import(ReadOnlySpan<byte> key) => IsPublicKey(key)
        ? new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP384,
            Q = new ECPoint { X = key.Slice(1, CoordinateBytes).ToArray(), Y = key.Slice(1 + CoordinateBytes, CoordinateBytes).ToArray() },
        }
        : throw new CryptographicException("Not a point on P-384");

    public static byte[] Export(ECPoint point)
    {
        var key = new byte[PublicKeyBytes];
        key[0] = 4;
        point.X!.CopyTo(key, 1);
        point.Y!.CopyTo(key, 1 + CoordinateBytes);
        return key;
    }

    private static BigInteger Hex(string digits) => BigInteger.Parse("0" + digits, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
}

/// <summary>A P-384 key pair to agree with. One at a time: a node answers several sessions with its one key, and the
/// platform's key objects are not safe to share between threads.</summary>
internal sealed class P384AgreementKey(ECDiffieHellman key) : IAgreementKey
{
    private readonly object _gate = new object();

    public byte[] PublicKey { get; } = P384.Export(key.ExportParameters(includePrivateParameters: false).Q);

    public static P384AgreementKey Create() => new P384AgreementKey(ECDiffieHellman.Create(ECCurve.NamedCurves.nistP384));

    public byte[] Agree(ReadOnlySpan<byte> peerPublicKey)
    {
        using var peer = ECDiffieHellman.Create(P384.Import(peerPublicKey));
        using var peerKey = peer.PublicKey;
        lock (_gate)
        {
            return key.DeriveRawSecretAgreement(peerKey);
        }
    }

    public byte[] ExportPrivate()
    {
        lock (_gate)
        {
            return key.ExportPkcs8PrivateKey();
        }
    }

    public void Dispose() => key.Dispose();
}
