namespace LAN.Lib;

/// <summary>Why a pairing message, a session's hello or answer, or a sealed message was refused.</summary>
public enum LanRefusal
{
    /// <summary>Nothing was refused.</summary>
    None,

    /// <summary>It is not a message of this kind: the wrong type, the wrong length, or a key that is no point on the curve.</summary>
    Malformed,

    /// <summary>It names a set of algorithms this version does not have (<see cref="LanPeerKey"/> says which there are).</summary>
    UnknownSuite,

    /// <summary>It does not check out: changed on the way, made with another key, or meant for another session.</summary>
    Altered,

    /// <summary>A sealed message that was opened already.</summary>
    Repeated,

    /// <summary>A sealed message that arrived before the one sent ahead of it. Nothing is lost: it opens once that one has.</summary>
    OutOfOrder,

    /// <summary>The asker proved its key, and that key is not one this machine has paired with: never paired, or revoked.</summary>
    NotPaired,

    /// <summary>This pairing or this ask was used already. Each is good for one exchange; start another.</summary>
    AlreadyUsed,

    /// <summary>
    /// This machine gave out as many pairing codes as it may for now (<see cref="LanPairingLimit"/>). Nothing is lost: the
    /// same message is taken once there is another.
    /// </summary>
    TooOften,
}
