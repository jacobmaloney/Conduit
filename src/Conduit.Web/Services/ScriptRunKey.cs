using System.Security.Cryptography;
using System.Text;
using Conduit.Sync.Security;

namespace Conduit.Web.Services;

/// <summary>
/// The account a script step names instead of this service's own, as it travels in a RunScript payload's
/// <c>runAs</c> object. The password is never here in the clear: IdentityCenter sealed it to this job server's
/// script key (<see cref="ScriptRunAsSealing"/>), and only <see cref="Ciphertext"/> and <see cref="Tag"/> carry it.
/// </summary>
public sealed record ScriptRunAs(string Username, string KeyId, string Epk, string Nonce, string Ciphertext, string Tag);

/// <summary>
/// How a script step's account password is sealed for one job server, over the one shared sealing
/// (<see cref="EcdhSealing"/>). The sealed value is bound to the account, the exact script text, the function it was
/// sealed for and the moment the command stops being waited for: the associated data is the user name, the script's
/// SHA-256 in lower-case hex, the function name and the payload's <c>notAfterUtc</c> string exactly as it arrived (never
/// parsed and written again), one per line. Lifted into another command, or kept past its moment and re-sent with
/// another, it does not open.
/// </summary>
public static class ScriptRunAsSealing
{
    /// <summary>The HKDF info string. Part of the contract with IdentityCenter; changing it orphans every saved account.</summary>
    public const string Info = "IdentityCenter script run-as v1";

    /// <summary>The longest password, in UTF-8 bytes, this job server will try to open.</summary>
    public const int MaxPasswordBytes = 1024;

    private static readonly byte[] InfoBytes = Encoding.UTF8.GetBytes(Info);

    /// <summary>Lower-case hex of the first 16 bytes of SHA-256 over the DER SubjectPublicKeyInfo.</summary>
    public static string KeyId(ReadOnlySpan<byte> subjectPublicKeyInfo) =>
        Convert.ToHexString(SHA256.HashData(subjectPublicKeyInfo).AsSpan(0, 16)).ToLowerInvariant();

    /// <param name="notAfterUtc">The payload's top-level <c>notAfterUtc</c> string, character for character.</param>
    public static byte[] AssociatedData(string username, string scriptSha256, string function, string notAfterUtc) =>
        Encoding.UTF8.GetBytes(string.Concat(username, "\n", scriptSha256.Trim().ToLowerInvariant(), "\n", function, "\n", notAfterUtc));

