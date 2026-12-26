# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this is

`LAN.Lib` is a zero-dependency (beyond MS DI/Hosting abstractions) .NET library for LAN peer
discovery: a symmetric UDP announce beacon plus a self-expiring peer table, over a single shared
broadcast domain, filtered by service name. AOT/trim-friendly, `TimeProvider`-driven so cadence and
expiry are deterministic in tests. See `README.md` for the full pitch and usage example.

Discovery is deliberately UDP-only: its whole job is to tell an app *which address:port* to open a
session/control channel (TCP, WebSocket, HTTP, …) to. That channel is the consuming app's concern,
outside this library. So is how an invite travels: **`LanInvites<T>` and `LanGrants` (2.1) carry
nothing over the network.** They hold the RULES of asking a peer's person for something (one invite
at a time, alive only while its asker is, an answer that names what it answers) and of the lasting
capability an acceptance leaves (a hashed bearer token, verified in constant time, revoked), lifted
out of chess's lobby so that TianWen's node, whose request arrives over HTTP and is answered by a
different client of the same machine, keeps chess's rules instead of a second copy of them.

## Commands

The solution file is `LAN.Lib.slnx` (the new XML solution format) at the repo root.

```bash
dotnet restore
dotnet build
dotnet test                                                    # run everything
dotnet test src/LAN.Lib.Tests                                   # test project directly
dotnet test --filter "FullyQualifiedName~LanDiscoveryTests.Bye_RemovesPeer"   # single test
```

`LAN.Lib.csproj` has `GeneratePackageOnBuild=true`, so a plain `dotnet build` also produces a
`.nupkg` under `src/LAN.Lib/bin/<Config>/`.

Package versions are centrally managed in `Directory.Packages.props`
(`ManagePackageVersionsCentrally=true`) — add a new dependency's version there, not as a version
attribute on the `PackageReference` in the `.csproj`. `nuget.config` restricts restore to
`nuget.org` only via package source mapping.

CI (`.github/workflows/dotnet.yml`) runs on push/PR to `main`: restore → build (Release) → test →
upload the `.nupkg` artifact; a second job pushes to nuget.org, gated on **push to `main`** (so a PR
run shows it as `skipping`, which is correct, not a failure). Note what that gating means in practice:
**merging to `main` publishes.** There is no separate release trigger to forget or to fire on purpose.
The one other way out is a PR labelled `preview`, whose package goes to nuget.org as a permanent prerelease
(`3.1.471-pr20`) for a consumer that cannot wait for the release; `PILOT.md` has the rule ("Packages first").

The version's Major.Minor lives in **exactly one place — `VersionMajorMinor` in the repo-root
`Directory.Build.props`** — and CI reads it back with
`dotnet msbuild Directory.Build.props -getProperty:VersionMajorMinor`, so it cannot drift from what the
packages declare. Bump that one line: minor for a feature addition, major for a breaking change. Do not
restate a version in `LAN.Lib.csproj`; the file holds `VersionMajorMinor`, a conditional
`VersionPrefix` defaulting to `$(VersionMajorMinor).0` for local packs, and an **unconditional**
`AssemblyVersion` of `$(VersionMajorMinor).0.0`. `AssemblyVersion` is unconditional on purpose, because
it is the one value CI does *not* stamp (it passes `-p:Version` and `-p:FileVersion` only), so a csproj
literal would quietly win for assembly identity in the build that actually ships.

The published version is `X.Y.<run_number><run_attempt>+<sha>`, and the run attempt is **concatenated,
not a separate component** — run 12, attempt 1 of `2.0` publishes as `2.0.121`, not `2.0.12.1`. Every
push to `main` therefore republishes the current X.Y under a new build counter, which downstream
`X.Y.*` floating pins pick up on their next restore with no props change anywhere.

