using System;
using System.Buffers.Text;
using System.Collections.Generic;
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
        using var otherCurve = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var text = key.Export();
        var parts = text.Split('.');

        string?[] notKeys =
        [
            null, "", "p384-private.", "p384-private.AAAA.AAAA", text[..^12], text + ".AAAA", "p384." + parts[1] + "." + parts[2],
            $"p384-private.{Base64Url.EncodeToString(otherCurve.ExportPkcs8PrivateKey())}.{parts[2]}",
            $"p384-private.{parts[1]}.{Base64Url.EncodeToString(otherCurve.ExportPkcs8PrivateKey())}",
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

        foreach (var at in new[] { 0, 1, 96, 97, 193 })
        {
            var changed = (byte[])keys.Clone();
            changed[at] ^= 1;
            LanPeerKey.TryRead(changed, out _).ShouldBeFalse($"byte {at}");
            LanPeerKey.TryParse("p384." + Base64Url.EncodeToString(changed), out _).ShouldBeFalse($"byte {at}");
        }
        LanPeerKey.TryRead(new byte[194], out _).ShouldBeFalse("nothing but zeros");
        LanPeerKey.TryRead(keys.AsSpan(1), out _).ShouldBeFalse("a byte short");
        LanPeerKey.TryParse("p256." + key.Public.ToString()[5..], out _).ShouldBeFalse("another curve");
        Should.Throw<CryptographicException>(() => key.Agreement.Agree(new byte[97]));
    }

    /// <summary>An application keeps the text and looks a machine up by it, so a machine has one and no other.</summary>
    [Fact]
    public void AKeyIsReadFromItsOwnTextOnly()
    {
        using var key = LanDeviceKey.Create();
        var text = key.Public.ToString();

        LanPeerKey.TryParse(text, out var read).ShouldBeTrue();
        read.ToString().ShouldBe(text);
        foreach (var other in OtherSpellings(text))
        {
            LanPeerKey.TryParse(other, out var none).ShouldBeFalse(other);
            none.ShouldBeNull();
        }
    }

    /// <summary>What a lenient reader takes for the same bytes: blanks, padding, and other values of the last digit's two spare bits.</summary>
    internal static IEnumerable<string> OtherSpellings(string text)
    {
        foreach (var blank in new[] { " ", "\t", "\r\n" })
        {
            yield return text + blank;
            yield return blank + text;
            yield return text.Insert("p384.".Length, blank);
            yield return text.Insert(text.Length / 2, blank);
        }
        yield return text + "=";
        const string Digits = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
        var last = Digits.IndexOf(text[^1]);
        (last % 4).ShouldBe(0, "194 bytes need four of the last digit's six bits");
        for (var spare = 1; spare < 4; spare++)
        {
            yield return text[..^1] + Digits[last + spare];
        }
    }

    /// <summary>The field's own order is the number that is a coordinate only if nobody checks: it means zero.</summary>
    [Fact]
    public void ACoordinateAsLargeAsTheFieldIsNoKey()
    {
        // (0, y) is on the curve, and (p, y) is the same point written wrongly.
        var y = "3cf99ef04f51a5ea630ba3f9f960dd593a14c9be39fd2bd215d3b4b08aaaf86bbf927f2c46e52ab06fb742b8850e521e";
        P384.IsPublicKey(Convert.FromHexString("04" + new string('0', 96) + y)).ShouldBeTrue();
        P384.IsPublicKey(Convert.FromHexString("04fffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffeffffffff0000000000000000ffffffff" + y)).ShouldBeFalse();
    }
}
