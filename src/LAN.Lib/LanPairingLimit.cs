using System;
using System.Globalization;
using System.IO;
using System.Threading;

namespace LAN.Lib;

/// <summary>
/// How many pairing codes a machine gives out, whether it asks or is asked: <see cref="InARow"/>, and then one every
/// <see cref="Pause"/>. There is one for the machine, given to every <see cref="LanPairingAnswerer"/> and
/// <see cref="LanPairingAsker"/> and <b>kept for as long as the application runs</b>: a new one has seen nothing. An
/// application that starts anew for each pairing, or that is several programs, gives it a file, which they then share.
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

    private readonly string? _file;

    /// <summary>When all the codes are back, counted from <see cref="_start"/>. Each one taken puts it off by a pause.</summary>
    private TimeSpan _allBack;

    public LanPairingLimit(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
        _start = timeProvider.GetTimestamp();
    }

    /// <summary>
    /// A limit that counts in <paramref name="file"/>, so that it goes on where the last run stopped and is one for all the
    /// programs that are given that file.
    /// <para>The file holds one number, when all the codes are back in unix milliseconds. No file, or one that holds
    /// anything else, is all of them back. It goes by the machine's clock: a time further ahead than all the codes take to
    /// come back is from before the clock was set back, and counts for nothing, since it would stop every pairing until the
    /// clock had caught up. What this limit gave out itself it counts without the clock.</para>
    /// <para><b>A file that cannot be written gives out no code</b>: <see cref="LanPairingAnswerer.TryReveal"/> and
    /// <see cref="LanPairingAsker.TryShowKey"/> then throw what the file system said (an <see cref="IOException"/> or an
    /// <see cref="UnauthorizedAccessException"/>), and work once it can be. They wait up to about a second for another
    /// program that has it open.</para>
    /// </summary>
    /// <param name="timeProvider">The clock.</param>
    /// <param name="file">The file, made with its folder when a first code is given out.</param>
    public LanPairingLimit(TimeProvider timeProvider, string file)
        : this(timeProvider)
    {
        ArgumentException.ThrowIfNullOrEmpty(file);
        _file = Path.GetFullPath(file);
    }

    /// <summary>Takes a code, if there is one. Call it last, once nothing else can refuse the message.</summary>
    internal bool TryTake()
    {
        lock (_gate)
        {
            if (AfterOneMore(_allBack, _timeProvider.GetElapsedTime(_start)) is not { } allBack
                || (_file is not null && !TryTakeFrom(_file)))
            {
                return false;
            }
            _allBack = allBack;
            return true;
        }
    }

    /// <summary>When all the codes are back once one more is given out, or null when there is none to give.</summary>
    private static TimeSpan? AfterOneMore(TimeSpan allBack, TimeSpan now)
    {
        var after = (allBack > now ? allBack : now) + Pause;
        return after - now > InARow * Pause ? null : after;
    }

    /// <summary>
    /// Reads and writes with the file held, so two programs cannot both take the last code. That is why it is written where
    /// it is, and not beside it and moved over: the one waiting would then hold a file that is no longer there.
    /// </summary>
    private bool TryTakeFrom(string file)
    {
        if (Path.GetDirectoryName(file) is { } folder)
        {
            Directory.CreateDirectory(folder);
        }
        using var stream = OpenAlone(file);
        Span<byte> text = stackalloc byte[32];
        var read = stream.ReadAtLeast(text, text.Length, throwOnEndOfStream: false);
        var now = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var furthest = now + (long)(InARow * Pause).TotalMilliseconds;
        if (!long.TryParse(text[..read], CultureInfo.InvariantCulture, out var allBack) || allBack < now || allBack > furthest)
        {
            allBack = now;
        }
        if (AfterOneMore(TimeSpan.FromMilliseconds(allBack), TimeSpan.FromMilliseconds(now)) is not { } after)
        {
            return false;
        }
        ((long)after.TotalMilliseconds).TryFormat(text, out var written, default, CultureInfo.InvariantCulture);
        stream.Position = 0;
        stream.Write(text[..written]);
        stream.SetLength(written);
        return true;
    }

    private static FileStream OpenAlone(string file)
    {
        for (var tries = 100; ; tries--)
        {
            try
            {
                return new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 0);
            }
            catch (IOException) when (tries > 0)
            {
                Thread.Sleep(10);
            }
        }
    }
}
