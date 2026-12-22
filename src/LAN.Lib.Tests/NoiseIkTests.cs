using System;
using System.Numerics;
using System.Security.Cryptography;
using LAN.Lib;
using Shouldly;
using Xunit;

namespace LAN.Lib.Tests;

/// <summary>The handshake against somebody else's numbers: the Noise project's vectors, which are for Curve25519.</summary>
public class NoiseIkTests
{
    /// <summary>
    /// "Noise_IK_25519_AESGCM_SHA256" from https://github.com/haskell-cryptography/cacophony (vectors/cacophony.txt,
    /// Unlicense). Only the curve differs from what the library uses, so this checks everything around it.
    /// </summary>
    [Fact]
    public void ItReproducesThePublishedVector()
    {
        var prologue = Hex("4a6f686e2047616c74");
        using var initiatorStatic = new X25519("e61ef9919cde45dd5f82166404bd08e38bceb5dfdfded0a34c8df7ed542214d1");
        using var responderStatic = new X25519("4a3acbfdb163dec651dfa3194dece676d437029c62a408b4c5ea9114246e4893");
        Convert.ToHexStringLower(responderStatic.PublicKey).ShouldBe("31e0303fd6418d2f8c0e78b91f22e8caed0fbe48656dcf4767e4834f701b8f62");
        using var initiator = new NoiseIk("Noise_IK_25519_AESGCM_SHA256", prologue, initiatorStatic,
            new X25519("893e28b9dc6ca8d611ab664754b8ceb7bac5117349a4439a6b0569da977c464a"), responderStatic.PublicKey);
        using var responder = new NoiseIk("Noise_IK_25519_AESGCM_SHA256", prologue, responderStatic,
            new X25519("bbdb4cdbd309f1a1f2e1456967fe288cadd6f712d65dc7b7793d5e63da6b375b"), peer: null);

        var first = initiator.WriteFirst(Hex("4c756477696720766f6e204d69736573"));
        Convert.ToHexStringLower(first).ShouldBe("ca35def5ae56cec33dc2036731ab14896bc4c75dbb07a61f879f8e3afa4c79444e417bc55c7a8166c993356c1be41ef67818a292426f301556c7f26b21d25ddb097153891a9a956cff47b83e63ad8d701c1342c209cff1ca5ecd43402762ac249e3bd3a4c0a145fe07cb5dae28ea13a3");
        responder.ReadFirst(first).ShouldBe(Hex("4c756477696720766f6e204d69736573"));
        responder.Peer.ShouldBe(initiatorStatic.PublicKey);

        var second = responder.WriteSecond(Hex("4d757272617920526f746862617264"));
        Convert.ToHexStringLower(second).ShouldBe("95ebc60d2b1fa672c1f46a8aa265ef51bfe38e7ccb39ec5be34069f144808843af2ccf9972e22afc67aeafcd25162f7f98c363b7762e3e4cb7d272e39f27a5");
        initiator.ReadSecond(second).ShouldBe(Hex("4d757272617920526f746862617264"));

        Convert.ToHexStringLower(initiator.HandshakeHash).ShouldBe("669c8640d9e42a3cda2f232f78597ceefb01daa6e3df81181ccce6fc6b5026bf");
        responder.HandshakeHash.ShouldBe(initiator.HandshakeHash);

        var (toResponder, atInitiator) = initiator.Split();
        var (toInitiator, atResponder) = responder.Split();
        using (toResponder)
        using (atInitiator)
        using (toInitiator)
        using (atResponder)
        {
            Seal(toResponder, 0, "462e20412e20486179656b").ShouldBe("66acfc92e3197de166809e6d4d5d003dcc819a84bc3522ca53c9d9");
            Seal(toInitiator, 0, "4361726c204d656e676572").ShouldBe("71f89aa6533a6de70b0826864dd75f60806ee40170c16290189eb3");
            Seal(toResponder, 1, "4a65616e2d426170746973746520536179").ShouldBe("4795a3423550c8bf00386bd496a3e2c76c10669d2a75ab8f79b5094c5412a25705");
            Seal(toInitiator, 1, "457567656e2042f6686d20766f6e2042617765726b").ShouldBe("aa0bb39097555c918e40be82abc2b909eb79d9eb87adb07e268fc37323a6cf904fd01fb391");
        }
    }

    private static string Seal(AesGcm key, ulong number, string plain)
    {
        var text = Hex(plain);
        var sealedBytes = new byte[text.Length + NoiseIk.TagBytes];
        Span<byte> nonce = stackalloc byte[12];
        NoiseIk.WriteNonce(nonce, number);
        key.Encrypt(nonce, text, sealedBytes.AsSpan(0, text.Length), sealedBytes.AsSpan(text.Length));
        return Convert.ToHexStringLower(sealedBytes);
    }

    private static byte[] Hex(string digits) => Convert.FromHexString(digits);

    /// <summary>X25519 as RFC 7748 writes it down, in big integers: slow, and neither constant in time nor for use.</summary>
    private sealed class X25519 : IAgreementKey
    {
        private static readonly BigInteger P = (BigInteger.One << 255) - 19;
        private readonly byte[] _scalar;

        public X25519(string privateKey)
        {
            _scalar = Hex(privateKey);
            var basePoint = new byte[32];
            basePoint[0] = 9;
            PublicKey = Agree(basePoint);
        }

        public byte[] PublicKey { get; }

        public byte[] Agree(ReadOnlySpan<byte> peerPublicKey)
        {
            var clamped = (byte[])_scalar.Clone();
            clamped[0] &= 248;
            clamped[31] = (byte)((clamped[31] & 127) | 64);
            var u = new byte[32];
            peerPublicKey.CopyTo(u);
            u[31] &= 127;
            var x1 = new BigInteger(u, isUnsigned: true);

            BigInteger x2 = 1, z2 = 0, x3 = x1, z3 = 1;
            var swapped = false;
            for (var bit = 254; bit >= 0; bit--)
            {
                var set = ((clamped[bit / 8] >> (bit % 8)) & 1) == 1;
                if (set != swapped)
                {
                    (x2, x3, z2, z3) = (x3, x2, z3, z2);
                }
                swapped = set;
                var a = x2 + z2;
                var b = x2 - z2;
                var aa = a * a % P;
                var bb = b * b % P;
                var e = aa - bb;
                var da = (x3 - z3) * a % P;
                var cb = (x3 + z3) * b % P;
                x3 = (da + cb) * (da + cb) % P;
                z3 = x1 * ((da - cb) * (da - cb) % P) % P;
                x2 = aa * bb % P;
                z2 = e * (aa + (121665 * e)) % P;
            }
            if (swapped)
            {
                (x2, z2) = (x3, z3);
            }
            var shared = x2 * BigInteger.ModPow(((z2 % P) + P) % P, P - 2, P) % P;
            var bytes = new byte[32];
            ((shared + P) % P).TryWriteBytes(bytes, out _, isUnsigned: true);
            return bytes;
        }

        public void Dispose()
        {
        }
    }
}
