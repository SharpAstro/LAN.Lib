"""Makes paired-encryption.vectors.json, from paired-encryption.md and not from the library.

    python docs/paired-encryption.vectors.py > docs/paired-encryption.vectors.json

Needs the "cryptography" package. The keys are derived from their names, so the output is always the same. They are
published here: never use them for anything.
"""
import base64
import hashlib
import hmac
import json

from cryptography.hazmat.primitives import hashes
from cryptography.hazmat.primitives.asymmetric import ec, utils
from cryptography.hazmat.primitives.ciphers.aead import AESGCM
from cryptography.hazmat.primitives.serialization import Encoding, PublicFormat

ORDER = 0xFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFC7634D81F4372DDF581A0DB248B0A77AECEC196ACCC52973


def sha384(*parts):
    return hashlib.sha384(b"".join(parts)).digest()


def sha512(*parts):
    return hashlib.sha512(b"".join(parts)).digest()


def private(name):
    return ec.derive_private_key(int.from_bytes(sha512(b"LAN.Lib test key: ", name.encode()), "big") % ORDER, ec.SECP384R1())


def scalar(key):
    return key.private_numbers().private_value.to_bytes(48, "big")


def point(key):
    return key.public_key().public_bytes(Encoding.X962, PublicFormat.UncompressedPoint)


def agree(key, peer):
    return key.exchange(ec.ECDH(), ec.EllipticCurvePublicKey.from_encoded_point(ec.SECP384R1(), peer))


def sign(key, purpose, *data):
    digest = sha384(b"LAN.Lib signature 1\0", len(purpose).to_bytes(4, "big"), purpose, *data)
    der = key.sign(digest, ec.ECDSA(utils.Prehashed(hashes.SHA384()), deterministic_signing=True))
    r, s = utils.decode_dss_signature(der)
    return r.to_bytes(48, "big") + s.to_bytes(48, "big")


class Noise:
    """The symmetric state of the Noise specification, section 5.2."""

    def __init__(self, name, prologue):
        self.h = self.ck = name.ljust(64, b"\0")
        self.k, self.n = None, 0
        self.mix_hash(prologue)

    def mix_hash(self, data):
        self.h = sha512(self.h, data)

    def hkdf(self, secret):
        temp = hmac.digest(self.ck, secret, "sha512")
        first = hmac.digest(temp, b"\1", "sha512")
        return first, hmac.digest(temp, first + b"\2", "sha512")

    def mix_key(self, secret):
        self.ck, key = self.hkdf(secret)
        self.k = key[:32]
        self.n = 0

    def seal(self, plain):
        sealed = AESGCM(self.k).encrypt(bytes(4) + self.n.to_bytes(8, "big"), plain, self.h)
        self.n += 1
        self.mix_hash(sealed)
        return sealed


asker, asker_sign = private("asker agreement"), private("asker signing")
answerer, answerer_sign = private("answerer agreement"), private("answerer signing")
asker_key = point(asker) + point(asker_sign)
answerer_key = point(answerer) + point(answerer_sign)

# Pairing.
asker_nonce, answerer_nonce = sha512(b"asker nonce")[:32], sha512(b"answerer nonce")[:32]
KEY = b"\x12\1" + asker_key + asker_nonce
REVEAL = b"\x13\1" + answerer_key + answerer_nonce
commitment = b"\x11\1" + sha384(b"LAN.Lib pairing 1 commitment\0", REVEAL)
key = KEY + sign(asker_sign, b"LAN.Lib pairing 1 asker", commitment, KEY)
reveal = REVEAL + sign(answerer_sign, b"LAN.Lib pairing 1 answerer", commitment, KEY, REVEAL)


def six_digits(label):
    return f'{int.from_bytes(sha384(label, commitment, KEY, REVEAL)[:8], "big") % 1_000_000:06d}'


code, reply = six_digits(b"LAN.Lib pairing 1 code\0"), six_digits(b"LAN.Lib pairing 1 reply\0")

# Session. The asker's one-time key is the first whose secret with the answerer starts with a zero byte, which an
# implementation that drops leading zeros gets wrong one time in 256.
tries = 0
while agree(private(f"asker ephemeral {tries}"), point(answerer))[0] != 0:
    tries += 1
asker_once, answerer_once = private(f"asker ephemeral {tries}"), private("answerer ephemeral")

noise = Noise(b"Noise_IK_P384_AESGCM_SHA512", b"LAN.Lib session 1\0" + answerer_key)
noise.mix_hash(point(answerer))
noise.mix_hash(point(asker_once))
noise.mix_key(agree(asker_once, point(answerer)))
hello = b"\1\1" + point(asker_once) + noise.seal(point(asker))
noise.mix_key(agree(asker, point(answerer)))
hello += noise.seal(point(asker_sign))

noise.mix_hash(point(answerer_once))
noise.mix_key(agree(answerer_once, point(asker_once)))
noise.mix_key(agree(answerer_once, point(asker)))
answer = b"\2\1" + point(answerer_once) + noise.seal(b"")
from_asker, from_answerer = (key[:32] for key in noise.hkdf(b""))


def message(sender, number, text):
    send_key = from_asker if sender == "asker" else from_answerer
    nonce = number.to_bytes(8, "big")
    sealed = b"\3" + nonce + AESGCM(send_key).encrypt(bytes(4) + nonce, text.encode(), None)
    return {"from": sender, "text": text, "sealed": sealed.hex()}


def machine(agreement, signing, public, nonce, once):
    return {
        "agreementPrivate": scalar(agreement).hex(),
        "signingPrivate": scalar(signing).hex(),
        "key": "p384." + base64.urlsafe_b64encode(public).rstrip(b"=").decode(),
        "pairingNonce": nonce.hex(),
        "ephemeralPrivate": scalar(once).hex(),
    }


purpose, data = "approve one action", b"flight land PIL774, number 1"
print(json.dumps({
    "asker": machine(asker, asker_sign, asker_key, asker_nonce, asker_once),
    "answerer": machine(answerer, answerer_sign, answerer_key, answerer_nonce, answerer_once),
    "signature": {"by": "asker", "purpose": purpose, "data": data.hex(), "signature": sign(asker_sign, purpose.encode(), data).hex()},
    "pairing": {"commitment": commitment.hex(), "key": key.hex(), "reveal": reveal.hex(), "code": code, "reply": reply},
    "session": {
        "hello": hello.hex(),
        "answer": answer.hex(),
        "id": noise.h[:16].hex(),
        "messages": [
            message("asker", 0, "What is flying?"),
            message("answerer", 0, "Nothing is."),
            message("asker", 1, ""),
            message("asker", 2, "Caf\u00e9, then."),
            message("answerer", 1, "Until tomorrow."),
        ],
    },
}, indent=2))
