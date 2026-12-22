using System;

namespace LAN.Lib;

/// <summary>
/// How many pairing codes a machine gives out, whether it asks or is asked: <see cref="InARow"/>, and then one every
/// <see cref="Pause"/>. There is one for the machine, given to every <see cref="LanPairingAnswerer"/> and
/// <see cref="LanPairingAsker"/> and <b>kept for as long as the application runs</b>: a new one has seen nothing.
/// <para><b>Why.</b> Somebody in the middle learns each side's code before a person does. So they can keep one side waiting
/// and start over with the other until the two codes happen to match, and breaking off costs them nothing. Six digits stand
/// up to a few such tries, and not to the hundreds a second that a machine can answer.</para>
/// <para>It counts codes, whoever the other side says it is, since a new key costs nothing either. So whoever can reach a
/// machine can use its codes up, and while they do nobody pairs with it. Machines already paired do not notice.</para>
/// </summary>
public sealed class LanPairingLimit
{
    /// <summary>How many codes there are after a quiet while.</summary>
    public const int InARow = 5;

    /// <summary>How long it takes until there is one more.</summary>
    public static readonly TimeSpan Pause = TimeSpan.FromMinutes(1);

    private readonly object _gate = new object();
    private readonly TimeProvider _timeProvider;
    private readonly long _start;

    /// <summary>When all the codes are back, counted from <see cref="_start"/>. Each one taken puts it off by a pause.</summary>
    private TimeSpan _allBack;

    public LanPairingLimit(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
        _start = timeProvider.GetTimestamp();
    }

    /// <summary>Takes a code, if there is one. Call it last, once nothing else can refuse the message.</summary>
    internal bool TryTake()
    {
        lock (_gate)
        {
            var now = _timeProvider.GetElapsedTime(_start);
            var allBack = (_allBack > now ? _allBack : now) + Pause;
            if (allBack - now > InARow * Pause)
            {
                return false;
            }
            _allBack = allBack;
            return true;
        }
    }
}
