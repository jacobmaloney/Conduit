using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Conduit.DataAccess.Repositories;
using Microsoft.Extensions.Configuration;

namespace Conduit.Sync.Security;

/// <summary>
/// AES-GCM encrypt/decrypt of per-tenant credential strings.
///
/// Key resolution precedence (see <see cref="ResolveKeyAsync"/>):
///   (a) Explicit config key <c>Sync:CredentialKey</c> (base64, 32 bytes) — dev / override.
///   (b) Explicit key file at <c>Sync:CredentialKeyPath</c> (base64, 32 bytes).
///   (c) DB keyring (the shared Conduit DB <c>CredentialKeyring</c> active row) — turnkey,
///       zero per-box setup. Loading from here NEVER writes the local file or the DB.
///   (d) The local persisted machine key file (default
///       <c>%PROGRAMDATA%\Conduit\credential.key</c> on Windows, or
///       <c>$XDG_CONFIG_HOME|~/.config/conduit/credential.key</c> on non-Windows).
///   (e) First-run last resort: generate a fresh 32-byte key and persist it to the local
///       file. This is the ONLY step that ever writes a key.
///
/// (c) implements Jacob's option-b decision: the AES credential key lives in the shared
/// Conduit DB so every server connecting to that DB auto-decrypts stored credentials with
/// zero per-box setup. ACCEPTED RISK: the key is co-located with the ciphertext. The key
/// is NEVER logged, and the keyring is never exposed by a controller/export/admin endpoint.
///
/// Security posture (Worf):
///   * The persisted key file is written with restrictive ACLs (owner / SYSTEM /
///     Administrators only on Windows; 0600 on POSIX). It is never world-readable.
///   * The key is NEVER logged. Only the resolved key SOURCE and PATH are logged.
///   * If an explicit key (config or DB keyring) is malformed (bad base64 or wrong
///     length), resolution FAILS LOUDLY with an exception rather than silently
///     regenerating — regenerating would orphan every existing encrypted credential.
///
/// Key resolution is lazy + async (the DB keyring lookup is async); it is initialized once
/// on first encrypt/decrypt under a guard, never blocked on in the constructor.
///
/// Portable across Win/Linux/containers per the symmetric-router decision.
/// </summary>
public class CredentialProtector
{
    private readonly IConfiguration _config;
    private readonly ConnectionCredentialRepository _repo;
    private readonly CredentialKeyringRepository _keyring;
    private readonly SemaphoreSlim _keyInitLock = new(1, 1);
    private byte[]? _key;

    public CredentialProtector(
        IConfiguration config,
        ConnectionCredentialRepository repo,
        CredentialKeyringRepository keyring)
    {
        _config = config;
        _repo = repo;
        _keyring = keyring;
    }

