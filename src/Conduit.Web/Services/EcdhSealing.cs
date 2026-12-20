using System.Security.Cryptography;

namespace Conduit.Web.Services;

/// <summary>
/// THE sealing math of this product, in one place: a value sealed to a P-256 public key so that only the holder of
/// the private key can open it. Ephemeral-static ECDH on nistP256, the raw shared secret (the X coordinate) through
/// HKDF-SHA256 with an empty salt and the caller's info string to a 32-byte key, then AES-256-GCM with a random
/// 12-byte nonce and a 16-byte tag. Both directions use it: the job server seals a password it generated to a
/// browser's key (the sealed password reset), and opens a password IdentityCenter sealed to the job server's own
/// script key (a script step's account). Each use has its own info string, so a value sealed for one never opens as
/// the other. Nothing here logs, and nothing here puts a value into an exception.
/// </summary>
public static class EcdhSealing
{
    public const int NonceBytes = 12;
    public const int TagBytes = 16;
    private const int KeyBytes = 32;

    /// <summary>The object identifier of NIST P-256 (secp256r1, prime256v1).</summary>
    public const string NistP256Oid = "1.2.840.10045.3.1.7";

    /// <summary>
    /// True only when <paramref name="key"/> is on the named curve NIST P-256. A key size of 256 is not enough: other
    /// 256-bit curves (secp256k1, brainpoolP256r1) have it too. A key given by explicit curve parameters is refused.
    /// The object identifier decides when Windows supplies it; otherwise the curve's name does, in any of the names
    /// the platforms give P-256.
    /// </summary>
    public static bool IsNistP256(ECDiffieHellman key)
    {
        ECCurve curve;
        try
        {
            curve = key.ExportParameters(false).Curve;
        }
        catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException or NotSupportedException)
        {
            return false;
        }
        if (!curve.IsNamed || curve.Oid is null) return false;
        if (!string.IsNullOrEmpty(curve.Oid.Value)) return curve.Oid.Value == NistP256Oid;
        return curve.Oid.FriendlyName is { } name
               && (name.Equals("nistP256", StringComparison.OrdinalIgnoreCase) || name.Equals("ECDSA_P256", StringComparison.OrdinalIgnoreCase)
                   || name.Equals("ECDH_P256", StringComparison.OrdinalIgnoreCase) || name.Equals("secp256r1", StringComparison.OrdinalIgnoreCase)
                   || name.Equals("prime256v1", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>What sealing leaves: the sender's one-time public key, the nonce, the ciphertext and its tag.</summary>
    public sealed record SealedValue(ECParameters EphemeralPublicKey, byte[] EphemeralSpki, byte[] Nonce, byte[] Ciphertext, byte[] Tag);

    /// <summary>
    /// Seals <paramref name="plaintext"/> to <paramref name="recipient"/> with a fresh one-time key and a fresh nonce.
    /// <paramref name="associatedData"/> is not secret and not carried: the opener must present the same bytes.
    /// </summary>
    public static SealedValue Seal(ECDiffieHellmanPublicKey recipient, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> info, ReadOnlySpan<byte> associatedData = default)
    {
        var fixedData = associatedData.ToArray();
        return Seal(recipient, plaintext, info, _ => fixedData);
    }

    /// <summary>
    /// <see cref="Seal(ECDiffieHellmanPublicKey, ReadOnlySpan{byte}, ReadOnlySpan{byte}, ReadOnlySpan{byte})"/> with
    /// associated data made from the one-time key's SubjectPublicKeyInfo bytes, so the sealed value can be bound to its
    /// own key: the point with the same X and the other Y gives the same AES key, and only binding the key's bytes stops
    /// it opening under the other (RUN-AS-REPLAY-01).
    /// </summary>
    public static SealedValue Seal(ECDiffieHellmanPublicKey recipient, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> info, Func<byte[], byte[]> associatedDataFor)
    {
        using var ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var associatedData = associatedDataFor(ephemeral.ExportSubjectPublicKeyInfo());
        var key = DeriveKey(ephemeral, recipient, info);
        try
        {
            var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
            var ciphertext = new byte[plaintext.Length];
            var tag = new byte[TagBytes];
            using (var gcm = new AesGcm(key, TagBytes))
                gcm.Encrypt(nonce, plaintext, ciphertext, tag, associatedData);
            return new SealedValue(ephemeral.ExportParameters(false), ephemeral.ExportSubjectPublicKeyInfo(), nonce, ciphertext, tag);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>
    /// Opens what <see cref="Seal"/> made. False, with nothing in <paramref name="plaintext"/>, for every way it can
    /// fail: another key, a changed byte, other associated data, a sender key that is not on P-256, a nonce or
    /// tag of the wrong length. It never throws for those, and never says which it was.
    /// </summary>
    public static bool TryOpen(ECDiffieHellman recipient, ReadOnlySpan<byte> ephemeralSpki, ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> tag, ReadOnlySpan<byte> info, ReadOnlySpan<byte> associatedData, out byte[] plaintext)
    {
        plaintext = Array.Empty<byte>();
        if (nonce.Length != NonceBytes || tag.Length != TagBytes) return false;

        byte[]? key = null;
        var opened = new byte[ciphertext.Length];
        try
        {
            using var sender = ECDiffieHellman.Create();
            sender.ImportSubjectPublicKeyInfo(ephemeralSpki, out var read);
            if (read != ephemeralSpki.Length) return false;
            // The sender's key must be on P-256 by name, not merely 256 bits long.
            if (!IsNistP256(sender)) return false;

            key = DeriveKey(recipient, sender.PublicKey, info);
            using (var gcm = new AesGcm(key, TagBytes))
                gcm.Decrypt(nonce, ciphertext, tag, opened, associatedData);
            plaintext = opened;
            return true;
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException or PlatformNotSupportedException)
        {
            CryptographicOperations.ZeroMemory(opened);
            return false;
        }
        finally
        {
            if (key is not null) CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>ECDH raw secret, then HKDF-SHA256 (empty salt, <paramref name="info"/>) to the AES key. The shared secret is zeroed.</summary>
    private static byte[] DeriveKey(ECDiffieHellman own, ECDiffieHellmanPublicKey other, ReadOnlySpan<byte> info)
    {
        var shared = own.DeriveRawSecretAgreement(other);
        try
        {
            var key = new byte[KeyBytes];
            HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, key, ReadOnlySpan<byte>.Empty, info);
            return key;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(shared);
        }
    }
}
