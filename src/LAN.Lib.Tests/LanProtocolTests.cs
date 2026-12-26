using System;
using System.Collections.Generic;
using System.Linq;
using LAN.Lib;
using Shouldly;
using Xunit;

namespace LAN.Lib.Tests;

public class LanProtocolTests
{
    [Fact]
    public void TheDiscoveryPortIsOutsideTheWindowsDynamicRange()
    {
        // 49152-65535 is where Windows carves its Hyper-V / WSL / Docker port exclusions; a well-known port
        // in there fails to bind (WSAEACCES) on an ordinary developer box, which is how 52821 died.
        LanProtocol.DiscoveryPort.ShouldBeLessThan(49152);
        LanProtocol.DiscoveryPort.ShouldBeGreaterThan(1023);
    }

    [Fact]
    public void Announce_RoundTrips_CoreFields()
    {
        var line = LanProtocol.EncodeAnnounce("peer-abc", "tianwen-server", 1888, "Observatory PC");

        var msg = LanProtocol.Parse(line);

        msg.Kind.ShouldBe(LanMessageKind.Announce);
        msg.PeerId.ShouldBe("peer-abc");
        msg.Service.ShouldBe("tianwen-server");
        msg.Port.ShouldBe(1888);
        msg.Name.ShouldBe("Observatory PC");
    }

    [Theory]
    [InlineData("Alice Smith")]     // spaces would split tokens without url-encoding
    [InlineData("møøse 🐴")]        // unicode
    [InlineData("a b\u00A0c")]      // whitespace variety
    [InlineData("👩\u200D🚀")]       // two signs joined into one
    [InlineData("نی\u200Cما")]      // and two letters kept apart, which some names need
    public void Announce_NameWithSpecialChars_SurvivesEncoding(string name)
    {
        var msg = LanProtocol.Parse(LanProtocol.EncodeAnnounce("id", "svc", 1, name));

        msg.Kind.ShouldBe(LanMessageKind.Announce);
        msg.Name.ShouldBe(name);
    }

    [Fact]
    public void Announce_ServiceWithSpaces_SurvivesEncoding()
    {
        var msg = LanProtocol.Parse(LanProtocol.EncodeAnnounce("id", "my service", 1, "n"));

        msg.Kind.ShouldBe(LanMessageKind.Announce);
        msg.Service.ShouldBe("my service");
    }

    [Fact]
    public void Announce_EmptyName_RoundTripsAsEmpty()
    {
        var msg = LanProtocol.Parse(LanProtocol.EncodeAnnounce("id", "svc", 1, ""));

        msg.Kind.ShouldBe(LanMessageKind.Announce);
        msg.Name.ShouldBe("");
    }

    [Fact]
    public void Announce_Properties_RoundTrip()
    {
        var props = new Dictionary<string, string>
        {
            [LanProtocol.PropNodeId] = "abc123",
            [LanProtocol.PropMachineName] = "My Laptop", // spaces survive (url-encoded)
            [LanProtocol.PropPid] = "4242",
            ["ver"] = "4.2.1",
        };

        var msg = LanProtocol.Parse(LanProtocol.EncodeAnnounce("id", "svc", 1, "Seb", props));

        msg.Properties.ShouldNotBeNull();
        msg.Properties[LanProtocol.PropNodeId].ShouldBe("abc123");
        msg.Properties[LanProtocol.PropMachineName].ShouldBe("My Laptop");
        msg.Properties[LanProtocol.PropPid].ShouldBe("4242");
        msg.Properties["ver"].ShouldBe("4.2.1");
    }

    [Fact]
    public void Announce_PropertyValueWithEquals_SurvivesEncoding()
    {
        // A value containing '=' must not confuse the key=value split.
        var props = new Dictionary<string, string> { ["token"] = "a=b=c" };

        var msg = LanProtocol.Parse(LanProtocol.EncodeAnnounce("id", "svc", 1, "n", props));

        msg.Properties.ShouldNotBeNull();
        msg.Properties["token"].ShouldBe("a=b=c");
    }

    [Fact]
    public void Announce_WithoutProperties_ParsesWithEmptyBag()
    {
        var msg = LanProtocol.Parse(LanProtocol.EncodeAnnounce("id", "svc", 1, "Seb"));

        msg.Kind.ShouldBe(LanMessageKind.Announce);
        msg.Properties.ShouldNotBeNull();
        msg.Properties.Count.ShouldBe(0);
    }