    /// <summary>
    /// Resolves the 32-byte AES key once, lazily, on first use. The DB keyring step is
    /// async, so key resolution cannot happen in the constructor without blocking.
    /// </summary>
    private async Task<byte[]> GetKeyAsync()
    {
        if (_key is not null) return _key;

        await _keyInitLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_key is not null) return _key;
            _key = await ResolveKeyAsync(_config).ConfigureAwait(false);
            return _key;
        }
        finally
        {
            _keyInitLock.Release();
        }
    }

    /// <summary>
    /// Resolves the 32-byte AES key per the documented precedence. Throws on a
    /// malformed explicit key, malformed DB keyring material, or a malformed persisted
    /// key file (never silently regenerates over existing ciphertext).
    /// </summary>
    private async Task<byte[]> ResolveKeyAsync(IConfiguration config)
    {
        // (a) Explicit config override.
        var keyB64 = config["Sync:CredentialKey"];
        if (!string.IsNullOrWhiteSpace(keyB64))
        {
            byte[] explicitKey;
            try
            {
                explicitKey = Convert.FromBase64String(keyB64.Trim());
            }
            catch (FormatException ex)
            {
                throw new InvalidOperationException(
                    "Sync:CredentialKey is set but could not be base64-decoded. " +
                    "Provide a valid base64-encoded 32-byte key or unset it to use the persisted machine key.",
                    ex);
            }

            if (explicitKey.Length != 32)
            {
                throw new InvalidOperationException(
                    $"Sync:CredentialKey decodes to {explicitKey.Length} bytes; a 32-byte key is required.");
            }

            Console.Out.WriteLine("[CredentialProtector] Using explicit Sync:CredentialKey from configuration.");
            return explicitKey;
        }

        // (b) Explicit key file path.
        var keyPath = config["Sync:CredentialKeyPath"];
        if (!string.IsNullOrWhiteSpace(keyPath))
        {
            return LoadOrCreatePersistedKey(keyPath);
        }

        // (c) DB keyring — turnkey, zero per-box setup. Loading here NEVER writes the
        // local file or the DB; only step (e) ever writes a key.
        var keyringMaterial = await _keyring.GetActiveKeyMaterialAsync().ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(keyringMaterial))
        {
            byte[] dbKey;
            try
            {
                dbKey = Convert.FromBase64String(keyringMaterial.Trim());
            }
            catch (FormatException ex)
            {
                throw new InvalidOperationException(
                    "The active CredentialKeyring key could not be base64-decoded. " +
                    "Refusing to start rather than regenerate and orphan existing credentials.",
                    ex);
            }

            if (dbKey.Length != 32)
            {
                throw new InvalidOperationException(
                    $"The active CredentialKeyring key decodes to {dbKey.Length} bytes; a 32-byte key is required.");
            }

            Console.Out.WriteLine("[CredentialProtector] Loaded credential key from the DB keyring.");
            return dbKey;
        }

        // (d) + (e) Local persisted machine key (generate on first run).
        return LoadOrCreatePersistedKey(DefaultKeyPath());
    }

    private static string DefaultKeyPath()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var programData = Environment.GetEnvironmentVariable("PROGRAMDATA");
            if (string.IsNullOrWhiteSpace(programData))
            {
                programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            }
            return Path.Combine(programData, "Conduit", "credential.key");
        }

        // POSIX: prefer XDG_CONFIG_HOME, else ~/.config.
        var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrWhiteSpace(xdg))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            xdg = Path.Combine(home, ".config");
        }
        return Path.Combine(xdg, "conduit", "credential.key");
    }

    private static byte[] LoadOrCreatePersistedKey(string keyPath)
    {
        if (File.Exists(keyPath))
        {
            string contents;
            try
            {
                contents = File.ReadAllText(keyPath).Trim();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"The persisted credential key file at '{keyPath}' exists but could not be read. " +
                    "Refusing to start rather than regenerate and orphan existing credentials.",
                    ex);
            }

            byte[] persisted;
            try
            {
                persisted = Convert.FromBase64String(contents);
            }
            catch (FormatException ex)
            {
                throw new InvalidOperationException(
                    $"The persisted credential key file at '{keyPath}' is malformed (not valid base64). " +
                    "Refusing to start rather than regenerate and orphan existing credentials. " +
                    "Restore the correct key file or remove existing ConnectionCredentials before regenerating.",
                    ex);
            }

            if (persisted.Length != 32)
            {
                throw new InvalidOperationException(
                    $"The persisted credential key file at '{keyPath}' decodes to {persisted.Length} bytes; " +
                    "a 32-byte key is required. Refusing to start rather than regenerate and orphan existing credentials.");
            }

            Console.Out.WriteLine($"[CredentialProtector] Loaded persisted credential key from '{keyPath}'.");
            return persisted;
        }

        // First run: generate a fresh CSPRNG key, persist it with restrictive ACLs.
        var key = RandomBytes(32);
        var dir = Path.GetDirectoryName(keyPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        WriteKeyFileRestricted(keyPath, Convert.ToBase64String(key));
        Console.Out.WriteLine(
            $"[CredentialProtector] No credential key found; generated a new 32-byte key and persisted it to '{keyPath}'.");
        return key;
    }

    /// <summary>
    /// Writes the base64 key to disk and locks it down so only the owner, SYSTEM, and
    /// the local Administrators group can read it (Windows) or 0600 (POSIX). The key is
    /// never logged. ACL-first semantics live in <see cref="RestrictedFileWriter"/>
    /// (shared with the secrets.json writes).
    /// </summary>
    private static void WriteKeyFileRestricted(string keyPath, string keyB64) =>
        RestrictedFileWriter.Write(keyPath, keyB64);

    private static byte[] RandomBytes(int n)
    {
        var buf = new byte[n];
        RandomNumberGenerator.Fill(buf);
        return buf;
    }

    public virtual async Task StoreAsync(Guid tenantId, string credentialName, string plaintext)
    {
        var key = await GetKeyAsync().ConfigureAwait(false);
        var ptBytes = Encoding.UTF8.GetBytes(plaintext);
        var nonce = RandomBytes(12);
        var ciphertext = new byte[ptBytes.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(key, 16))
        {
            aes.Encrypt(nonce, ptBytes, ciphertext, tag);
        }

        await _repo.UpsertAsync(new ConnectionCredentialRepository.CredentialRow
        {
            TenantId = tenantId,
            CredentialName = credentialName,
            Ciphertext = ciphertext,
            Nonce = nonce,
            Tag = tag
        });
    }

    public virtual async Task<string?> RetrieveAsync(Guid tenantId, string credentialName)
    {
        var row = await _repo.GetAsync(tenantId, credentialName);
        if (row is null) return null;

        var key = await GetKeyAsync().ConfigureAwait(false);
        var plaintext = new byte[row.Ciphertext.Length];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(row.Nonce, row.Ciphertext, row.Tag, plaintext);
            return Encoding.UTF8.GetString(plaintext);
        }
        catch (CryptographicException)
        {
            // Wrong key or tampered data. Caller decides what to do.
            return null;
        }
    }

    public Task DeleteAsync(Guid tenantId, string credentialName) =>
        _repo.DeleteAsync(tenantId, credentialName);

    /// <summary>Starts every value <see cref="ProtectAsync"/> makes, so a later format can be told apart.</summary>
    private const string ProtectedPrefix = "p1:";

    /// <summary>
    /// Protects one secret with this installation's credential key for a caller that keeps the result itself (a
    /// settings row, say) instead of a ConnectionCredentials row: the same key and the same AES-256-GCM as
    /// <see cref="StoreAsync"/>, as one string ("p1:" then base64 of nonce, tag and ciphertext).
    /// <paramref name="purpose"/> is bound in as associated data, so a value protected for one purpose does not
    /// open as another. The secret is never logged.
    /// </summary>
    public virtual async Task<string> ProtectAsync(string plaintext, string purpose)
    {
        var key = await GetKeyAsync().ConfigureAwait(false);
        var ptBytes = Encoding.UTF8.GetBytes(plaintext);
        var nonce = RandomBytes(12);
        var ciphertext = new byte[ptBytes.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(key, 16))
        {
            aes.Encrypt(nonce, ptBytes, ciphertext, tag, Encoding.UTF8.GetBytes(purpose));
        }
        CryptographicOperations.ZeroMemory(ptBytes);

        var all = new byte[nonce.Length + tag.Length + ciphertext.Length];
        nonce.CopyTo(all, 0);
        tag.CopyTo(all, nonce.Length);
        ciphertext.CopyTo(all, nonce.Length + tag.Length);
        return ProtectedPrefix + Convert.ToBase64String(all);
    }

    /// <summary>
    /// Opens what <see cref="ProtectAsync"/> made for the same <paramref name="purpose"/>. Null when the value is not
    /// one of its own, was changed, was protected for another purpose or under another key: the caller decides.
    /// </summary>
    public virtual async Task<string?> UnprotectAsync(string? protectedValue, string purpose)
    {
        if (string.IsNullOrWhiteSpace(protectedValue) || !protectedValue.StartsWith(ProtectedPrefix, StringComparison.Ordinal))
            return null;

        byte[] all;
        try
        {
            all = Convert.FromBase64String(protectedValue[ProtectedPrefix.Length..]);
        }
        catch (FormatException)
        {
            return null;
        }
        if (all.Length < 12 + 16) return null;

        var key = await GetKeyAsync().ConfigureAwait(false);
        var plaintext = new byte[all.Length - 28];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(all.AsSpan(0, 12), all.AsSpan(28), all.AsSpan(12, 16), plaintext, Encoding.UTF8.GetBytes(purpose));
            return Encoding.UTF8.GetString(plaintext);
        }
        catch (CryptographicException)
        {
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }
}
