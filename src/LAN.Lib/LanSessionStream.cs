using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace LAN.Lib;

/// <summary>Why an encrypted connection did not come about, although something took the connection.</summary>
public enum LanConnectRefusal
{
    /// <summary>What answered does not talk encrypted: an older version of the application, or another program or machine at that address.</summary>
    NotEncrypted,

    /// <summary>It did not answer within <see cref="LanSessionStream.StartLimit"/>.</summary>
    NoAnswer,

    /// <summary>It does not hold the key that was asked for: the machine was set up anew, or another one has its address.</summary>
    AnotherKey,
}

/// <summary>
/// An encrypted connection that did not come about. Nothing was said over it. Never go on without encryption after one: whoever has the other machine's address could have made it fail.
/// </summary>
public sealed class LanConnectRefusedException(LanConnectRefusal why, string message) : IOException(message)
{
    /// <summary>Why, for an application that has words of its own.</summary>
    public LanConnectRefusal Why { get; } = why;

    /// <summary>
    /// The one that <paramref name="ex"/> was caused by, or null. HTTP and a web socket each wrap what ended their connection in an exception of their own, and a web socket's message does not say why.
    /// </summary>
    public static LanConnectRefusedException? In(Exception? ex)
    {
        while (ex is not null and not LanConnectRefusedException)
        {
            ex = ex.InnerException;
        }
        return ex as LanConnectRefusedException;
    }
}

/// <summary>
/// A connection between two paired machines, encrypted with a <see cref="LanSession"/> of its own: what is written goes out sealed, and only what opens is read. HTTP and its WebSockets run over it as over a
/// plain connection: <see cref="AskAsync(Stream, LanDeviceKey, LanPeerKey, CancellationToken)"/> in a <c>SocketsHttpHandler.ConnectCallback</c>, and <see cref="AnswerAsync(Stream, Stream, LanDeviceKey?, CancellationToken)"/> below HTTP in the server.
/// <para><b>No request goes out before the other machine has proved its key,</b> so one that has taken its address learns nothing.</para>
/// <para><b>One port for both.</b> A hello is a frame, whose first byte is the zero of a small length (<see cref="FirstByte"/>), and a plain HTTP request starts with a letter. So a server tells the two apart by one
/// byte, and may go on serving plain HTTP beside this.</para>
/// <para><b>Nobody, or somebody else.</b> A machine that cannot open a hello, as it was made for another key, answers it with an empty frame, and the asker gets <see cref="LanConnectRefusal.AnotherKey"/>. A connection that ends
/// without an answer is of a machine that is not there: at the end of a port forward something takes the connection, and closes it when nothing listens over there. That is an <see cref="IOException"/> as any other, and no
/// reason to pair the two again.</para>
/// <para><b>On the wire</b> everything is a frame: four bytes of length, big endian, and that many bytes. The hello and its answer come first, then sealed messages that carry at most <see cref="MostInOne"/> bytes each.</para>
/// <para><b>A cancelled read loses nothing</b>, since Kestrel and HttpClient both cancel reads on connections they go on using: what arrived is kept for the next one. A write that was cancelled or failed is the last, as nobody
/// can say how much of its frame went out.</para>
/// <para><b>A cut</b> inside a frame is an error here. One between two frames looks like an end, and HTTP's lengths and a WebSocket's closing message say whether it came too early.</para>
/// </summary>
public sealed class LanSessionStream : Stream
{
    /// <summary>What an encrypted connection starts with, and no HTTP request does.</summary>
    public const byte FirstByte = 0;

    /// <summary>How much one frame carries at most. A message is an array of its own, and this size keeps them off the large object heap.</summary>
    public const int MostInOne = 64 * 1024;

    /// <summary>How long a machine has for its half of the start: its hello, or the answer to one.</summary>
    public static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(10);

    private const int LengthBytes = sizeof(int);

    // An answer costs a few milliseconds of a core, for whoever sends a hello: a flood of them may not take all of the machine.
    private static readonly SemaphoreSlim Answering = new SemaphoreSlim(4, 4);

    // Stands for the key of a machine that has none: no hello was ever made for it.
    private static readonly Lazy<LanDeviceKey> Nobodys = new Lazy<LanDeviceKey>(LanDeviceKey.Create);

    private readonly Stream _from;
    private readonly Stream _to;
    private readonly LanSession _session;
    private readonly long _mostBytes;
    private readonly SemaphoreSlim _writing = new SemaphoreSlim(1, 1);

    // What arrived and is not opened yet: _sealed[_start.._end]. A field, so that it outlives a cancelled read.
    private readonly byte[] _sealed = new byte[LengthBytes + LanSession.Overhead + MostInOne];
    private int _start;
    private int _end;

    // What was opened and not handed out yet.
    private ReadOnlyMemory<byte> _plain;
    private bool _cut;

