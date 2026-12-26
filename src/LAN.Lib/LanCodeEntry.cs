using System;
using System.Security.Cryptography;

namespace LAN.Lib;

/// <summary>
/// Takes a pairing's code as a person types it from the other machine's screen, and says whether it is the right one: the
/// answering side waits for <see cref="LanPairingCandidate.Code"/>, the asking side for <see cref="LanPairingCandidate.Reply"/>.
/// Make one for a code and keep it for as long as the pairing is open, since a new one has all its tries again. It may be
/// called from any thread.
/// <para><b>Why the tries are few.</b> A person needs one, or another after a slip. A program on that machine could go through
/// all the million codes there are. So once the last try is used no code is right any more, and the application ends the
/// pairing: only a new one, which has new codes, goes on from there.</para>
/// </summary>
public sealed class LanCodeEntry
{
    /// <summary>How many tries there are unless the application says otherwise.</summary>
    public const int DefaultTries = 3;

    private const int Digits = 6;

    private readonly object _gate = new object();
    private readonly byte[] _code = new byte[Digits];
    private int _triesLeft;

    /// <param name="code">The code that is right.</param>
    /// <param name="tries">How many wrong ones it takes until none is right any more.</param>
    /// <exception cref="ArgumentException"><paramref name="code"/> is not six digits.</exception>
    public LanCodeEntry(string code, int tries = DefaultTries)
    {
        ArgumentNullException.ThrowIfNull(code);
        ArgumentOutOfRangeException.ThrowIfLessThan(tries, 1);
        if (!TryRead(code, _code))
        {
            throw new ArgumentException("A pairing's code is six digits", nameof(code));
        }
        _triesLeft = tries;
    }

    /// <summary>
    /// Whether <paramref name="typed"/> is the code. Blanks and hyphens in it do not matter, and what is not six digits
    /// without them (0 to 9) is no try. A wrong code costs one, and with none left the right one is refused as well.
    /// </summary>
    /// <param name="typed">What the person typed.</param>
    /// <param name="triesLeft">How many tries there still are.</param>
    public bool TryEnter(string? typed, out int triesLeft)
    {
        Span<byte> digits = stackalloc byte[Digits];
        var isCode = TryRead(typed, digits);
        // As long wherever the two differ: the time it takes must not say how many digits are right.
        var isRight = isCode && CryptographicOperations.FixedTimeEquals(digits, _code);
        lock (_gate)
        {
            var isOpen = _triesLeft > 0;
            if (isOpen && isCode && !isRight)
            {
                _triesLeft--;
            }
            triesLeft = _triesLeft;
            return isOpen && isRight;
        }
    }

    private static bool TryRead(string? typed, Span<byte> digits)
    {
        var read = 0;
        foreach (var c in typed ?? "")
        {
            if (char.IsWhiteSpace(c) || c == '-')
            {
                continue;
            }
            if (!char.IsAsciiDigit(c) || read == Digits)
            {
                return false;
            }
            digits[read++] = (byte)c;
        }
        return read == Digits;
    }
}
