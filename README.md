# SharpAstro.LAN

Zero-dependency **LAN peer discovery** for .NET: a symmetric UDP announce beacon plus a
self-expiring peer table, over a single shared broadcast domain, filtered by service name.
`TimeProvider`-driven (so beacon cadence and expiry are deterministic in tests), AOT/trim
friendly, with a one-line DI extension for the .NET generic host. Beside it, the two halves of
**asking a peer's person for something**: the invite handshake's answering side, and the grants an
accepted invite leaves behind; **pairing**, after which two machines encrypt what they say to each
other; and **who an address is**, by its forward-confirmed host name.

Extracted and generalised from the LAN play in the `chess` project.

```bash
dotnet add package SharpAstro.LAN
```

Up to 2.5 the package was `LAN.Lib`, now deprecated in favour of this id; the assembly and the `LAN.Lib` namespace
kept their names.

## What it does

- **Symmetric discovery.** Every node broadcasts a small ASCII announce beacon (1 s) *and*
  listens for everyone else's, keeping a live table of peers (1000 at most) that self-expires
  (5 s) when a node goes quiet. Both cadences run off an injected `TimeProvider`.
- **One shared broadcast domain.** All apps broadcast on **one** UDP port (`38821`) with one
  magic prefix; a consumer filters to the service it cares about (`IPeerTable.PeersOf("...")`).
  `ReuseAddress` lets several apps share the port on one host — no port-per-app.
- **Every interface, not just the routed one.** The announce goes out once *per* up, non-loopback
  interface, to that interface's directed broadcast address. A single send to `255.255.255.255`
  leaves a multi-homed host on whichever interface wins the route — commonly a Hyper-V, WSL,
  Docker or VPN adapter rather than the LAN — while receiving (bound to `Any`) still hears every
  interface. That asymmetry made such a host *see* its peers while staying invisible to them.
- **Stable node identity.** A node can mint a persisted node id once (`StableNodeIdPath`) and
  advertise it in every beacon, so a consumer can bind to a node and recognise it across
  restarts even as its address changes. Separate from the per-process *peer id*, which exists
  only to filter a node's own beacon echo.
- **Extensible.** The announce carries an open `key=value` property bag (URL-encoded values),
  so an app can advertise extra facts — a version, a capability flag — with no wire-format bump.
- **Foreign-datagram safe.** A magic + version prefix means a datagram that isn't ours (or is
  malformed) is ignored, never misparsed — the shared port coexists with anything else on it.
  So is an announce with no port to connect to, one of more than 4096 characters, and one with control
  characters in its ids, its name or its properties: what an application prints of a peer only shows on
  the screen.

Discovery is **UDP-only** by design: its whole job is to tell an app *which address:port* to
open a session/control channel to (TCP, WebSocket, HTTP, …). That channel is the app's concern.

## Invites and grants

Neither carries anything over the network: an invite arrives however the app receives it (chess:
a line on a TCP connection; TianWen: an HTTP route, answered by a different client on the same
machine), and the rules around it are what is shared.

- **`LanInvites<T>`** is the answering side. **One invite waits at a time**, since a person answers
  one question at a time, so a second `TryOffer` is refused while one waits. **An invite lives only
  while its asker is there**: the app calls `Withdraw` when it learns the asker left (a socket
  closing), or `Seen` on each poll, with a presence lapse after which an unseen invite is withdrawn,
  so nothing is granted to someone who walked away. **An answer names the invite it answers**, so an
  answer meant for a withdrawn invite never accepts the one that replaced it. The asker reads the
  outcome back by id (`OutcomeOf`) for `OutcomeRetention` after the answer. Every read is lock-free
  (the state is one immutable value replaced by compare-and-swap), so a UI may read `Pending` every
  frame.