    internal LanSessionStream(Stream from, Stream to, LanSession session, long mostBytes = LanSession.MostBytes)
    {
        _from = from;
        _to = to;
        _session = session;
        _mostBytes = mostBytes;
    }

    /// <summary>The machine at the other end, which proved that it holds this key.</summary>
    public LanPeerKey Peer => _session.Peer;

    /// <summary>
    /// Starts an encrypted connection over <paramref name="plain"/> to the machine that holds <paramref name="peer"/>. <paramref name="plain"/> is the result's from then on, and stays the caller's when this throws.
    /// </summary>
    /// <param name="own">This machine's key.</param>
    /// <exception cref="LanConnectRefusedException">The other end does not talk encrypted, or did not prove the key.</exception>
    /// <exception cref="IOException">The connection ended without an answer: nobody is there.</exception>
    public static Task<LanSessionStream> AskAsync(Stream plain, LanDeviceKey own, LanPeerKey peer, CancellationToken cancellationToken) =>
        AskAsync(plain, own, peer, TimeProvider.System, cancellationToken);

    internal static async Task<LanSessionStream> AskAsync(Stream plain, LanDeviceKey own, LanPeerKey peer, TimeProvider time, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plain);
        using var late = new CancellationTokenSource(StartLimit, time);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, late.Token);
        using var ask = new LanSessionAsk(own, peer);
        byte[]? answer;
        try
        {
            await WriteFrameAsync(plain, ask.Hello, limit.Token).ConfigureAwait(false);
            answer = await ReadStartAsync(plain, limit.Token).ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            throw new LanConnectRefusedException(LanConnectRefusal.NotEncrypted, "The machine at that address answered without encryption");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new LanConnectRefusedException(LanConnectRefusal.NoAnswer, $"The machine at that address took the connection and did not answer within {StartLimit.TotalSeconds:0} s");
        }
        if (answer is null)
        {
            throw new IOException("The machine at that address took the connection and ended it without a word");
        }
        return ask.TryOpen(answer, out var session, out _)
            ? new LanSessionStream(plain, plain, session)
            : throw new LanConnectRefusedException(LanConnectRefusal.AnotherKey, "The machine at that address does not hold the key it was asked for");
    }

    /// <summary>
    /// Answers the hello that arrives on <paramref name="from"/>: the encrypted connection, whose the two streams are from then on, or null for a hello this machine cannot open (it was made for another key, and is answered with an
    /// empty frame), for bytes that are none, and when none came within <see cref="StartLimit"/>. The connection is of no more use then.
    /// <para><b>Anybody who has this machine's public key gets a connection.</b> Whose key it is says <see cref="Peer"/>: look up what that machine may do on every request, as it may be revoked by the next one. One that is not
    /// paired is to be treated as a caller over plain HTTP is, so the connection itself tells nobody who is paired.</para>
    /// </summary>
    /// <param name="from">Where the other machine's frames arrive.</param>
    /// <param name="to">Where this one's go; the same stream as <paramref name="from"/> for a socket.</param>
    /// <param name="own">This machine's key; null when it has none, and so can open no hello.</param>
    public static Task<LanSessionStream?> AnswerAsync(Stream from, Stream to, LanDeviceKey? own, CancellationToken cancellationToken) => AnswerAsync(from, to, own, TimeProvider.System, cancellationToken);

    internal static async Task<LanSessionStream?> AnswerAsync(Stream from, Stream to, LanDeviceKey? own, TimeProvider time, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        using var late = new CancellationTokenSource(StartLimit, time);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, late.Token);
        try
        {
            return await AnswerWithinAsync(from, to, own, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static async Task<LanSessionStream?> AnswerWithinAsync(Stream from, Stream to, LanDeviceKey? own, CancellationToken cancellationToken)
    {
        byte[]? hello;
        try
        {
            hello = await ReadStartAsync(from, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            return null;
        }
        if (hello is null)
        {
            return null;
        }
        LanSession? session;
        byte[]? answer;
        await Answering.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!LanSession.TryAnswer(own ?? Nobodys.Value, hello, static _ => true, out session, out answer, out var why) && why == LanRefusal.Altered)
            {
                answer = [];
            }
        }
        finally
        {
            Answering.Release();
        }
        if (answer is null)
        {
            return null;
        }
        try
        {
            await WriteFrameAsync(to, answer, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            session?.Dispose();
            throw;
        }
        return session is null ? null : new LanSessionStream(from, to, session);
    }

    /// <summary>One frame of the start, or null when the connection ended first.</summary>
    /// <exception cref="InvalidDataException">What arrived is too long for one: HTTP, say, whose first four letters are a length of a gigabyte.</exception>
    private static async Task<byte[]?> ReadStartAsync(Stream from, CancellationToken cancellationToken)
    {
        var length = new byte[LengthBytes];
        if (await from.ReadAtLeastAsync(length, length.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false) < length.Length)
        {
            return null;
        }
        var bytes = BinaryPrimitives.ReadInt32BigEndian(length);
        if (bytes is < 0 or > LanSession.HelloBytes)
        {
            throw new InvalidDataException("Not a frame of an encrypted connection's start");
        }
        var frame = new byte[bytes];
        return await from.ReadAtLeastAsync(frame, bytes, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false) < bytes ? null : frame;
    }

    /// <summary>Reads what the other machine sent, or 0 once it has ended the connection. An empty <paramref name="buffer"/> waits until there is something to read.</summary>
    /// <exception cref="IOException">What arrived does not open (it was changed on the way, left out or sent twice), or the connection was cut inside a frame.</exception>
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (_plain.IsEmpty)
        {
            if (TryOpenNext())
            {
                continue;
            }
            // The rest of a frame needs the room of those before it.
            if (_start > 0)
            {
                _sealed.AsSpan(_start, _end - _start).CopyTo(_sealed);
                _end -= _start;
                _start = 0;
            }
            var arrived = await _from.ReadAsync(_sealed.AsMemory(_end), cancellationToken).ConfigureAwait(false);
            if (arrived == 0)
            {
                return _end == 0 ? 0 : throw new IOException("The encrypted connection was cut in the middle of a message");
            }
            _end += arrived;
        }
        var count = Math.Min(buffer.Length, _plain.Length);
        _plain[..count].CopyTo(buffer);
        _plain = _plain[count..];
        return count;
    }

    /// <inheritdoc/>
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <summary>Opens the first frame that arrived; false when it is not whole yet. One that does not open stays the first, so nothing after it is ever read.</summary>
    private bool TryOpenNext()
    {
        var arrived = _sealed.AsSpan(_start, _end - _start);
        if (arrived.Length < LengthBytes)
        {
            return false;
        }
        var length = BinaryPrimitives.ReadInt32BigEndian(arrived);
        if (length is < 0 or > LanSession.Overhead + MostInOne)
        {
            throw new IOException("What arrived on the encrypted connection is no message of it");
        }
        if (arrived.Length < LengthBytes + length)
        {
            return false;
        }
        if (!_session.TryOpen(arrived.Slice(LengthBytes, length), out var message, out var why))
        {
            throw new IOException($"A message on the encrypted connection does not open ({why})");
        }
        _start += LengthBytes + length;
        _plain = message;
        return true;
    }

    /// <inheritdoc/>
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        // Messages open in the order they were sealed, so they have to go out in it.
        await _writing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            while (!buffer.IsEmpty)
            {
                if (_cut)
                {
                    throw new IOException("An earlier write to the encrypted connection was cut short");
                }
                var piece = buffer[..Math.Min(buffer.Length, MostInOne)];
                if (_session.BytesSealed > _mostBytes - piece.Length)
                {
                    // To HTTP this is a connection that ended, and the next one has keys of its own. A smaller piece that would still fit may not follow: the other end would read on without the one left out.
                    _cut = true;
                    throw new IOException("The encrypted connection has carried as much as its keys are good for");
                }
                _cut = true;
                await WriteFrameAsync(_to, _session.Seal(piece.Span), cancellationToken).ConfigureAwait(false);
                _cut = false;
                buffer = buffer[piece.Length..];
            }
        }
        finally
        {
            _writing.Release();
        }
    }

    /// <inheritdoc/>
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    // In one write, so that its length is not a packet of its own.
    private static async ValueTask WriteFrameAsync(Stream to, ReadOnlyMemory<byte> message, CancellationToken cancellationToken)
    {
        var frame = ArrayPool<byte>.Shared.Rent(LengthBytes + message.Length);
        try
        {
            BinaryPrimitives.WriteInt32BigEndian(frame, message.Length);
            message.CopyTo(frame.AsMemory(LengthBytes));
            await to.WriteAsync(frame.AsMemory(0, LengthBytes + message.Length), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(frame);
        }
    }

    /// <inheritdoc/>
    public override Task FlushAsync(CancellationToken cancellationToken) => _to.FlushAsync(cancellationToken);

    /// <inheritdoc/>
    public override void Flush() => _to.Flush();

    /// <summary>Not supported: HTTP reads and writes asynchronously on both ends, and a thread blocked here would only hide a mistake.</summary>
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("An encrypted connection is read asynchronously");

    /// <summary>Not supported, as <see cref="Read(byte[], int, int)"/> is not.</summary>
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException("An encrypted connection is written asynchronously");

    /// <inheritdoc/>
    public override bool CanRead => true;

    /// <inheritdoc/>
    public override bool CanWrite => true;

    /// <inheritdoc/>
    public override bool CanSeek => false;

    /// <inheritdoc/>
    public override long Length => throw new NotSupportedException();

    /// <inheritdoc/>
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <inheritdoc/>
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc/>
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <summary>Ends the connection: disposes the streams it runs over and its keys.</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _from.Dispose();
            _to.Dispose();
            _session.Dispose();
        }
        base.Dispose(disposing);
    }
}
