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
bytes in base64url without padding. **The two are one identity**: keep them together, and compare the whole.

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

**The code** both screens show is the first 8 bytes of

```
SHA-384("LAN.Lib pairing 1 code" ‖ 00 ‖ commitment ‖ KEY ‖ REVEAL)
```

as a big-endian number, modulo 1,000,000, in six digits with leading zeros. The signatures are not in it, because a signer can
make as many different ones as it likes and could look for a code among them.

**The order is what makes six digits enough.** The answerer is held to its key and nonce before it sees the asker's, and the
asker has shown its own before it sees the answerer's. Somebody in the middle has to choose blind towards each of them, and
one try in a million gives the same code on both screens.

**Both ends must limit the tries, and the library does not do it for them.**

- **The asker.** Somebody in the middle knows the asker's code first and can break off when it does not suit, which looks
  like a failed connection. So a pairing that fails is shown, and only a person starts another.
- **The answerer.** Somebody in the middle can send the real asker a commitment of their own, take its key, which settles
  the asker's code, and hold it there while they ask the answerer again and again until its code is the same. Only then do
  they send the asker the reveal. A code on the answerer's screen costs no person anything, so without a limit these tries
  are as fast as the machine takes them: hundreds a second. So after an ask that was broken off, the answerer takes no new
  one until a person there opens pairing again, or only after a pause that grows with each. An ask given up, timed out or
  disconnected is broken off, and the count is the machine's, not one per caller or connection.

**What it proves.** Each side has the signing key it shows, and vouches for the agreement key beside it. That it has the
agreement key as well is not proven: a machine can show one that is somebody else's. Such a pair of keys opens no session
(below).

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

## What it does not do

- It does not say when a message was sent. A relay can hold one back and deliver it later, in order.
- It does not hide who talks when, or how much.
- A hello can be recorded and sent again. It gets an answer that is useless to whoever sent it, so act on sealed messages
  only.
- If the answerer's key is stolen, a hello recorded earlier shows who asked. The messages after it stay closed.
- It does not withstand a quantum computer, or an attack that reaches P-384.
