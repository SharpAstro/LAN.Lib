using System;
using System.Buffers.Text;
using System.Security.Cryptography;
using LAN.Lib;
using Shouldly;
using Xunit;

namespace LAN.Lib.Tests;

public class LanDeviceKeyTests
{
    private static readonly byte[] Data = "flight land PIL774"u8.ToArray();

    [Fact]
    public void AnExportedKeyComesBackAsTheSameMachine()
    {
        using var key = LanDeviceKey.Create();
        using var other = LanDeviceKey.Create();

        LanDeviceKey.TryImport(key.Export(), out var back).ShouldBeTrue();

        using (back)
        {
            back.Public.ShouldBe(key.Public);
            back.Public.ShouldNotBe(other.Public);
            key.Public.Verify("approve", Data, back.Sign("approve", Data)).ShouldBeTrue("the signing key came back");
            back.Agreement.Agree(other.Public.Agreement).ShouldBe(key.Agreement.Agree(other.Public.Agreement), "and the agreement key");
        }
    }

    [Fact]
    public void WhatIsNoKeyIsNotImported()
    {
        using var key = LanDeviceKey.Create();
        using var otherCurve = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var text = key.Export();
        var parts = text.Split('.');

        string?[] notKeys =
        [
            null, "", "p256-private.", "p256-private.AAAA.AAAA", text[..^12], text + ".AAAA", "p256." + parts[1] + "." + parts[2],
            $"p256-private.{Base64Url.EncodeToString(otherCurve.ExportPkcs8PrivateKey())}.{parts[2]}",
            $"p256-private.{parts[1]}.{Base64Url.EncodeToString(otherCurve.ExportPkcs8PrivateKey())}",
        ];
        foreach (var notKey in notKeys)
        {
            LanDeviceKey.TryImport(notKey, out var none).ShouldBeFalse(notKey);
            none.ShouldBeNull();
        }
    }

    [Fact]
    public void ASignatureHoldsForItsDataItsPurposeAndItsSignerOnly()
    {
        using var key = LanDeviceKey.Create();
        using var other = LanDeviceKey.Create();
        var signature = key.Sign("approve", Data);

        key.Public.Verify("approve", Data, signature).ShouldBeTrue();
        key.Public.Verify("approve", "flight land PIL775"u8, signature).ShouldBeFalse();
        key.Public.Verify("decline", Data, signature).ShouldBeFalse();
        other.Public.Verify("approve", Data, signature).ShouldBeFalse();
        key.Public.Verify("approve", Data, []).ShouldBeFalse();
        // Where the purpose ends and the data starts is part of what is signed.
        key.Public.Verify("approvef", Data.AsSpan(1), signature).ShouldBeFalse();
    }

    [Fact]
    public void AnApplicationCannotSignAsThePairingDoes()
    {
        using var key = LanDeviceKey.Create();

        Should.Throw<ArgumentException>(() => key.Sign(LanPairing.AnswererPurpose, Data));
        Should.Throw<ArgumentException>(() => key.Public.Verify(LanPairing.AskerPurpose, Data, []));
    }

    [Fact]
    public void AKeyThatIsNoPointOnTheCurveIsNoKey()
    {
        using var key = LanDeviceKey.Create();
        var keys = key.Public.AsSpan().ToArray();

        foreach (var at in new[] { 0, 1, 64, 65, 129 })
        {
            var changed = (byte[])keys.Clone();
            changed[at] ^= 1;
            LanPeerKey.TryRead(changed, out _).ShouldBeFalse($"byte {at}");
            LanPeerKey.TryParse("p256." + Base64Url.EncodeToString(changed), out _).ShouldBeFalse($"byte {at}");
        }
        LanPeerKey.TryRead(new byte[130], out _).ShouldBeFalse("nothing but zeros");
        LanPeerKey.TryRead(keys.AsSpan(1), out _).ShouldBeFalse("a byte short");
        LanPeerKey.TryParse("p384." + key.Public.ToString()[5..], out _).ShouldBeFalse("another curve");
        Should.Throw<CryptographicException>(() => key.Agreement.Agree(new byte[65]));
    }

    /// <summary>The field's own order is the number that is a coordinate only if nobody checks: it means zero.</summary>
    [Fact]
    public void ACoordinateAsLargeAsTheFieldIsNoKey()
    {
        // (0, y) is on the curve, and (p, y) is the same point written wrongly.
        var y = "66485c780e2f83d72433bd5d84a06bb6541c2af31dae871728bf856a174f93f4";
        P256.IsPublicKey(Convert.FromHexString("04" + new string('0', 64) + y)).ShouldBeTrue();
        P256.IsPublicKey(Convert.FromHexString("04ffffffff00000001000000000000000000000000ffffffffffffffffffffffff" + y)).ShouldBeFalse();
    }
}
