# Paired encryption: the format

What `LanPairingAsker`, `LanPairingAnswerer`, `LanSessionAsk` and `LanSession` put into bytes, for another implementation
(a browser, say) to match. How the bytes travel is the application's. The README has how to use the classes.

`paired-encryption.vectors.json` holds one worked example of everything here. It was not made by the library:
`paired-encryption.vectors.py` made it, a second implementation written from this page, and the library's tests must
reproduce it. **These formats are a contract between machines of different versions.** Something that has to change gets a
new suite number; the bytes of suite 1 stay as they are.

## Suite 1

| | |
|---|---|
| Key agreement | ECDH on P-384; the secret is the shared point's X, 48 bytes, big-endian |
| Signatures | ECDSA on P-384 with SHA-384, as `r ‖ s`, 48 bytes each |
| Encryption | AES-256-GCM, 16 byte tag |
| Hash | SHA-512 in the session's handshake, SHA-384 everywhere else |
| A public key on the wire | the uncompressed X9.62 point, `04 ‖ X ‖ Y`, 97 bytes |

Reject a public key that is not a point on the curve, before using it.

**Why P-384.** In December 2026 [Anthropic and OpenAI said](https://www.anthropic.com/news/joint-statement-cryptography)
they had found weaknesses in some of the cryptography in use, without naming it, and an
[NSA advisory](https://media.defense.gov/2026/Dec/01/2004039413/-1/-1/0/CSA_Immediate_Actions_Push_Toward_PQC.PDF) lists
elliptic curves other than P-384 and P-521 among what to look for and move off. That rules out P-256 and Curve25519, the
usual choices. .NET has P-384 wherever it has P-256. It is the same kind of mathematics, so it buys time and no more: what
lasts is a post-quantum key exchange (ML-KEM) on top. That is for a later suite, since .NET 10 has it on Windows 11 and on
Linux with OpenSSL 3.5, and not on Apple's systems, on Android or in a browser.

**A machine's key** is two public keys, 194 bytes: `agreement ‖ signing`. As text, in JSON too, it is `p384.` and those
bytes in base64url without padding. **The two are one identity**: keep them together, and compare the whole. **And it has one
text**: refuse any other spelling of the same bytes (blanks, padding, a last digit whose two spare bits are not zero), since
machines are looked up by it.

**A signature** for `purpose` over `data` signs the SHA-384 of

```
"LAN.Lib signature 1" ‖ 00 ‖ length of purpose (4 bytes, big-endian) ‖ purpose (UTF-8) ‖ data
```

Purposes starting with `LAN.Lib ` are the library's own.

Every message starts with its type, one byte. All but the sealed message have the suite, `01`, as their second.

## Pairing

The answerer is the machine that is asked. `nonce` is 32 random bytes, new each time.

| | From | Bytes |
|---|---|---|
| Commitment | answerer | `11 01 ‖ SHA-384("LAN.Lib pairing 1 commitment" ‖ 00 ‖ REVEAL)` |
| Key | asker | `KEY ‖ signature`, where `KEY = 12 01 ‖ asker's key ‖ nonce` |
| Reveal | answerer | `REVEAL ‖ signature`, where `REVEAL = 13 01 ‖ answerer's key ‖ nonce` |

- The asker signs `commitment ‖ KEY` for the purpose `LAN.Lib pairing 1 asker`.
- The answerer signs `commitment ‖ KEY ‖ REVEAL` for the purpose `LAN.Lib pairing 1 answerer`.
- The asker refuses a reveal that does not hash to the commitment.
- The answerer reveals once per commitment.

**Two codes** come of this, the same two on both sides: the code and the reply. Each is the first 8 bytes of its hash

```
code:   SHA-384("LAN.Lib pairing 1 code" ‖ 00 ‖ commitment ‖ KEY ‖ REVEAL)
reply:  SHA-384("LAN.Lib pairing 1 reply" ‖ 00 ‖ commitment ‖ KEY ‖ REVEAL)
```

as a big-endian number, modulo 1,000,000, in six digits with leading zeros. The signatures are not in them, because a signer
can make as many different ones as it likes and could look for a code among them.

**A person types them, and the machines compare.**

1. The asker shows the code, and a person types it on the answerer. When it is the answerer's own code too, the answerer
   keeps the asker's key.
2. Only then does the answerer show the reply, and the person types it on the asker. When it is the asker's own reply too, the
   asker keeps the answerer's key.

- **Each side has a code typed for itself.** A yes given on one reaches the other through whoever is in the middle, and they
  can say yes too. The reply is the answerer's yes, carried by the person.
- **Each side shows its own code, and never the one it waits for.** It does both where nobody in between can change anything:
  on the machine's own screen, over SSH, or on a machine that is paired already.
- **Each side takes three tries, and then the pairing is over.** A person needs no more, and a program on that machine could go
  through all the million codes. What is not six digits is no try, once blanks and hyphens are left out. The comparison takes
  as long wherever the two codes differ.

Up to version 3.2 of the library there was no reply: both sides showed the code, and a person said on each whether the two
were the same. The messages and the code have not changed, so that still works, as long as the person looks **and both sides
do it that way**. A side that has the codes typed cannot finish a pairing with one that has them compared: asking, it waits
for a reply that the other never shows, and asked, it shows no code to compare with. So an application moves both of its ends
together, and has them tell each other which way they pair where they may be at different versions.

**The order is what makes six digits enough.** The answerer is held to its key and nonce before it sees the asker's, and the
asker has shown its own before it sees the answerer's. Somebody in the middle has to choose blind towards each of them, and
one time in a million both sides then have the same code.

**There must be few pairings.** Somebody in the middle learns each side's code before a person does. So they can keep one side
waiting and start over with the other until the two codes match, and each time they break off looks like a failed connection.
Every implementation therefore keeps to three rules:

- **A machine gives out five codes in a row at most, and then one a minute**, whether it asks or is asked, and whoever the
  other side says it is. The asker gives one out with its key message, the answerer with its reveal. It is the machine's
  count: a program that starts anew for each pairing keeps it in a file, or it has none.
- **It has one pairing open at a time, and ends it after five minutes** unless the right code was typed by then.
- **A pairing that fails is shown, and only a person starts another.**

So for as long as one side waits, the other gives out ten codes at most. That is one chance in 100,000.

**What it proves.** Each side has the signing key it shows, and vouches for the agreement key beside it. That it has the
agreement key as well is not proven: a machine can show one that is somebody else's. Such a pair of keys opens no session
(below). The codes say that both sides have seen the same messages. They are no password: the messages go in the clear, and
whoever reads them can work both codes out.

## Session

A handshake from the [Noise protocol](https://noiseprotocol.org/noise.html), then its transport messages.

- Protocol name: `Noise_IK_P384_AESGCM_SHA512`. The specification defines curves 25519 and 448. P-384 goes in as P-256 does
  in Chromium's passkey transport (`Noise_NK_P256_AESGCM_SHA256` and others): a public key is the uncompressed point, a
  shared secret is its X.
- The hash is 64 bytes long, so the specification cuts each derived key to its first 32.
- Prologue: `"LAN.Lib session 1" ‖ 00 ‖ answerer's key`, all 194 bytes of the key.
- The asker is the initiator and has the answerer's key from pairing.

| | From | Bytes |
|---|---|---|
| Hello | asker | `01 01 ‖` the first handshake message, whose payload is the asker's signing key. 325 bytes |
| Answer | answerer | `02 01 ‖` the second handshake message, with an empty payload. 115 bytes |
| Sealed message | either | `03 ‖ number (8 bytes, big-endian) ‖` the transport message |

- **The prologue makes both ends mean the same answerer.** The handshake by itself knows it by its agreement key alone.
  Without the signing key beside it, a machine that paired with somebody else's agreement key could pass a hello on to the
  key's owner, and a command meant for the one would be carried out by the other.
- The answerer puts the asker's agreement key (from the handshake) and signing key (the payload) together and looks up the
  whole. It answers only a machine it has paired with.
- The session's id is the first 16 bytes of the handshake hash, in lower-case hex.
- `number` counts from 0, each direction by itself, and is the Noise nonce: 4 zero bytes, then the 8. There is no associated
  data.
- The receiver opens number 0, then 1, and so on. It checks the tag before it judges the number, and a refused message does
  not move the count.
- After 64 GiB in one direction, start another session.

## Over a connection

A connection that carries bytes in order, such as TCP, takes a session as frames: `length (4 bytes, big-endian) ‖` that many
bytes (`LanSessionStream`).

- The asker sends its hello as the first frame, the answerer its answer, and from then on each frame is one sealed message
  with at most 65,536 bytes in it.
- The first byte of such a connection is always 0, and no HTTP request starts with that. So one port can take both.
- A machine that cannot open a hello, as it was made for another key, answers with an empty frame and ends the connection. A
  connection that ends without an answer says nothing about keys: a port forward takes one for a program that is not running.
- Each side has 10 seconds for its half of the start.
- Here the answerer answers whoever made a hello for it, paired or not, and looks the key up on every request that comes over
  the connection. So the start tells nobody who is paired.
- When a side has sealed 64 GiB, it ends the connection.

## What it does not do

- It does not keep pairing open to everybody. Whoever can reach a machine can use its codes up, and nobody pairs with it while
  they do. Machines already paired do not notice.
- It does not say when a message was sent. A relay can hold one back and deliver it later, in order, or never.
- It does not hide who talks when, or how much.
- A hello can be recorded and sent again. It gets an answer that is useless to whoever sent it, so act on sealed messages
  only.
- If the answerer's key is stolen, a hello recorded earlier shows who asked. The messages after it stay closed.
- It does not withstand a quantum computer, or an attack that reaches P-384.
