using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace LAN.Lib;

/// <summary>The kind of a decoded discovery message. <see cref="Unknown"/> is a foreign/garbled
/// datagram that must be ignored — the discovery port is deliberately shared across every SharpAstro
/// app, so a datagram that isn't one of ours (or is malformed) is simply skipped.</summary>
public enum LanMessageKind
{
    Unknown,
    Announce,   // "I'm here: this is my service, name, port and properties"
    Bye,        // "I'm leaving" (prompt removal; expiry is the fallback)
}

/// <summary>
/// A decoded discovery message. <see cref="Kind"/> says which fields are meaningful:
/// Announce carries PeerId/Service/Port/Name + a <see cref="Properties"/> bag; Bye carries PeerId only.
/// </summary>
public readonly record struct LanMessage(
    LanMessageKind Kind,
    string PeerId = "",
    string Service = "",
    int Port = 0,
    string Name = "",
    IReadOnlyDictionary<string, string>? Properties = null);

/// <summary>
/// The discovery wire format — deliberately plain, space-separated ASCII text (no reflection-JSON, so
/// the library stays AOT/trim-clean). Every datagram is one line prefixed with a magic word + version
/// so a foreign datagram on the shared discovery port is ignored rather than misparsed. Free text (the
/// display name and property values) is URL-encoded so it can never contain a token-splitting space.
///
/// <para><b>Shared broadcast domain.</b> All SharpAstro apps broadcast on the one
/// <see cref="DiscoveryPort"/> with the one <see cref="Magic"/>; a consumer filters the peers it cares
/// about by <see cref="LanMessage.Service"/> (see <see cref="IPeerTable.PeersOf"/>). This keeps a single
/// socket per host (<c>ReuseAddress</c> lets several apps share it) instead of a port per app.</para>
///
/// <para><b>Extensibility.</b> The ANNOUNCE verb carries an open <c>key=value</c> property bag after its
/// fixed fields, so an app can advertise extra facts (a stable node id, a version, a capability flag)
/// without a wire-format bump. Well-known keys are defined here (<see cref="PropNodeId"/> etc.); anything
/// else rides along in <see cref="LanMessage.Properties"/> untouched.</para>
/// </summary>
public static class LanProtocol
{
    /// <summary>Magic prefix identifying our datagrams on the shared port.</summary>
    public const string Magic = "SALAN";

    /// <summary>Protocol version — bumped only on an incompatible wire change.</summary>
    public const int Version = 1;

    /// <summary>
    /// Fixed UDP port every SharpAstro app broadcasts/listens on for discovery.
    /// <para><b>Below 49152 on purpose.</b> Windows' dynamic port range is 49152-65535 and Hyper-V, WSL and
    /// Docker carve their port exclusions out of it (<c>netsh int ipv4 show excludedportrange protocol=udp</c>);
    /// the original 52821 landed inside one on an ordinary developer box and every bind failed with WSAEACCES
    /// (10013), which took the whole GUI down at DI resolution. 38821 is in the registered range, unassigned,
    /// and no OS reserves it dynamically. Changing it is a wire-incompatible change (old and new nodes simply
    /// never hear each other), hence LAN.Lib 2.0. A host that must use another port sets
    /// <see cref="LanDiscoveryOptions.DiscoveryPort"/>; every node on the LAN has to agree.</para>
    /// </summary>
    public const int DiscoveryPort = 38821;

    /// <summary>Well-known property key: a stable, persisted node identity (survives restarts).</summary>
    public const string PropNodeId = "node";

    /// <summary>Well-known property key: the announcer's machine name (for disambiguating look-alikes).</summary>
    public const string PropMachineName = "mach";

    /// <summary>Well-known property key: the announcer's OS process id.</summary>
    public const string PropPid = "pid";

    /// <summary>Well-known property key (2.4): the announcer's own LAN address, the one its default route leaves by.
    /// A node with a WSL/Hyper-V/Docker virtual adapter broadcasts out of that adapter as well, and a peer hears it
    /// from a 172.x sender address that nothing else on the LAN can reach; this says where to reach it. A 2.3
    /// receiver ignores it (the bag is open), so announcing it breaks nobody.</summary>
    public const string PropAddress = "addr";

    /// <summary>The most characters of a datagram of ours. An announce has a few hundred: ids, names, a few properties, and
    /// nine for each character of a name that is not written in ASCII.</summary>
    internal const int MostCharacters = 4096;

