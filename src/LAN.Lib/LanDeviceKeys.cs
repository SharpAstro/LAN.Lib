using System;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LAN.Lib;

/// <summary>Where <see cref="LanDeviceKeys"/> keeps a machine's key: the operating system's credential store, or a file that only its user can read.</summary>
public interface ILanKeyStore
{
    /// <summary>What a person knows the place by, for what they are told: <c>Windows' Credential Manager (pilot/device-key)</c>.</summary>
    string Where { get; }

    /// <summary>The text that was kept there, or null for none. It may throw an <see cref="IOException"/>, an <see cref="UnauthorizedAccessException"/> or a <see cref="Win32Exception"/>.</summary>
    string? Get();

    /// <summary>Keeps <paramref name="key"/>, which is the secret itself.</summary>
    void Set(string key);
}

/// <summary>This machine's key is there and cannot be read, or cannot be kept. The message is for the person, who has to decide.</summary>
public sealed class LanDeviceKeyException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// This machine's own key (<see cref="LanDeviceKey"/>) for one application, made at the first pairing and kept: the programs of a user share one, and each asks for it here.
/// <para><b>It is never replaced in silence.</b> A new key is a stranger to every machine that was paired. A credential store says nothing for a key it does not have and nothing for one it cannot give, so
/// <c>device-key.json</c> in the application's folder notes that there is one, with its public half. With the note and without the key, the person is told and decides.</para>
/// </summary>
/// <param name="folder">Where the application keeps its data: the note goes there, and what keeps two programs from each making a key.</param>
/// <param name="store">Where the key goes.</param>
public sealed class LanDeviceKeys(string folder, ILanKeyStore store)
{
    private const string Named = "device-key";

    /// <summary>How long another program has to finish making the key.</summary>
    private static readonly TimeSpan MakingLimit = TimeSpan.FromSeconds(10);

    private readonly object _gate = new object();
    private LanDeviceKey? _key;

    /// <summary>The note that there is a key: <c>{ "public": …, "madeAt": … }</c>. Nothing in it is secret.</summary>
    public string NotePath { get; } = Path.Combine(folder, Named + ".json");

    /// <summary>The key, or null when this machine has none yet, which means that it was never paired. Not the caller's to dispose.</summary>
    /// <exception cref="LanDeviceKeyException">There is one, and it cannot be read.</exception>
    public LanDeviceKey? Read()
    {
        lock (_gate)
        {
            return _key ??= ReadStored();
        }
    }

    /// <summary>The key, made now if this machine has none: for a pairing, which is the only reason to have one. Not the caller's to dispose.</summary>
    /// <exception cref="LanDeviceKeyException">There is one and it cannot be read, or a new one cannot be kept.</exception>
    public async Task<LanDeviceKey> ReadOrMakeAsync(CancellationToken cancellationToken)
    {
        if (Read() is { } there)
        {
            return there;
        }
        // Held while a key is made: two programs of this user that pair for the first time at once must not make two.
        await using var making = await LockAsync(cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            return _key ??= ReadStored() ?? Make();
        }
    }

    private LanDeviceKey? ReadStored()
    {
        // Looked for first: whoever makes the key keeps it and then writes the note. So with a note the key was there before this asks for it.
        var isNoted = File.Exists(NotePath);
        string? text;
        try
        {
            text = store.Get();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            throw new LanDeviceKeyException($"This machine's key cannot be read from {store.Where}: {ex.Message}", ex);
        }
        if (text is null)
        {
            return isNoted
                ? throw new LanDeviceKeyException($"This machine's key is not in {store.Where} any more, or cannot be read from there. Every pairing rests on it, so it is not replaced by itself: "
                    + $"to have a new one made, delete {NotePath}, start the program again, and pair each machine again")
                : null;
        }
        if (!LanDeviceKey.TryImport(text, out var key))
        {
            throw new LanDeviceKeyException($"What {store.Where} holds as this machine's key is none that this version can read. Every pairing rests on it, so it is not replaced by itself: "
                + $"to have a new one made, delete that and {NotePath}, start the program again, and pair each machine again");
        }
        // A program that ended between keeping the key and noting it left no note.
        if (!isNoted)
        {
            Note(key);
        }
        return key;
    }

    private LanDeviceKey Make()
    {
        var key = LanDeviceKey.Create();
        try
        {
            store.Set(key.Export());
            // Read back, as a pairing made with a key that was not kept is lost at the next start.
            if (store.Get() is not { } kept || !LanDeviceKey.TryImport(kept, out var read) || read.Public != key.Public)
            {
                throw new LanDeviceKeyException($"{store.Where} did not keep this machine's new key, so nothing was paired");
            }
            read.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            key.Dispose();
            throw new LanDeviceKeyException($"This machine's new key cannot be kept in {store.Where}: {ex.Message}", ex);
        }
        Note(key);
        return key;
    }

    private void Note(LanDeviceKey key)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("public", key.Public.ToString());
            writer.WriteString("madeAt", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteEndObject();
        }
        try
        {
            File.WriteAllBytes(NotePath, stream.ToArray());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Another program is writing the same note, or the folder takes none: the key is kept either way, and the next read notes it.
        }
    }

    private async Task<FileStream> LockAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, Named + ".lock");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(MakingLimit);
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Another program has it, or is just deleting it.
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(25), limit.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new LanDeviceKeyException($"This machine's key could not be made: {path} stayed locked for {MakingLimit.TotalSeconds:0} s ({ex.Message})", ex);
                }
            }
        }
    }
}
