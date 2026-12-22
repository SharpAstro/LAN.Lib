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
| Key agreement | ECDH on P-256; the secret is the shared point's X, 32 bytes, big-endian |
| Signatures | ECDSA on P-256 with SHA-256, as `r ‖ s`, 32 bytes each |
| Encryption | AES-256-GCM, 16 byte tag |
| Hash | SHA-256 |
| A public key on the wire | the uncompressed X9.62 point, `04 ‖ X ‖ Y`, 65 bytes |

Reject a public key that is not a point on the curve, before using it.

**A machine's key** is two public keys, 130 bytes: `agreement ‖ signing`. As text it is `p256.` and those bytes in
base64url without padding.

**A signature** for `purpose` over `data` signs the SHA-256 of

```
"LAN.Lib signature 1" ‖ 00 ‖ length of purpose (4 bytes, big-endian) ‖ purpose (UTF-8) ‖ data
```

Purposes starting with `LAN.Lib ` are the library's own.

Every message starts with its type, one byte. All but the sealed message have the suite, `01`, as their second.

## Pairing

The answerer is the machine that is asked. `nonce` is 32 random bytes, new each time.

| | From | Bytes |
|---|---|---|
| Commitment | answerer | `11 01 ‖ SHA-256("LAN.Lib pairing 1 commitment" ‖ 00 ‖ REVEAL)` |
| Key | asker | `KEY ‖ signature`, where `KEY = 12 01 ‖ asker's key ‖ nonce` |
| Reveal | answerer | `REVEAL ‖ signature`, where `REVEAL = 13 01 ‖ answerer's key ‖ nonce` |

- The asker signs `commitment ‖ KEY` for the purpose `LAN.Lib pairing 1 asker`.
- The answerer signs `commitment ‖ KEY ‖ REVEAL` for the purpose `LAN.Lib pairing 1 answerer`.
- The asker refuses a reveal that does not hash to the commitment.
- The answerer reveals once per commitment.

**The code** both screens show is the first 8 bytes of

```
SHA-256("LAN.Lib pairing 1 code" ‖ 00 ‖ commitment ‖ KEY ‖ REVEAL)
```

as a big-endian number, modulo 1,000,000, in six digits with leading zeros. The signatures are not in it, because a signer can
make as many different ones as it likes and could look for a code among them.

The order is what makes six digits enough. The answerer is held to its key and nonce before it sees the asker's, and the
asker has shown its own before it sees the answerer's. Somebody in the middle has to choose blind towards each of them.

## Session

A handshake from the [Noise protocol](https://noiseprotocol.org/noise.html), then its transport messages.

- Protocol name: `Noise_IK_P256_AESGCM_SHA256`. The specification defines curves 25519 and 448; P-256 with these encodings
  is what Chromium's passkey transport uses (`Noise_NK_P256_AESGCM_SHA256` and others).
- Prologue: `LAN.Lib session 1`, ASCII.
- The asker is the initiator and has the answerer's agreement key from pairing.

| | From | Bytes |
|---|---|---|
| Hello | asker | `01 01 ‖` the first handshake message, whose payload is the asker's signing key. 229 bytes |
| Answer | answerer | `02 01 ‖` the second handshake message, with an empty payload. 83 bytes |
| Sealed message | either | `03 ‖ number (8 bytes, big-endian) ‖` the transport message |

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