    /// <summary>
    /// Seals <paramref name="secret"/> for the job server whose script key is <paramref name="recipientSpki"/>.
    /// IdentityCenter does this in production; here it serves the tests and the fixed vector both sides open.
    /// A recipient key that is not on P-256 is refused with <see cref="CryptographicException"/>.
    /// </summary>
    public static ScriptRunAs Seal(ReadOnlySpan<byte> recipientSpki, string username, string scriptSha256, string function, string notAfterUtc,
        ReadOnlySpan<char> secret)
    {
        using var recipient = ECDiffieHellman.Create();
        recipient.ImportSubjectPublicKeyInfo(recipientSpki, out _);
        if (!EcdhSealing.IsNistP256(recipient)) throw new CryptographicException("The script key is not a P-256 key.");
        var plaintext = new byte[Encoding.UTF8.GetByteCount(secret)];
        try
        {
            Encoding.UTF8.GetBytes(secret, plaintext);
            var box = EcdhSealing.Seal(recipient.PublicKey, plaintext, InfoBytes, AssociatedData(username, scriptSha256, function, notAfterUtc));
            return new ScriptRunAs(username, KeyId(recipientSpki), Convert.ToBase64String(box.EphemeralSpki),
                Convert.ToBase64String(box.Nonce), Convert.ToBase64String(box.Ciphertext), Convert.ToBase64String(box.Tag));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    /// <summary>
    /// The opened secret as characters the caller must clear, or null when the sealed value does not open with this
    /// key for this account, script, function and <paramref name="notAfterUtc"/> string. Null is the only answer for
    /// every reason, and nothing is thrown.
    /// </summary>
    public static char[]? Open(ECDiffieHellman key, ScriptRunAs runAs, string scriptSha256, string function, string notAfterUtc)
    {
        byte[] epk, nonce, ciphertext, tag;
        try
        {
            epk = Convert.FromBase64String(runAs.Epk);
            nonce = Convert.FromBase64String(runAs.Nonce);
            ciphertext = Convert.FromBase64String(runAs.Ciphertext);
            tag = Convert.FromBase64String(runAs.Tag);
        }
        catch (FormatException)
        {
            return null;
        }
        if (ciphertext.Length > MaxPasswordBytes) return null;

        if (!EcdhSealing.TryOpen(key, epk, nonce, ciphertext, tag, InfoBytes, AssociatedData(runAs.Username, scriptSha256, function, notAfterUtc), out var opened))
            return null;
        try
        {
            return Encoding.UTF8.GetChars(opened);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(opened);
        }
    }
}

/// <summary>This job server's script key: the private half for opening, and the public half it announces.</summary>
public sealed class ScriptRunKeyPair : IDisposable
{
    public ScriptRunKeyPair(ECDiffieHellman key)
    {
        Key = key;
        var spki = key.ExportSubjectPublicKeyInfo();
        Id = ScriptRunAsSealing.KeyId(spki);
        Spki = Convert.ToBase64String(spki);
    }

    /// <summary>The private key. Never logged, never sent, never shown.</summary>
    public ECDiffieHellman Key { get; }
    /// <summary>What an administrator compares with IdentityCenter: a short name for the public key, not the key.</summary>
    public string Id { get; }
    /// <summary>Base64 of the DER SubjectPublicKeyInfo: the public half, as the heartbeat carries it.</summary>
    public string Spki { get; }

    public void Dispose() => Key.Dispose();
}

/// <summary>The public half of the script key, as the heartbeat and the Configuration page use it.</summary>
public sealed record ScriptRunKeyAnnouncement(string Id, string Spki);

/// <summary>The seam between the executor and where this job server keeps its script key.</summary>
public interface IScriptRunKey
{
    /// <summary>The key pair, made on first need. The caller disposes it.</summary>
    Task<ScriptRunKeyPair> GetOrCreateAsync();
}

/// <summary>
/// This job server's script key pair: P-256, made once on first need and kept in the SystemConfiguration table under
/// <see cref="ConfigurationKey"/>, the private key protected at rest by <see cref="CredentialProtector"/>. It is read
/// from the table each time, so every scope on this job server sees the one key. A stored value that no longer opens
/// (the installation's credential key was replaced) is replaced by a new pair, whose id differs: accounts saved for
/// the old key are then refused by name until they are saved again in IdentityCenter. A table that cannot be read
/// makes nothing: the read's failure leaves this class.
/// </summary>
public sealed class ScriptRunKeyStore : IScriptRunKey
{
    public const string ConfigurationKey = "Scripts.KeyPair";
    /// <summary>What the protected value is bound to, so it opens as nothing else this installation protects.</summary>
    private const string Purpose = "Scripts.KeyPair/v1";
    private const string Description =
        "This job server's key pair for script step accounts. The private key is protected; IdentityCenter seals an account's password to the public key.";

    /// <summary>One maker at a time in this process: the heartbeat and a command may both find no key at the same moment.</summary>
    private static readonly SemaphoreSlim Making = new(1, 1);

    private readonly Func<Task<string?>> _read;
    private readonly Func<string, Task> _write;
    private readonly CredentialProtector _protector;
    private readonly ILogger<ScriptRunKeyStore> _logger;

    public ScriptRunKeyStore(SystemConfigurationService configuration, CredentialProtector protector, ILogger<ScriptRunKeyStore> logger)
        : this(() => configuration.GetAsync(ConfigurationKey),
               stored => configuration.SetAsync(ConfigurationKey, stored, "Protected", Description),
               protector, logger)
    {
    }

    /// <summary>The same store over any place that keeps one string; the tests keep it in memory.</summary>
    public ScriptRunKeyStore(Func<Task<string?>> read, Func<string, Task> write, CredentialProtector protector, ILogger<ScriptRunKeyStore> logger)
    {
        _read = read;
        _write = write;
        _protector = protector;
        _logger = logger;
    }

    public async Task<ScriptRunKeyPair> GetOrCreateAsync()
    {
        if (await ReadAsync() is { } existing) return existing;

        await Making.WaitAsync();
        try
        {
            if (await ReadAsync() is { } madeMeanwhile) return madeMeanwhile;

            var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            try
            {
                var pkcs8 = key.ExportPkcs8PrivateKey();
                try
                {
                    await _write(await _protector.ProtectAsync(Convert.ToBase64String(pkcs8), Purpose));
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(pkcs8);
                }
                var pair = new ScriptRunKeyPair(key);
                _logger.LogWarning("A script key pair was made for this job server (key id {KeyId}).", pair.Id);
                return pair;
            }
            catch
            {
                key.Dispose();
                throw;
            }
        }
        finally
        {
            Making.Release();
        }
    }

    /// <summary>The stored pair; null when none is stored or the stored value does not open as a P-256 key.</summary>
    private async Task<ScriptRunKeyPair?> ReadAsync()
    {
        var stored = await _read();
        if (string.IsNullOrWhiteSpace(stored)) return null;

        var opened = await _protector.UnprotectAsync(stored, Purpose);
        if (opened is null)
        {
            _logger.LogWarning("The stored script key pair of this job server could not be opened with this installation's credential key; a new pair replaces it.");
            return null;
        }

        var key = ECDiffieHellman.Create();
        try
        {
            var pkcs8 = Convert.FromBase64String(opened);
            try
            {
                key.ImportPkcs8PrivateKey(pkcs8, out _);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(pkcs8);
            }
            if (!EcdhSealing.IsNistP256(key)) throw new CryptographicException();
            return new ScriptRunKeyPair(key);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            key.Dispose();
            _logger.LogWarning("The stored script key pair of this job server is not a readable P-256 key; a new pair replaces it.");
            return null;
        }
    }
}