**The release notes live in that workflow's `env:` comment block, newest entry last** — in the yml
because entries contain `--`, which XML forbids inside a comment, so `Directory.Build.props` cannot
hold them. Write the entry in the SAME commit as the `VersionMajorMinor` bump. Remembering it
afterwards means either an extra commit or amending a published one, and either way burns a second
build-counter publish of the same X.Y; 2.0 shipped that way, its newest note still describing 1.2.
Say what changed, what is NOT included, and flag a behaviour or wire change explicitly — a consumer
on a floating pin has no other warning.

## Architecture

Everything lives in `src/LAN.Lib` (the library) and `src/LAN.Lib.Tests` (xunit.v3 + Shouldly).
Reading these files in order builds the full picture:

- **`LanProtocol`** — the wire format: plain space-separated ASCII (no JSON/reflection, keeps the
  package AOT/trim-clean), one line per datagram, prefixed with a magic word (`SALAN`) + version so
  a foreign/malformed datagram on the shared port is silently ignored rather than misparsed.
  `ANNOUNCE` carries peer id/service/port/name plus an open `key=value` property bag (URL-encoded
  values) for forward-extensibility without a wire bump; `BYE` carries just the peer id.
  **An announce needs a port from 1 to 65535 and no control character anywhere** (3.3), since applications connect to
  the one and print the rest. `Parse` looks at the whole decoded line, so no field can be forgotten, and `EncodeAnnounce`
  leaves such characters out, so a node whose name has one is still heard. A datagram of more than 4096 characters
  (`MostCharacters`) is none of ours either: ours have a few hundred, and what is announced is held and drawn.
  `DiscoveryPort` is **38821**, and the value is load-bearing: it must stay BELOW 49152, because
  49152-65535 is the Windows dynamic range out of which Hyper-V, WSL and Docker carve port exclusions
  (`netsh int ipv4 show excludedportrange protocol=udp`). The original 52821 landed inside one on an
  ordinary box and every bind failed with WSAEACCES. Moving it is wire-incompatible — old and new
  nodes simply never hear each other — which is what made it LAN.Lib 2.0 rather than a minor.