    /// <summary>What an application is given to connect to is an address and a port, so without a port there is nothing.</summary>
    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("65536")]
    [InlineData("99999")]
    [InlineData("99999999999999999999")]
    [InlineData("http")]
    public void Announce_WithAPortThatIsNone_IsNoAnnounce(string port)
    {
        LanProtocol.Parse($"SALAN 1 ANNOUNCE id svc {port} name node=n1").Kind.ShouldBe(LanMessageKind.Unknown);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(65535)]
    public void Announce_WithTheFirstPortOrTheLast_RoundTrips(int port)
    {
        var msg = LanProtocol.Parse(LanProtocol.EncodeAnnounce("id", "svc", port, "n"));

        msg.Kind.ShouldBe(LanMessageKind.Announce);
        msg.Port.ShouldBe(port);
    }

    /// <summary>Applications print what they hear: all of it only shows, and does nothing to the screen it is shown on.</summary>
    [Fact]
    public void Announce_WithAControlCharacterAnywhere_IsNoAnnounce()
    {
        foreach (var c in ControlCharacters)
        {
            var encoded = Uri.EscapeDataString(c.ToString());
            string[] lines =
            [
                $"SALAN 1 ANNOUNCE i{c}d svc 1 name node=n1", // the id is sent as it is, and so are the keys
                $"SALAN 1 ANNOUNCE id s{encoded}vc 1 name node=n1",
                $"SALAN 1 ANNOUNCE id svc 1 na{encoded}me node=n1",
                $"SALAN 1 ANNOUNCE id svc 1 na{c}me node=n1",
                $"SALAN 1 ANNOUNCE id svc 1 name node=n{encoded}1",
                $"SALAN 1 ANNOUNCE id svc 1 name node=n1 mach=x{encoded} pid=1",
                $"SALAN 1 ANNOUNCE id svc 1 name no{c}de=n1",
            ];
            for (var i = 0; i < lines.Length; i++)
            {
                LanProtocol.Parse(lines[i]).Kind.ShouldBe(LanMessageKind.Unknown, $"U+{(int)c:X4} in line {i}");
            }
        }
        LanProtocol.Parse("SALAN 1 ANNOUNCE id svc 1 name node=n1\r\n").Kind.ShouldBe(LanMessageKind.Announce, "the end of the line is not in it");
    }

    /// <summary>A datagram can be sixteen times as long as anything we announce. One that long is none of ours, wherever its length is.</summary>
    [Fact]
    public void Announce_OfMoreThanItsLength_IsNoAnnounce()
    {
        string Line(int characters, string start, string end) => start + new string('n', characters - start.Length - end.Length) + end;
        (string Start, string End)[] lines =
        [
            ("SALAN 1 ANNOUNCE id svc 1 ", ""), ("SALAN 1 ANNOUNCE id svc 1 name node=", ""), ("SALAN 1 ANNOUNCE ", " svc 1 name"), ("SALAN 1 BYE ", ""),
        ];

        foreach (var (start, end) in lines)
        {
            LanProtocol.Parse(Line(LanProtocol.MostCharacters, start, end)).Kind.ShouldNotBe(LanMessageKind.Unknown, start);
            LanProtocol.Parse(Line(LanProtocol.MostCharacters + 1, start, end)).Kind.ShouldBe(LanMessageKind.Unknown, start);
        }
        LanProtocol.Parse(LanProtocol.EncodeAnnounce("id", "svc", 1, new string('望', 200))).Name.Length.ShouldBe(200, "a long name is one still");
    }

    /// <summary>A name with a tab in it must not keep its node from being seen, so it is announced without.</summary>
    [Fact]
    public void Announce_LeavesOutTheControlCharactersOfWhatItIsGiven()
    {
        foreach (var c in ControlCharacters)
        {
            var msg = LanProtocol.Parse(LanProtocol.EncodeAnnounce("id", $"s{c}vc", 1, $"{c}na{c}me", new Dictionary<string, string> { ["ver"] = $"4{c}.2" }));

            msg.Kind.ShouldBe(LanMessageKind.Announce, $"U+{(int)c:X4}");
            msg.Service.ShouldBe("svc");
            msg.Name.ShouldBe("name");
            msg.Properties.ShouldNotBeNull();
            msg.Properties["ver"].ShouldBe("4.2");
        }
        LanProtocol.Parse(LanProtocol.EncodeAnnounce("id", "svc", 1, "\t")).Name.ShouldBe("", "nothing is left of it");
    }

    /// <summary>C0, DEL and C1, the line and the paragraph separator, and all that turn the writing direction (Unicode's Bidi_Control).</summary>
    private static readonly char[] ControlCharacters =
    [
        .. Enumerable.Range(0x00, 0x20).Select(c => (char)c), .. Enumerable.Range(0x7F, 0x21).Select(c => (char)c),
        '\u2028', '\u2029',
        '\u061C', '\u200E', '\u200F', '\u202A', '\u202B', '\u202C', '\u202D', '\u202E', '\u2066', '\u2067', '\u2068', '\u2069',
    ];

    [Fact]
    public void Bye_RoundTrips_PeerId()
    {
        var msg = LanProtocol.Parse(LanProtocol.EncodeBye("peer-x"));

        msg.Kind.ShouldBe(LanMessageKind.Bye);
        msg.PeerId.ShouldBe("peer-x");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("hello world")]                    // wrong magic
    [InlineData("SALAN 1")]                         // no verb
    [InlineData("SALAN 1 ANNOUNCE id svc 1")]       // announce missing name (only 6 tokens)
    [InlineData("CHESSLAN 1 ANNOUNCE id svc 1 n")]  // foreign magic on the shared port
    public void Parse_ForeignOrGarbled_ReturnsUnknown(string line)
    {
        LanProtocol.Parse(line).Kind.ShouldBe(LanMessageKind.Unknown);
    }
}