- **`LanGrants`** is what an acceptance that should last turns into: `GrantAsync` mints a 256-bit
  bearer token and hands it out once, the store (`ILanGrantStore`, the app's own storage) keeps only
  its SHA-256, `TryVerify` checks a presented token in constant time, and `RevokeAsync` ends it. A
  write the store refuses did not happen, and writes are one at a time so none is lost. Over plain
  HTTP a token can be read off the wire: this stops "anyone who can reach the port", not a hostile
  network, which is what a grant to a key is for ([below](#pairing-and-encrypted-sessions)). `LanGrantFile` is a store in one JSON file (written whole and moved
  over), for an app with no storage of its own to put grants in.
- **`LanAsk`** (2.4) is the asking side, the client half of a grant: `RunAsync` offers, reads the
  ticket every `interval` while it is pending, and keeps the token the first time it reads accepted,
  ending as accepted, declined, lapsed (withdrawn or unknown there), timed out or refused. The wire is
  two delegates the app supplies; the clock is a `TimeProvider`. **`ILanHeldTokens`** is where the
  tokens a user holds live (endpoint to token, `Forget` to drop one, so that node is watched, not
  commanded); `LanHeldTokenFile` keeps them in one JSON object of `endpoint: token`, lower-cased,
  written whole and moved over, readable by its user alone off Windows. A broken file holds nothing.
- **`LanHostNames`** says who an address is, for a peer that cannot ask (another application on the
  LAN): the name it reverse-resolves to, counted only when that name resolves back to the same
  address, so it survives a DHCP renewal and a stray PTR record cannot claim it. Each address's
  answer, a miss included, is cached for `CacheLifetime`, and a lookup is bounded by `LookupBudget`,
  so a polling client costs one lookup and a resolver that never answers holds nothing.
- **`LanNeighbours`** (2.5) is the MAC behind an IP on this link, for a device an address names badly
  (a Sky-Watcher WiFi dongle is `192.168.4.1` in every mount, and a DHCP address moves, while its radio's
  MAC does not). It reads the operating system's own neighbour table, which the machine filled the moment
  it talked to the device: `GetIpNetTable2` on Windows (IPv4 and IPv6), `/proc/net/arp` on Linux (IPv4).
  **It answers the host's own MAC or `null`, never the router's**: `null` for loopback, multicast and
  broadcast addresses, for an address outside every subnet this machine is attached to (the table's entry
  for it would be the router's), and for a row that holds no address yet. It is bounded by `LookupBudget`
  (two seconds) even if the table never answers, is not cached (the same address can name another device
  a minute later, so ask right after talking to it), and sends nothing. **macOS answers `null` for now**:
  its table is a routing-socket dump whose parse could not be checked here, and a MAC that is wrong is worse
  than none. A Windows table built with `fillMissing: true` also asks the link for an IPv4 address it has no
  row for (`SendARP`), but that is off by default, since a router doing proxy ARP answers for addresses
  nobody owns.

```csharp
var invites = new LanInvites<Requester>(TimeProvider.System, presenceLapse: TimeSpan.FromSeconds(15));
using var grants = new LanGrants(new MyGrantFile(path), TimeProvider.System);
await grants.LoadAsync(ct);

// The asker's request arrives:
if (!invites.TryOffer("Laptop (Seb)", requester, out var invite)) { /* busy: answering another */ }

// The person answers, on the machine that owns the thing asked for:
if (invites.Answer(invite.Id, accept: true) is { } accepted)
{
    var issued = await grants.GrantAsync(accepted.Label, ct);   // hand issued.Token to the asker, once
}

// Every later request:
if (!grants.TryVerify(presentedToken, out var grant)) { /* refused */ }
```

And, after talking to a device, the MAC behind its address:

```csharp
var lookup = new LanNeighbours();                       // this machine's table and adapters
PhysicalAddress? mac = await lookup.PhysicalAddressOfAsync(IPAddress.Parse("192.168.4.1"), ct);
if (mac is not null) Console.WriteLine($"that is the mount whose radio is {mac}");
```

## Pairing and encrypted sessions

Two machines a person has introduced to each other need no certificates. Each makes a key once, pairing swaps the public
halves, and from then on everything between them is encrypted and proven, whatever carries it: an HTTP body, a WebSocket,
a row in a relay's database. As with invites, **nothing here sends anything**: every method takes bytes or gives them.

**1. A key per machine**, made once and kept in the application's credential store. The exported text is the secret itself.

```csharp
var keys = new LanDeviceKeys(dataFolder, store);          // store: your ILanKeyStore, over the credential store
LanDeviceKey own = await keys.ReadOrMakeAsync(ct);        // for a pairing; keys.Read() is null before the first one
```

`LanDeviceKeys` makes it once, however many programs of the user ask at the same time, and never makes a new one when the old
one will not read: to every paired machine, a new key is a stranger. It says so instead (`LanDeviceKeyException`), and what the
person can do.

**2. Pairing**, three messages and a person who carries two codes of six digits. The asking machine shows the first, and the
person types it on the one that is asked. Only when it is right does that one show the second, and the person types it on the
asking machine. **The machines compare the codes, so nobody has to say that two of them look the same.** A code that is wrong
although it was typed as it is shown means that somebody is between the two machines.

```csharp
// On each machine, one for as long as it runs: how many codes it gives out
var limit = new LanPairingLimit(TimeProvider.System);

// The node, asked for access            // The client, asking
var node = new LanPairingAnswerer(own, limit);
                                         var client = new LanPairingAsker(own, limit);
//   node.Commitment  ------------------->
                                         client.TryShowKey(commitment, out var key, out var why);
//   <------------------------------------  key
node.TryReveal(key, out var asker, out var reveal, out var why);
//   reveal  ---------------------------->
                                         client.TryFinish(reveal, out var found, out why);
                                         // show found.Code
// what a person types here, read there
var code = new LanCodeEntry(asker.Code);
if (code.TryEnter(typed, out var triesLeft))
{
    await grants.GrantAsync("Laptop", asker.Peer, ct);
    // and only now show asker.Reply
}
                                         // what a person types here, read there
                                         var reply = new LanCodeEntry(found.Reply);
                                         if (reply.TryEnter(typed, out var triesLeft))
                                         {
                                             // keep found.Peer.ToString() beside the node's address
                                         }
```

Somebody in the middle gets one chance in a million per try, and breaking a pairing off is how they throw away a code that
does not suit. `LanPairingLimit` keeps their tries few: a machine gives out five codes in a row and then one a minute, and in
between it refuses with `LanRefusal.TooOften`. The rest is up to the application:

- **Have a code typed on both machines.** A yes given on one reaches the other only through whoever is in between, and they
  can say yes too.
- **Show the codes, and take them, where nobody in between can change anything**: on the machine's own screen, over SSH, or on
  a machine that is paired already. A page over plain HTTP will not do. Neither machine shows the code that it waits for.
- **Keep one `LanCodeEntry` for as long as the pairing is open**, and end the pairing when it has no tries left. It takes
  three, since a program on that machine could go through all the million codes. A new pairing has new ones.
- **Keep one limit for as long as it runs.** A new one has seen nothing. For a command that runs once per pairing, or for
  several programs on one machine, give it a file, and they share one count: `new LanPairingLimit(TimeProvider.System, path)`.
  If that file cannot be written, no code is given out, and `TryShowKey` and `TryReveal` throw what the file system said.
- **Have one pairing open at a time**, so that one code is on the screen (on the node with `LanInvites<T>`, the answerer in
  its payload).
- **End it after five minutes**, on both machines, if the right code was not typed by then. For as long as one waits, they can
  try the other.
- **Never start a failed pairing again by itself.** Say that it failed, and let a person start the next.

A grant to a key is saved like any other: `LanGrantFile` writes the key as text, and so does an application's own JSON
serializer, a source-generated one included.

**3. A session** each time they talk. Its keys are fresh and kept nowhere, so a machine's key stolen later opens no message
recorded earlier.

```csharp
// The client
using var ask = new LanSessionAsk(own, nodeKey);
byte[] answer = await SendAsync(ask.Hello);
if (!ask.TryOpen(answer, out var session, out var why)) { /* why: not that node, or changed on the way */ }
byte[] command = session.Seal("status"u8);

// The node, on a hello
if (!LanSession.TryAnswer(own, hello, key => grants.TryFind(key, out _), out var session, out var answer, out var why)) { /* say nothing back */ }

// The node, on every message (find the session by its Id)
if (!grants.TryFind(session.Peer, out var grant)) { session.Dispose(); /* revoked since */ }
else if (!session.TryOpen(command, out var message, out var why)) { /* altered, repeated or early: why says which */ }
```

- **Act on a message, never on a hello.** A recorded hello can be sent again, and all it gets is an answer its sender
  cannot use. Bound how many sessions are kept.
- **Once you keep a node's key, talk to it in sessions only.** An application that falls back to a token over plain HTTP when
  a session fails gives the token to whoever made it fail.
- **Messages open in the order they were sealed**, so send them one after another. A refused one leaves the session as it was.
- **A session does not say when.** A relay can hold a message back and deliver it later. Put a time in it where that matters.
- **`own.Sign(purpose, data)`** makes a statement that stands outside any session, such as the approval of one action, for
  `peerKey.Verify(...)`. Put the target, a time and a number used once in the data.
- A relay still sees who talks when, and how much.

**Over a connection** the two take it from there with `LanSessionStream`: a `Stream` that seals what is written and opens what is read,
so HTTP and its WebSockets run over it unchanged.

```csharp
// The client: no request goes out before the node has proved its key
var http = new HttpClient(new SocketsHttpHandler
{
    UseProxy = false,                                     // a proxy would be connected to in the node's place
    ConnectCallback = async (context, ct) =>
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(context.DnsEndPoint, ct);
            return await LanSessionStream.AskAsync(new NetworkStream(socket, ownsSocket: true), own, nodeKey, ct);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    },
});

// The node, below HTTP (a connection middleware in Kestrel), when a connection starts with LanSessionStream.FirstByte.
// Null when nothing came of it within StartLimit: end the connection.
if (await LanSessionStream.AnswerAsync(from, to, own, ct) is { } stream) { /* serve HTTP on it; stream.Peer says who it is */ }
```

- **An encrypted connection is not a permission.** Anybody with the node's public key gets one. Look `Peer` up in the grants on every
  request, and treat one that is not there as a caller over plain HTTP.
- **`LanConnectRefusedException`** says that something is at that address and is not the machine that was asked for, or does not talk
  encrypted. Do not go on without encryption then. Any other `IOException` is of a machine that is not there.

The bytes are written down in [docs/paired-encryption.md](https://github.com/SharpAstro/LAN.Lib/blob/main/docs/paired-encryption.md),
with test vectors for another implementation. .NET has no AES-GCM in a browser, so a web client needs one. The keys are on
P-384 and not on the more usual P-256 or X25519, which have been under suspicion since December 2026; that page says why.

## Usage

```csharp
using LAN.Lib;

// On a node that others discover and bind to (e.g. a headless server):
services.AddLanDiscovery(o =>
{
    o.ServiceName = "tianwen-server";                 // announced + filtered on
    o.ServicePort = 1888;                             // the port peers should reach us at
    o.NodeName = Environment.MachineName;             // human display name
    o.StableNodeIdPath = Path.Combine(appData, "node-id.txt"); // mint-once, persisted
});

// On a consumer that only wants to see who's out there (never appears itself):
services.AddLanDiscovery(o =>
{
    o.ServiceName = "tianwen-gui";
    o.Announce = false;                               // listen-only
});

// Anywhere, read the live peer list (a fresh snapshot each call; Changed hints when to re-read):
IPeerTable peers = provider.GetRequiredService<IPeerTable>();
foreach (var peer in peers.PeersOf("tianwen-server"))
    Console.WriteLine($"{peer.DisplayName} @ {peer.EndPoint}  (node {peer.NodeId})");
```

`AddLanDiscovery` registers `ILanTransport` (via `TryAdd`, so a bespoke/fake transport can be
registered first), the `LanDiscovery` beacon + peer table (as `IPeerTable`), and a hosted
service that runs them for the host's lifetime (sending a polite *bye* on shutdown).

## Testing

`LanDiscovery` needs no host and no real sockets: construct it directly with an in-memory
`ILanTransport` and a `FakeTimeProvider`, then `Advance` the clock to drive beacon cadence and
expiry deterministically. `LanInvites<T>`, `LanGrants` and `LanHostNames` need neither: a
`FakeTimeProvider` and, for grants, an in-memory `ILanGrantStore`, for names an `IHostNameResolver`
answering from tables; pairing and sessions take bytes and give bytes; `LanNeighbours` takes an `ILanNeighbourTable` and an `ILanLinks` the same way,
and the Windows and Linux tables parse text or rows that a test builds by hand. A test that needs the
machine's own table is skipped unless `LANLIB_LIVE_NEIGHBOURS=1`. See `src/LAN.Lib.Tests`.

## License

MIT — see [LICENSE](LICENSE).