- **`ILanTransport`** — the one abstraction point: `BroadcastAsync(text)` + a `DatagramReceived`
  event, plus `Degradation` — null when healthy, otherwise one sentence saying what this transport
  cannot do. It is a DEFAULT interface member so a fake or bespoke transport need not know the
  concept. `UdpLanTransport` is the real backend (one UDP socket, `ReuseAddress` + `EnableBroadcast`,
  a background receive loop). Its constructor **must not throw on a failed bind**: it runs at DI
  resolution, so throwing took a whole consuming GUI down before its first frame over an optional
  feature. It catches the `SocketException` and degrades to announce-only instead — sending from an
  unbound socket still works, so the node is heard but deaf — which `LanDiscoveryHostedService` logs
  once and `LanDiscovery` re-exposes for a host driving discovery directly. Nothing else acts on it:
  discovery is best-effort by nature and the app must stay usable without it. Its receive loop goes on
  whatever a listener throws (3.3): one that ended would leave the node deaf, and nothing would say so.
  Tests never touch a real
  socket: `FakeLanBus`/`FakeLanTransport` in
  the test project simulate the shared broadcast domain in-memory, including the self-echo real UDP
  produces (a broadcast reaches the sender's own listener too) — this is what exercises
  `LanDiscovery`'s own-peer-id filter.

- **`LanDiscovery`** — the core: implements `IPeerTable` and owns the beacon timer (via injected
  `TimeProvider`, so tests drive cadence/expiry deterministically with `FakeTimeProvider.Advance`
  instead of real delays), the live peer table (`ConcurrentDictionary<string, LanPeer>` — reads
  from `Peers`/`PeersOf` must be safe against the single datagram-handling writer, but writes
  themselves are already serialized so no extra locking is needed), self-expiry (`Prune`, called
  every beacon tick), and the `Changed` event (fires on add/bye/expire, not on a refresh of a
  known peer). The table holds `MaxPeers` (1000): a new peer waits for room, a known one is always refreshed.

- **`LanIdentity`** — two distinct ids, easy to conflate: `PeerId` is minted fresh per process and
  never persisted (its only job is the self-echo filter — persisting it was what made two instances
  on one machine share an id and silently ignore each other). `NodeId` is the opposite: minted once
  and persisted to `StableNodeIdPath` so a consumer can recognise a node across restarts as its
  address changes; empty for a pure listen-only consumer.

- **`LanPeer`** — the peer record; `ResolveLabels` progressively disambiguates look-alike display
  names across a peer list (name → + machine name → + ascending-PID suffix), only adding as much
  detail as needed to keep a unique name clean.

- **`LanInvites<T>`**: the answering side of an invite, transport-free: a single slot (a second
  offer is refused while one waits), an invite withdrawn by the app (`Withdraw`, a socket closing) or
  by a presence lapse (`Seen` on each poll), an answer by id so a stale answer accepts nothing, and
  the outcome readable by the asker for `OutcomeRetention`. The whole state is ONE immutable record
  replaced by compare-and-swap, never a lock, because a UI reads `Pending` every frame. **An update
  reads the state BEFORE the clock**: `LanInvitesTests` races two offers by running the second from
  inside the clock read, which is the only way to put it between the first's read and its write
  deterministically (a many-threads test never overlapped them and passed with the CAS deleted).

- **`LanGrants`**: the lasting capability an acceptance turns into: a 256-bit bearer token minted
  once and kept only as its SHA-256 (through the app's `ILanGrantStore`), `TryVerify` in constant
  time over a lock-free array (3.1: or a paired machine's key, `GrantAsync(label, key)` and `TryFind`, with an empty hash
  no token matches), and grant and revoke serialized by one `SemaphoreSlim` and saved BEFORE
  they take effect in memory, so a refused save changes nothing and two racing writes lose nothing.

- **`LanDeviceKey` / `LanPeerKey`, `LanPairingAnswerer` / `LanPairingAsker` / `LanPairingLimit` / `LanCodeEntry`,
  `LanSessionAsk` / `LanSession`** (3.1):
  paired machines encrypt what they say to each other, transport-free like the rest. **docs/paired-encryption.md is the
  format and a contract between versions**: a change to the bytes is a new suite number. Its vectors come from a second
  implementation (`docs/paired-encryption.vectors.py`, Python), and `NoiseIkTests` checks the handshake against the Noise
  project's own vector, so a failing vector means the code is wrong, not the file. What must stay as it is:
  - **The pairing's order.** The answerer commits before it sees the asker's key, reveals ONCE per commitment, and the
    signatures stay out of the code (a signer can make many, and would search them for a matching code). Each of those is
    what makes six digits enough, and each has a test that forges what it stops.
  - **The two codes are typed, each on the machine that did not show it** (3.3), and `LanCodeEntry` compares. `Code` goes from
    the asker's screen to the answerer, and only when it is right does the answerer show `Reply`, which goes back. So nobody
    can say yes without having looked, and the answerer's yes comes by the person and not over the network. `Reply` is an
    init-only property, since consumers are compiled against the record's constructor and `Deconstruct`.
  - **`LanPairingLimit` counts the codes a machine gives out, on both sides of a pairing.** The order alone leaves somebody
    in the middle free to keep one side waiting and start over with the other, 432 times a second in pilot's second review
    of #19. No order of messages stops that. It takes a code at the last moment before one is known outside, so a refused
    message takes none, and it counts per machine and not per asker, since a new key costs nothing. With a file (3.2) the
    count outlasts the program, for a command such as `pilot connect` that runs once per pairing. The file is read and
    written while held open alone, never moved into place, or two programs would both take the last code; and one that
    cannot be written throws, since going on without it would be no limit, and nobody would know.
  - **The session's prologue holds the answerer's whole key.** Pairing proves the signing half and only vouches for the
    agreement half, and the handshake knows the answerer by the agreement half alone. With one half, a machine that paired
    with somebody else's agreement key could pass a hello on to its owner, who would carry out the command (pilot's review
    of #19 did it). So a `LanPeerKey` is compared whole, everywhere.
  - **`NoiseIk` is the specification**, mix for mix. `IAgreementKey` exists so the published Curve25519 vector can run
    through it; the library itself uses P-384 only, and is not to go back to a 256-bit curve (under suspicion since
    December 2026; the format's page says why). What comes next is ML-KEM on top, as a second suite.
  - **`Seal` counts under a lock** before it encrypts: one number used twice under AES-GCM gives the key stream away.
  - **`TryOpen` checks the tag before it judges the number**, so only a message really sealed is called repeated or early.
  - **`P384.IsPublicKey`** checks every key from outside, not leaving it to the platform's import.
  - **`LanPeerKey` names its own JSON converter**, because an app may keep `LanGrant`s with its own serializer (tianwen's
    node does, source-generated). Text it cannot read throws, since "no key" would be lost at the next save.
  - **A key has one text** (3.3). `TryParse` writes what it read out again and compares, since .NET's base64url decoder passes
    over blanks and padding, and an app may look a machine up by its text.
  - The app keeps the private key and asks `LanGrants.TryFind` on every message, since a revoke does not end a session.

- **`LanSessionStream`** (3.4): a session as a `Stream` over whatever carries bytes in order, so HTTP and its WebSockets run
  over it unchanged. The frames are in docs/paired-encryption.md. What must stay as it is:
  - **Nothing goes out before the other end has proved its key**, and there is no way back to plain text: a refusal is a
    `LanConnectRefusedException`, and a connection that ends without an answer an `IOException` of nobody's.
  - **A write that failed, was cancelled or was refused at the limit is the last** (`_cut`), however small the next one is: the
    other end would read on without what was left out.
  - **A cancelled read loses nothing** (`_sealed` is a field), since Kestrel and HttpClient go on with a connection after one.
  - **`AnswerAsync` answers whoever made a hello for this key**, paired or not, so the start tells nobody who is paired. What
    `Peer` may do is asked of the grants on every request.

- **`LanDeviceKeys`** (3.4): the application's one key, made at the first pairing over its `ILanKeyStore`. **A key that cannot
  be read is never replaced by itself**, and the note beside it (`device-key.json`) is what tells "lost" from "never had one".
  The maker keeps the key BEFORE it writes the note and a reader looks for the note BEFORE the key, so one that looks while
  another program makes the key is not told that it is gone.

- **`LanHostNames`**: who an address is, by name, for a peer that cannot ask: the reverse lookup's name
  counted only when it resolves back to the same address (forward-confirmed; an IPv4 address seen
  through an IPv6 socket is the IPv4 address). Cached per address, a miss included, and bounded by its
  own budget, never the caller's token, so a caller that gives up leaves the answer for the next and a
  resolver that ignores its token still cannot hold a request. `DnsHostNameResolver` is the machine's
  resolver; tests answer through `IHostNameResolver`.

- **`LanClockOffset`** (2.2): how far a peer's clock is ahead of this one, transport-free (the caller stamps its
  clock as a request leaves and as the answer arrives, the peer stamps its own into the answer). NTP's midpoint,
  taken from the sample with the SHORTEST round trip of the last `Window` (a slow answer says as much about the
  network as about the clock; the newest wins a tie, so a stepped clock is followed within a window). **A
  `MinValue` or `MaxValue` is a peer's "never" and "no end", not a time, and `ToLocal`/`ToPeer` return it as it is**:
  shifting `MinValue` by a negative span threw on the render thread of every window attaching to a running rig.
  Any other time is clamped to the calendar. Lock-free (one immutable state, compare-and-swap), since a UI reads it
  every frame.

- **`LanAsk` / `ILanHeldTokens` / `LanHeldTokenFile`** (2.4): the client half of a grant, beside `LanInvites`/`LanGrants`
  and, like them, carrying nothing over the network (two delegates, offer and read, are the app's wire). `LanAsk.RunAsync`
  reads the ticket on `Task.Delay(interval, TimeProvider)` so tests advance a `FakeTimeProvider`; an accepted read with no
  token is read again; a read that failed is `Pending`. The store is deliberately SYNCHRONOUS (a UI reads it while drawing)
  and reads the file afresh on every call, so two processes see each other's saves; a broken file is empty, never a throw.

- **Announce address** (2.4): an announce carries `addr` (`LanProtocol.PropAddress`), the default-route address from
  `LanAddress.DefaultRoute` (a connected UDP socket, nothing sent), because a node with a WSL/Hyper-V/Docker adapter is
  also heard from that adapter's 172.x address. `LanDiscovery.AddOrRefresh` prefers `addr` over the sender address, but
  ONLY when the sender is a private address and `addr` is reachable (not loopback/link-local/multicast), so a public
  sender cannot be redirected. Wire compatible with 2.3 both ways (the property bag is open). Tests set
  `LanDiscoveryOptions.AnnounceAddress` so none depends on the machine's routing table.

- **`LanNeighbours` / `ILanNeighbourTable` / `ILanLinks`** (2.5): the MAC behind an IP on this link, from the operating
  system's neighbour table, for a device an address names badly (a WiFi dongle is 192.168.4.1 in every mount). Like
  `LanHostNames` it is built directly, not registered in DI, and sends nothing by default. **It answers the HOST's own
  MAC or null, never the router's**: null for loopback/unspecified/multicast/broadcast, for an address outside every
  local subnet (`ILanLinks`, default `NetworkInterfaceLinks`; such an address would answer from the router's entry), and
  for a row with no address (`LanNeighbourEntry.IsUsable`: incomplete, unreachable, all-zero, all-ones). Bounded by
  `LookupBudget` on its own clock plus `WaitAsync`, so a table that ignores its token cannot hold the caller; not cached.
  `LanNeighbourTables.ForThisMachine` picks the table: `WindowsNeighbourTable` (`GetIpNetTable2` through
  `LibraryImport`, the one `AllowUnsafeBlocks` in the library; IPv4 and IPv6; the row-to-entry mapping is the pure
  `WindowsNeighbourRows`, tested from hand-built `MibIpNetRow2`s on every platform, with the struct's size and offsets
  asserted), `LinuxNeighbourTable` (`/proc/net/arp`, IPv4 only, a pure `ParseProcNetArp`), and for macOS and anything else
  the empty table (macOS's is a sysctl routing-socket dump that cannot be verified from the machines this is built on).
  **The `SendARP` fill (`new WindowsNeighbourTable(fillMissing: true)`) is off by default on purpose**: a proxy-ARP router
  answers for any address on its subnet with its own MAC (measured: an unused address on a home network came back as the
  gateway's), so a fill would name the router for a peer that has gone. It runs on a pool thread, is waited on only as
  long as the token, and at most two are out per table. `LiveNeighbourTests` reads the real table and is skipped unless
  `LANLIB_LIVE_NEIGHBOURS=1`, so CI never runs it.

- **`LanDiscoveryOptions`** / **`ServiceCollectionExtensions.AddLanDiscovery`** — DI wiring.
  `ILanTransport` is registered with `TryAddSingleton` specifically so a test (or an app with a
  bespoke transport) can register its own beforehand and have it left in place.
  **`LanDiscoveryHostedService`** just bookends `LanDiscovery`'s lifetime for the generic host
  (`StartAsync` on startup, a best-effort `SendByeAsync` on shutdown) — the beacon timer itself
  drives the actual cadence, not this service's loop.

## Testing conventions

- `LanDiscovery` needs no host and no real sockets — construct it directly with a
  `FakeLanTransport` and a `FakeTimeProvider` (see `LanDiscoveryTests.NewDiscovery`).
- Async test methods that call `StartAsync`/`SendByeAsync` should pass
  `TestContext.Current.CancellationToken` (xunit.v3 convention; the analyzer flags a bare call).