    private static readonly IReadOnlyDictionary<string, string> EmptyProps =
        new Dictionary<string, string>(0);

    /// <summary>Encode an ANNOUNCE datagram. <paramref name="properties"/> keys must be simple
    /// identifiers (letters/digits/underscore, no spaces or <c>=</c>); values are URL-encoded and may
    /// contain anything. The control characters in a text are left out, since an announce that has one is none
    /// (<see cref="Parse"/>). So is one of more than 4096 characters, which nobody hears.</summary>
    public static string EncodeAnnounce(
        string peerId, string service, int port, string name,
        IReadOnlyDictionary<string, string>? properties = null)
    {
        var sb = new StringBuilder();
        sb.Append(Magic).Append(' ').Append(Version).Append(" ANNOUNCE ")
          .Append(peerId).Append(' ').Append(Encode(service)).Append(' ')
          .Append(port).Append(' ').Append(Encode(name));

        if (properties is not null)
        {
            foreach (var kv in properties)
            {
                sb.Append(' ').Append(kv.Key).Append('=').Append(Encode(kv.Value));
            }
        }

        return sb.ToString();
    }

    public static string EncodeBye(string peerId) => $"{Magic} {Version} BYE {peerId}";

    /// <summary>Parse one datagram. Returns <see cref="LanMessageKind.Unknown"/> for anything that
    /// isn't a well-formed message of ours (never throws). An announce is one only with a port from 1 to
    /// 65535, since where to connect to is what it says, and without control characters in its ids, its name
    /// and its properties, since applications print them. Line and paragraph separators count as such, and so
    /// do the characters that turn the writing direction. A datagram of more than 4096 characters is none of ours
    /// either: what is announced is held and drawn for as long as it is heard.</summary>
    public static LanMessage Parse(string line)
    {
        if (string.IsNullOrWhiteSpace(line) || line.Length > MostCharacters)
            return default;

        var text = line.Trim();
        var t = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // Need at least: magic, version, verb.
        if (t.Length < 3 || t[0] != Magic)
            return default;

        // t[1] is the version; an unknown future version still parses best-effort by verb.
        return t[2] switch
        {
            // magic, version, verb, peerId, service, port, name (= 7 tokens), then optional k=v props.
            "ANNOUNCE" when t.Length >= 7
                && ushort.TryParse(t[5], NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port > 0
                && !Uri.UnescapeDataString(text).Any(IsControl) =>
                new LanMessage(LanMessageKind.Announce, PeerId: t[3], Service: Decode(t[4]),
                    Port: port, Name: Decode(t[6]), Properties: ParseProps(t, 7)),
            "BYE" when t.Length >= 4 =>
                new LanMessage(LanMessageKind.Bye, PeerId: t[3]),
            _ => default,
        };
    }

    private static IReadOnlyDictionary<string, string> ParseProps(string[] tokens, int start)
    {
        if (start >= tokens.Length)
            return EmptyProps;

        Dictionary<string, string>? props = null;
        for (var i = start; i < tokens.Length; i++)
        {
            var tok = tokens[i];
            // A URL-encoded value can never contain a raw '=', so the first '=' always splits key/value.
            var eq = tok.IndexOf('=');
            if (eq <= 0)
                continue; // malformed token — skip, never throw
            props ??= new Dictionary<string, string>();
            props[tok[..eq]] = Decode(tok[(eq + 1)..]);
        }

        return props ?? EmptyProps;
    }

    // Empty strings would produce a zero-length token that RemoveEmptyEntries drops, shifting every
    // field after it — so an empty string is encoded as a "-" sentinel (and decoded back to empty).
    private static string Encode(string s)
    {
        var text = string.IsNullOrEmpty(s) ? "" : string.Concat(s.Where(c => !IsControl(c)));
        return text.Length == 0 ? "-" : Uri.EscapeDataString(text);
    }

    private static string Decode(string s) => s == "-" ? "" : Uri.UnescapeDataString(s);

    // What does something to a screen or a log and does not show on it: C0, DEL and C1, the line and the paragraph
    // separator, and what turns the writing direction (Unicode's Bidi_Control). Not the joiners that some scripts and
    // signs are written with.
    private static bool IsControl(char c) =>
        char.IsControl(c)
        || c is '\u2028' or '\u2029'
            or '\u061C' or '\u200E' or '\u200F' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069');
}
