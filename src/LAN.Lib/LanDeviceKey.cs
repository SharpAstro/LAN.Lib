using System;
using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;

namespace LAN.Lib;

/// <summary>
/// This machine's own keys, made once and kept: what it proves itself with to the machines it has paired with. Two key
/// pairs, one to agree session keys and one to sign, since a key should have one job.
/// <para><b>Where it is kept is the application's.</b> <see cref="Export"/> is the secret itself, unencrypted, for a
/// credential store (Windows Credential Manager, a file only the user can read). Whoever has it is this machine to every
/// peer it paired with, until they revoke it.</para>
/// <para><b>A key that cannot be read back is not to be replaced in silence</b>: a new one is a stranger to every peer, so
/// every pairing would have to be made again. That is a person's decision, which is why there is no "load or create".</para>
/// </summary>
public sealed class LanDeviceKey : IDisposable
{
    private const string Prefix = "p384-private.";

    private readonly object _signingGate = new object();
    private readonly P384AgreementKey _agreement;
    private readonly ECDsa _signing;

    internal LanDeviceKey(ECDiffieHellman agreement, ECDsa signing)
    {
        _agreement = new P384AgreementKey(agreement);
        _signing = signing;
        Public = new LanPeerKey(_agreement.PublicKey, P384.Export(signing.ExportParameters(includePrivateParameters: false).Q));
    }

    /// <summary>The half its peers keep.</summary>
    public LanPeerKey Public { get; }

    internal IAgreementKey Agreement => _agreement;

    /// <summary>Makes a new pair of key pairs.</summary>
    public static LanDeviceKey Create() =>
        new LanDeviceKey(ECDiffieHellman.Create(ECCurve.NamedCurves.nistP384), ECDsa.Create(ECCurve.NamedCurves.nistP384));

    /// <summary>The private keys as text, to put in a credential store. <b>Secret</b>: never log it, and never send it anywhere.</summary>
    public string Export()
    {
        var agreement = _agreement.ExportPrivate();
        byte[] signing;
        lock (_signingGate)
        {
            signing = _signing.ExportPkcs8PrivateKey();
        }
        var text = $"{Prefix}{Base64Url.EncodeToString(agreement)}.{Base64Url.EncodeToString(signing)}";
        CryptographicOperations.ZeroMemory(agreement);
        CryptographicOperations.ZeroMemory(signing);
        return text;
    }

    /// <summary>Reads what <see cref="Export"/> gave; false for anything else.</summary>
    public static bool TryImport(string? text, [NotNullWhen(true)] out LanDeviceKey? key)
    {
        key = null;
        if (text is null || !text.StartsWith(Prefix, StringComparison.Ordinal) || text[Prefix.Length..].Split('.') is not [var agreementText, var signingText]
            || !Base64Url.IsValid(agreementText) || !Base64Url.IsValid(signingText))
        {
            return false;
        }

        var agreement = ECDiffieHellman.Create();
        var signing = ECDsa.Create();
        try
        {
            agreement.ImportPkcs8PrivateKey(Base64Url.DecodeFromChars(agreementText), out _);
            signing.ImportPkcs8PrivateKey(Base64Url.DecodeFromChars(signingText), out _);
            // Another curve's key imports as well as P-384's; its public half then is no point of ours.
            if (IsP384(agreement.ExportParameters(false)) && IsP384(signing.ExportParameters(false)))
            {
                key = new LanDeviceKey(agreement, signing);
            }
        }
        catch (CryptographicException)
        {
            // Not a key: answered below.
        }
        if (key is null)
        {
            agreement.Dispose();
            signing.Dispose();
        }
        return key is not null;
    }

    /// <summary>
    /// Signs <paramref name="data"/> for <paramref name="purpose"/>, for a peer to check with <see cref="LanPeerKey.Verify"/>:
    /// a statement that stands by itself, outside any session, such as "approve this one action". What was signed for one
    /// purpose never verifies for another. See <see cref="LanPeerKey.Verify"/> for what a signature does not say.
    /// </summary>
    public byte[] Sign(string purpose, ReadOnlySpan<byte> data)
    {
        LanPeerKey.ThrowIfOwnPurpose(purpose);
        return SignOwn(purpose, data);
    }

    internal byte[] SignOwn(string purpose, ReadOnlySpan<byte> data)
    {
        var hash = LanPeerKey.HashToSign(purpose, data);
        lock (_signingGate)
        {
            return _signing.SignHash(hash);
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _agreement.Dispose();
        _signing.Dispose();
    }

    private static bool IsP384(ECParameters parameters) =>
        parameters.Q is { X.Length: 48, Y.Length: 48 } && P384.IsPublicKey(P384.Export(parameters.Q));
}
