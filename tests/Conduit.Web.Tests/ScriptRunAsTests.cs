using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Conduit.DataAccess;
using Conduit.DataAccess.Repositories;
using Conduit.Sync.Security;
using Conduit.Web.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>
/// RUN-AS-ACCOUNT-01 (Jacob 2026-12-19): a script step may name its own Windows account. Its password arrives sealed to
/// this job server's script key, bound to the account, the script text and the function; it is opened here only for the
/// one run, after every other check, and is never logged, stored, put on a command line or written into a result.
/// </summary>
public class ScriptRunAsTests
{
    private readonly Xunit.Abstractions.ITestOutputHelper _output;
    public ScriptRunAsTests(Xunit.Abstractions.ITestOutputHelper output) => _output = output;

    private const string Body = "function Set-Example($Request) { $Request.Put('description', 'x') }";
    private const string Function = "Set-Example";
    private const string Https = "https://identitycenter.example.test";
    private const string Secret = "Unit-Test-Only pässword 9";

    // ── BEGIN FIXED VECTOR (v2, RUN-AS-REPLAY-01; sealed by an implementation independent of both products) ────
    // A throwaway key and a made-up password, made for this vector only, sealed by Python's cryptography library
    // following the contract step by step. IdentityCenter's ScriptStepAccountTests opens the same constants, so both
    // products are held to one result. Associated data: seven lines, username, script SHA-256 (lower-case hex), function,
    // notAfterUtc string, timeoutSeconds text, request SHA-256 (lower-case hex), one-time key SHA-256 (lower-case hex).
    internal const string VectorPkcs8 = "MIGHAgEAMBMGByqGSM49AgEGCCqGSM49AwEHBG0wawIBAQQg/dLW8uOEzwqRqGkVPm+YcKkv/OAIDkPzZwZYE6xkDjGhRANCAAQ8TfF88EPiTemWEgKurhMJY5cgmaQxHaqTdCfLMmVT/QSVbftODUVzZV29TRMfntc4JkyMv0cGQfiGu4w97+QV";
    internal const string VectorKeyId = "22ee863594d220ba2bbea01cc8f2ad72";
    internal const string VectorUser = "LAB\\svc-scripts";
    internal const string VectorSha = "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08";
    internal const string VectorFunction = "Set-Example";
    internal const string VectorNotAfter = "2026-12-20T05:00:00.0000000Z";
    internal const string VectorTimeout = "120";
    internal const string VectorRequest = "{\"dn\":null,\"class\":\"person\",\"name\":\"Test Person\"}";
    internal const string VectorRequestSha = "d7b69b95f9a16c24408004b580b11ee1af0114392b63ffda0cc490a188e52af4";
    internal const string VectorPassword = "vector-only-pässword 1";
    internal const string VectorEpk = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEkieErwDGt4g+oO11RrJQpNWPhfE6vBY/3XE8ybTh+8a2lOL2G4FRBplqVjXFCxJ1JVvc7wawoWK2+VGPT/u5UA==";
    internal const string VectorNonce = "WML4HBjDqp8CqDS9";
    internal const string VectorCiphertext = "UPf3NmBJ2nwheY/xQmJNXQ9L9Det9W4=";
    internal const string VectorTag = "i4GmZmIC02ef2LBWi4OjAg==";
    internal const string VectorEpkSha = "0a48761af8e0b789669b22985a357688a4b2ee324cea7b24c2897f26cd5ae8e1";
    internal const string VectorSealId = "6429ba06afee20e625499a5ba381b54c1484dc6e8ee5ddf625917bd5d59add63";
    // ── END FIXED VECTOR ────────────────────────────────────────────────────────────────────────────────────────

    // RUN-AS-REPLAY-01: what Payload() sends as its time limit and request, and what SealFor binds a sealed value to.
    private const string TimeoutText = "60";
    private const string RequestText = "{\"dn\":\"CN=John Smith,OU=Staff,DC=lab,DC=local\",\"class\":\"user\",\"name\":\"John Smith\"}";
    private static readonly string RequestSha = ScriptRunAsSealing.RequestSha256(RequestText);

    /// <summary>A notAfterUtc an hour from now, so the executor's "still waiting" check passes.</summary>
    private static readonly string Later = DateTime.UtcNow.AddHours(1).ToString("O", System.Globalization.CultureInfo.InvariantCulture);

    private static ECDiffieHellman NewKey() => ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);

    private static ScriptRunAs SealFor(ECDiffieHellman key, string username = VectorUser, string? sha = null, string function = Function, string secret = Secret,
        string? notAfter = null) =>
        ScriptRunAsSealing.Seal(key.PublicKey.ExportSubjectPublicKeyInfo(), username, sha ?? Sha(Body), function, notAfter ?? Later, TimeoutText, RequestSha, secret);

    /// <summary>A key on another 256-bit curve, or null where this platform has none (the caller says why it skipped).</summary>
    private static ECDiffieHellman? OtherCurve256Key()
    {
        foreach (var curve in new[] { ECCurve.NamedCurves.brainpoolP256r1, ECCurve.CreateFromFriendlyName("secP256k1") })
        {
            try
            {
                var key = ECDiffieHellman.Create(curve);
                if (key.KeySize == 256) return key;
                key.Dispose();
            }
            catch (Exception ex) when (ex is PlatformNotSupportedException or CryptographicException or ArgumentException)
            {
                // not offered here; try the next
            }
        }
        return null;
    }

    private static string Sha(string body) => ScriptRunRequest.Sha256Hex(body).ToLowerInvariant();

    // ── 1. Seal and open ────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void A_sealed_password_opens_with_this_key_for_this_account_script_and_function_and_for_nothing_else()
    {
        using var key = NewKey();
        var sealedValue = SealFor(key);

        Assert.Equal(Secret, new string(ScriptRunAsSealing.Open(key, sealedValue, Sha(Body), Function, Later, TimeoutText, RequestSha)!));

        using var other = NewKey();
        Assert.Null(ScriptRunAsSealing.Open(other, sealedValue, Sha(Body), Function, Later, TimeoutText, RequestSha));
        Assert.Null(ScriptRunAsSealing.Open(key, sealedValue with { Username = "LAB\\administrator" }, Sha(Body), Function, Later, TimeoutText, RequestSha));
        Assert.Null(ScriptRunAsSealing.Open(key, sealedValue, Sha(Body + " "), Function, Later, TimeoutText, RequestSha));
        Assert.Null(ScriptRunAsSealing.Open(key, sealedValue, Sha(Body), "Remove-Everything", Later, TimeoutText, RequestSha));
        Assert.Null(ScriptRunAsSealing.Open(key, sealedValue with { Ciphertext = Flip(sealedValue.Ciphertext) }, Sha(Body), Function, Later, TimeoutText, RequestSha));
        Assert.Null(ScriptRunAsSealing.Open(key, sealedValue with { Tag = Flip(sealedValue.Tag) }, Sha(Body), Function, Later, TimeoutText, RequestSha));
        Assert.Null(ScriptRunAsSealing.Open(key, sealedValue with { Nonce = "not base64!" }, Sha(Body), Function, Later, TimeoutText, RequestSha));
        Assert.Null(ScriptRunAsSealing.Open(key, sealedValue with { Epk = Convert.ToBase64String(new byte[10]) }, Sha(Body), Function, Later, TimeoutText, RequestSha));
    }

    [Fact]
    public void A_sealed_password_is_bound_to_the_notAfter_string_character_for_character()
    {
        using var key = NewKey();
        var sealedValue = SealFor(key, notAfter: VectorNotAfter);

        Assert.Equal(Secret, new string(ScriptRunAsSealing.Open(key, sealedValue, Sha(Body), Function, VectorNotAfter, TimeoutText, RequestSha)!));
        // Another moment does not open it.
        Assert.Null(ScriptRunAsSealing.Open(key, sealedValue, Sha(Body), Function, "2026-12-21T05:00:00.0000000Z", TimeoutText, RequestSha));
        // Nor does the SAME moment written another way: the binding is the string as it arrived, never a reparsed time.
        Assert.Null(ScriptRunAsSealing.Open(key, sealedValue, Sha(Body), Function, "2026-12-20T05:00:00Z", TimeoutText, RequestSha));
        Assert.Null(ScriptRunAsSealing.Open(key, sealedValue, Sha(Body), Function, "2026-12-20T05:00:00.0000000+00:00", TimeoutText, RequestSha));
        Assert.Null(ScriptRunAsSealing.Open(key, sealedValue, Sha(Body), Function, "", TimeoutText, RequestSha));

        // The associated data is exactly seven lines in the contract's order (v2, RUN-AS-REPLAY-01).
        Assert.Equal("LAB\\svc\nabcdef\nSet-Example\n" + VectorNotAfter + "\n60\nabc123\nfeed",
            Encoding.UTF8.GetString(ScriptRunAsSealing.AssociatedData("LAB\\svc", " ABCDEF ", "Set-Example", VectorNotAfter, "60", " ABC123 ", "feed")));
    }

    [Fact]
    public void The_fixed_vector_IdentityCenter_sealed_opens_here()
    {
        using var key = ECDiffieHellman.Create();
        key.ImportPkcs8PrivateKey(Convert.FromBase64String(VectorPkcs8), out _);
        Assert.Equal(VectorKeyId, ScriptRunAsSealing.KeyId(key.PublicKey.ExportSubjectPublicKeyInfo()));

        var vector = new ScriptRunAs(VectorUser, VectorKeyId, VectorEpk, VectorNonce, VectorCiphertext, VectorTag);
        Assert.Equal(VectorRequestSha, ScriptRunAsSealing.RequestSha256(VectorRequest));
        Assert.Equal(VectorPassword, new string(ScriptRunAsSealing.Open(key, vector, VectorSha, VectorFunction, VectorNotAfter, VectorTimeout, VectorRequestSha)!));
        // The hash may arrive in either case: both sides bind its lower-case form.
        Assert.Equal(VectorPassword, new string(ScriptRunAsSealing.Open(key, vector, VectorSha.ToUpperInvariant(), VectorFunction, VectorNotAfter, VectorTimeout, VectorRequestSha)!));
        Assert.Null(ScriptRunAsSealing.Open(key, vector, VectorSha, VectorFunction, "2026-12-20T05:00:00Z", VectorTimeout, VectorRequestSha));
        // RUN-AS-REPLAY-01: another time limit, or another request, does not open it; its one-time name is fixed.
        Assert.Null(ScriptRunAsSealing.Open(key, vector, VectorSha, VectorFunction, VectorNotAfter, "3600", VectorRequestSha));
        Assert.Null(ScriptRunAsSealing.Open(key, vector, VectorSha, VectorFunction, VectorNotAfter, VectorTimeout,
            ScriptRunAsSealing.RequestSha256(VectorRequest.Replace("Test Person", "Someone Else"))));
        Assert.Equal(VectorSealId, ScriptRunAsSealing.SealId(vector));
        Assert.Equal(VectorEpkSha, ScriptRunAsSealing.KeySha256(Convert.FromBase64String(VectorEpk)));
        Assert.Equal("IdentityCenter script run-as v2", ScriptRunAsSealing.Info);
    }

    // ── The curve: P-256 by name, not any 256-bit key ───────────────────────────────────────────────────────────

    [Fact]
    public void A_key_on_another_256_bit_curve_is_refused_as_recipient_and_as_sender()
    {
        using var other = OtherCurve256Key();
        if (other is null)
        {
            _output.WriteLine("SKIPPED: this platform offers neither brainpoolP256r1 nor secp256k1, so there is no such key to try.");
            return;
        }
        _output.WriteLine("Tried with curve " + other.ExportParameters(false).Curve.Oid.FriendlyName + " (" + other.ExportParameters(false).Curve.Oid.Value + ").");
        Assert.Equal(256, other.KeySize);   // the old KeySize check would have taken it
        Assert.False(EcdhSealing.IsNistP256(other));
        using (var p256 = NewKey()) Assert.True(EcdhSealing.IsNistP256(p256));

        // As the recipient (the script key IdentityCenter would seal to): refused before anything is sealed.
        Assert.Throws<CryptographicException>(() =>
            ScriptRunAsSealing.Seal(other.PublicKey.ExportSubjectPublicKeyInfo(), VectorUser, Sha(Body), Function, Later, TimeoutText, RequestSha, Secret));

        // As the sender's one-time key in a sealed value: does not open.
        using var key = NewKey();
        var sealedValue = SealFor(key);
        var forged = sealedValue with { Epk = Convert.ToBase64String(other.PublicKey.ExportSubjectPublicKeyInfo()) };
        Assert.Null(ScriptRunAsSealing.Open(key, forged, Sha(Body), Function, Later, TimeoutText, RequestSha));
        Assert.False(EcdhSealing.TryOpen(key, other.PublicKey.ExportSubjectPublicKeyInfo(), new byte[12], new byte[4], new byte[16],
            Encoding.UTF8.GetBytes(ScriptRunAsSealing.Info), ReadOnlySpan<byte>.Empty, out var opened));
        Assert.Empty(opened);
    }

    [Fact]
    public async Task A_stored_key_pair_on_another_256_bit_curve_is_not_used_and_a_P256_pair_replaces_it()
    {
        using var other = OtherCurve256Key();
        if (other is null)
        {
            _output.WriteLine("SKIPPED: this platform offers neither brainpoolP256r1 nor secp256k1, so no such pair can be stored.");
            return;
        }
        _output.WriteLine("Tried with curve " + other.ExportParameters(false).Curve.Oid.FriendlyName + ".");
        var protector = Protector();
        // The store's own purpose string (ScriptRunKeyStore.Purpose): the value opens, and only its curve is wrong.
        string? stored = await protector.ProtectAsync(Convert.ToBase64String(other.ExportPkcs8PrivateKey()), "Scripts.KeyPair/v1");
        var otherId = ScriptRunAsSealing.KeyId(other.PublicKey.ExportSubjectPublicKeyInfo());
        var writes = 0;
        var store = new ScriptRunKeyStore(() => Task.FromResult<string?>(stored), s => { stored = s; writes++; return Task.CompletedTask; },
            protector, NullLogger<ScriptRunKeyStore>.Instance);

        using var pair = await store.GetOrCreateAsync();

        Assert.NotEqual(otherId, pair.Id);
        Assert.True(EcdhSealing.IsNistP256(pair.Key));
        Assert.Equal(1, writes);
    }

    private static string Flip(string base64)
    {
        var bytes = Convert.FromBase64String(base64);
        bytes[0] ^= 1;
        return Convert.ToBase64String(bytes);
    }

    // ── 2. The key pair at rest ─────────────────────────────────────────────────────────────────────────────────

    private static CredentialProtector Protector(byte fill = 7)
    {
        var db = new DatabaseConfig { ConnectionString = "Server=(local);Database=__none__;Trusted_Connection=False;" };
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Sync:CredentialKey"] = Convert.ToBase64String(Enumerable.Repeat(fill, 32).ToArray()) })
            .Build();
        return new CredentialProtector(config, new ConnectionCredentialRepository(db), new CredentialKeyringRepository(db));
    }

    [Fact]
    public async Task The_key_pair_is_made_once_kept_protected_and_read_back_as_the_same_key()
    {
        string? stored = null;
        var writes = 0;
        var store = new ScriptRunKeyStore(() => Task.FromResult(stored), s => { stored = s; writes++; return Task.CompletedTask; },
            Protector(), NullLogger<ScriptRunKeyStore>.Instance);

        string firstId, firstPkcs8;
        using (var first = await store.GetOrCreateAsync())
        {
            firstId = first.Id;
            firstPkcs8 = Convert.ToBase64String(first.Key.ExportPkcs8PrivateKey());
        }
        using (var second = await store.GetOrCreateAsync())
            Assert.Equal(firstId, second.Id);

        Assert.Equal(1, writes);
        Assert.Equal(32, firstId.Length);
        Assert.StartsWith("p1:", stored);
        Assert.DoesNotContain(firstPkcs8, stored!);
        Assert.DoesNotContain(firstPkcs8[..40], stored!);

        // Under another installation key the stored value does not open, and a new pair (another id) replaces it.
        var other = new ScriptRunKeyStore(() => Task.FromResult(stored), s => { stored = s; writes++; return Task.CompletedTask; },
            Protector(fill: 9), NullLogger<ScriptRunKeyStore>.Instance);
        using var replaced = await other.GetOrCreateAsync();
        Assert.NotEqual(firstId, replaced.Id);
        Assert.Equal(2, writes);
    }

    [Fact]
    public void The_heartbeat_carries_the_public_key_only_when_handed_one()
    {
        using var key = NewKey();
        using var pair = new ScriptRunKeyPair(key);
        var with = IcHeartbeatBody.Build("1.0", new[] { "Scripts" }, "lab", "HOST", Array.Empty<IcHeartbeatBody.ConnectedSystem>(), new ScriptRunKeyAnnouncement(pair.Id, pair.Spki));
        using (var doc = JsonDocument.Parse(with))
        {
            var announced = doc.RootElement.GetProperty("scriptKey");
            Assert.Equal(pair.Id, announced.GetProperty("id").GetString());
            Assert.Equal(pair.Spki, announced.GetProperty("spki").GetString());
            // The announced bytes are the public key: they import as one and match the id.
            using var imported = ECDiffieHellman.Create();
            imported.ImportSubjectPublicKeyInfo(Convert.FromBase64String(pair.Spki), out _);
            Assert.Equal(pair.Id, ScriptRunAsSealing.KeyId(Convert.FromBase64String(pair.Spki)));
        }
        Assert.DoesNotContain(Convert.ToBase64String(key.ExportPkcs8PrivateKey()), with);

        var without = IcHeartbeatBody.Build("1.0", Array.Empty<string>(), "lab", "HOST", Array.Empty<IcHeartbeatBody.ConnectedSystem>());
        using var none = JsonDocument.Parse(without);
        Assert.Equal(JsonValueKind.Null, none.RootElement.GetProperty("scriptKey").ValueKind);

        // The poller announces the key only with the Scripts capability.
        var poller = Source("src/Conduit.Web/Services/IcAgentCommandPollerService.cs");
        Assert.Contains("var scriptKey = scriptsOn ? await ScriptKeyAsync() : null;", poller);
    }

    // ── 3 and 4. The executor ───────────────────────────────────────────────────────────────────────────────────

    private sealed class On : IScriptRunSwitch { public Task<bool> IsEnabledAsync() => Task.FromResult(true); }
    private sealed class Closed : IOpenAccessReading { public bool IsEnabled => false; }

    private sealed class FixedKey : IScriptRunKey
    {
        private readonly byte[] _pkcs8;
        public FixedKey(ECDiffieHellman key) => _pkcs8 = key.ExportPkcs8PrivateKey();
        public Task<ScriptRunKeyPair> GetOrCreateAsync()
        {
            var key = ECDiffieHellman.Create();
            key.ImportPkcs8PrivateKey(_pkcs8, out _);
            return Task.FromResult(new ScriptRunKeyPair(key));
        }
    }

    /// <summary>Records what it was asked; never keeps the password, only its hash.</summary>
    private sealed class FakeRunner : IScriptProcessRunner
    {
        public int ServiceRuns { get; private set; }
        public int AccountRuns { get; private set; }
        public string? Username { get; private set; }
        public string? SecretHash { get; private set; }
        public string ReportedAccount { get; init; } = "LAB\\svc-scripts";

        public Task<PowerShellProcessResult> RunAsync(string standardInput, TimeSpan timeout, CancellationToken ct)
        {
            ServiceRuns++;
            return Task.FromResult(Ok(null));
        }

        public Task<PowerShellProcessResult> RunAsAsync(PowerShellAccount account, string standardInput, TimeSpan timeout, CancellationToken ct)
        {
            AccountRuns++;
            Username = account.Username;
            SecretHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(account.Secret.ToArray())));
            Assert.DoesNotContain(account.Secret.ToString(), Encoding.UTF8.GetString(Convert.FromBase64String(standardInput)));
            return Task.FromResult(Ok(ReportedAccount));
        }

        private static PowerShellProcessResult Ok(string? ranAs) => new(true, null, false, 0,
            ScriptRunBootstrap.ResultMarker + Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"success\":true,\"changes\":[],\"log\":[],\"output\":\"\"}")) + "\n", "", ranAs);
    }

    private sealed class ListLogger : ILogger<ScriptRunExecutor>
    {
        public readonly List<string> Lines = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception) + exception);
    }

    /// <param name="notAfter">The notAfterUtc string; <see cref="Later"/> when not given. <paramref name="omitNotAfter"/> leaves the property out.</param>
    /// <param name="request">The request object's text, placed as it is (as IdentityCenter places it); <see cref="RequestText"/> when not given.</param>
    /// <param name="form">The runAs "v"; null leaves it out.</param>
    private static string Payload(ScriptRunAs? runAs, string? notAfter = null, bool omitNotAfter = false, string? request = null, int? form = ScriptRunAsSealing.Version,
        int timeoutSeconds = 60)
    {
        var payload = new Dictionary<string, object?>
        {
            ["runAs"] = runAs is null ? null : form is null
                ? new Dictionary<string, object?> { ["username"] = runAs.Username, ["keyId"] = runAs.KeyId, ["epk"] = runAs.Epk, ["nonce"] = runAs.Nonce, ["ciphertext"] = runAs.Ciphertext, ["tag"] = runAs.Tag }
                : new Dictionary<string, object?> { ["v"] = form, ["username"] = runAs.Username, ["keyId"] = runAs.KeyId, ["epk"] = runAs.Epk, ["nonce"] = runAs.Nonce, ["ciphertext"] = runAs.Ciphertext, ["tag"] = runAs.Tag },
            ["script"] = new Dictionary<string, object?> { ["id"] = Guid.NewGuid(), ["name"] = "Example", ["version"] = 1, ["sha256"] = Sha(Body), ["body"] = Body },
            ["function"] = Function,
            ["timeoutSeconds"] = timeoutSeconds,
        };
        if (!omitNotAfter) payload["notAfterUtc"] = notAfter ?? Later;
        var outer = JsonSerializer.Serialize(payload);
        return string.Concat(outer.AsSpan(0, outer.Length - 1), ",\"request\":", request ?? RequestText, "}");
    }

    /// <summary>The ledger in memory: what a job server's ScriptRunAsUses table does, for the executor tests.</summary>
    private sealed class MemoryLedger : IScriptRunAsLedger
    {
        public readonly HashSet<string> Used = new();
        public bool Fails { get; init; }
        public Task<bool> TryRecordFirstUseAsync(string sealId, Guid commandId, DateTime notAfterUtc)
        {
            if (Fails) throw new InvalidOperationException("the table cannot be written");
            lock (Used) return Task.FromResult(Used.Add(sealId));
        }
    }

    private static ScriptRunExecutor Executor(IScriptProcessRunner runner, IScriptRunKey? key, ILogger<ScriptRunExecutor>? logger = null, IScriptRunAsLedger? ledger = null) =>
        new(new On(), new Closed(), runner, logger ?? NullLogger<ScriptRunExecutor>.Instance, key, ledger ?? new MemoryLedger());

    [Fact]
    public async Task A_step_account_is_opened_and_handed_to_the_runner_and_the_result_names_the_account_the_process_reported()
    {
        using var key = NewKey();
        var runner = new FakeRunner { ReportedAccount = "LAB\\svc-scripts" };
        var logger = new ListLogger();

        var (success, message, resultJson) = await Executor(runner, new FixedKey(key), logger).ExecuteAsync(Guid.NewGuid(), Payload(SealFor(key)), Https, CancellationToken.None);

        Assert.True(success, message);
        Assert.Equal(1, runner.AccountRuns);
        Assert.Equal(0, runner.ServiceRuns);
        Assert.Equal(VectorUser, runner.Username);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Secret))), runner.SecretHash);
        using var result = JsonDocument.Parse(resultJson!);
        Assert.Equal("LAB\\svc-scripts", result.RootElement.GetProperty("ranAs").GetString());
        Assert.DoesNotContain(Secret, resultJson);
        Assert.DoesNotContain(Secret, message);
        Assert.All(logger.Lines, l => Assert.DoesNotContain(Secret, l));

        // The account Windows reports wins over the one the request named.
        var other = new FakeRunner { ReportedAccount = "LAB\\someone-else" };
        var (_, _, otherJson) = await Executor(other, new FixedKey(key)).ExecuteAsync(Guid.NewGuid(), Payload(SealFor(key)), Https, CancellationToken.None);
        using var otherResult = JsonDocument.Parse(otherJson!);
        Assert.Equal("LAB\\someone-else", otherResult.RootElement.GetProperty("ranAs").GetString());
    }

    [Fact]
    public async Task Without_a_step_account_the_service_account_runs_it_as_before()
    {
        var runner = new FakeRunner();
        var (success, _, _) = await Executor(runner, null).ExecuteAsync(Guid.NewGuid(), Payload(null), Https, CancellationToken.None);
        Assert.True(success);
        Assert.Equal(1, runner.ServiceRuns);
        Assert.Equal(0, runner.AccountRuns);
    }

    [Fact]
    public async Task A_step_account_that_does_not_open_here_is_refused_by_its_own_sentence_and_nothing_runs()
    {
        using var key = NewKey();
        using var otherKey = NewKey();
        var cases = new (ScriptRunAs RunAs, IScriptRunKey? Key, string Expected)[]
        {
            (SealFor(otherKey), new FixedKey(key), ScriptRunExecutor.RunAsDifferentKey),
            (SealFor(key) with { Ciphertext = Flip(SealFor(key).Ciphertext) }, new FixedKey(key), ScriptRunExecutor.RunAsNotOpened),
            (SealFor(key, sha: Sha("another script")), new FixedKey(key), ScriptRunExecutor.RunAsNotOpened),
            (SealFor(key, function: "Remove-Everything"), new FixedKey(key), ScriptRunExecutor.RunAsNotOpened),
            (SealFor(key), null, ScriptRunExecutor.RunAsDifferentKey),
        };
        foreach (var (runAs, keySource, expected) in cases)
        {
            var runner = new FakeRunner();
            var (success, message, resultJson) = await Executor(runner, keySource).ExecuteAsync(Guid.NewGuid(), Payload(runAs), Https, CancellationToken.None);
            Assert.False(success);
            Assert.Equal(expected, message);
            Assert.Equal(0, runner.AccountRuns + runner.ServiceRuns);
            Assert.DoesNotContain(Secret, resultJson);
        }
    }

    [Fact]
    public async Task A_step_account_without_a_notAfter_string_is_unreadable_and_nothing_runs()
    {
        using var key = NewKey();
        foreach (var payload in new[]
                 {
                     Payload(SealFor(key), omitNotAfter: true),
                     Payload(SealFor(key)).Replace("\"notAfterUtc\":\"" + Later + "\"", "\"notAfterUtc\":null"),
                     Payload(SealFor(key)).Replace("\"notAfterUtc\":\"" + Later + "\"", "\"notAfterUtc\":1893456000"),
                 })
        {
            Assert.DoesNotContain("\"notAfterUtc\":\"", payload);
            var runner = new FakeRunner();
            var (success, message, resultJson) = await Executor(runner, new FixedKey(key)).ExecuteAsync(Guid.NewGuid(), payload, Https, CancellationToken.None);
            Assert.False(success);
            Assert.Equal(ScriptRunRequest.Unreadable, message);
            Assert.Equal(0, runner.AccountRuns + runner.ServiceRuns);
            Assert.DoesNotContain(Secret, resultJson ?? "");
        }

        // Positive control: without runAs the same missing notAfter is still a readable request.
        var (request, refusal) = ScriptRunRequest.Parse(Payload(null, omitNotAfter: true));
        Assert.Null(refusal);
        Assert.Null(request!.NotAfterUtcText);
    }

    [Fact]
    public async Task A_step_account_sealed_for_another_notAfter_string_does_not_open_and_nothing_runs()
    {
        using var key = NewKey();
        var later = DateTime.UtcNow.AddHours(2);
        var sealedFor = later.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        var sealedValue = SealFor(key, notAfter: sealedFor);

        // Control: the string it was sealed with opens, and the request carries that string unchanged.
        var control = new FakeRunner();
        var (ok, okMessage, _) = await Executor(control, new FixedKey(key)).ExecuteAsync(Guid.NewGuid(), Payload(sealedValue, sealedFor), Https, CancellationToken.None);
        Assert.True(ok, okMessage);
        Assert.Equal(1, control.AccountRuns);
        Assert.Equal(sealedFor, ScriptRunRequest.Parse(Payload(sealedValue, sealedFor)).Request!.NotAfterUtcText);

        foreach (var arrived in new[]
                 {
                     later.AddHours(1).ToString("O", System.Globalization.CultureInfo.InvariantCulture),   // another moment
                     later.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", System.Globalization.CultureInfo.InvariantCulture)
                         .Replace("Z", "+00:00"),                                                          // the same moment, written otherwise
                 })
        {
            var runner = new FakeRunner();
            var (success, message, _) = await Executor(runner, new FixedKey(key)).ExecuteAsync(Guid.NewGuid(), Payload(sealedValue, arrived), Https, CancellationToken.None);
            Assert.False(success);
            Assert.Equal(ScriptRunExecutor.RunAsNotOpened, message);
            Assert.Equal(0, runner.AccountRuns + runner.ServiceRuns);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("line\nbreak")]
    public async Task An_unusable_account_name_makes_the_command_unreadable_and_nothing_runs(string username)
    {
        using var key = NewKey();
        var runner = new FakeRunner();
        var (success, message, _) = await Executor(runner, new FixedKey(key)).ExecuteAsync(Guid.NewGuid(), Payload(SealFor(key) with { Username = username }), Https, CancellationToken.None);
        Assert.False(success);
        Assert.Equal(0, runner.AccountRuns + runner.ServiceRuns);
        Assert.DoesNotContain(Secret, message);
        Assert.False(ScriptRunRequest.IsUsableUsername(username));
        Assert.False(ScriptRunRequest.IsUsableUsername(new string('a', 257)));
    }

    // ── 5. RUN-AS-REPLAY-01: opened once, for this request and time limit only ───────────────────────────────────

    [Fact]
    public async Task A_sealed_account_is_opened_once_and_a_replay_or_a_copy_into_another_command_is_refused()
    {
        using var key = NewKey();
        var ledger = new MemoryLedger();
        var payload = Payload(SealFor(key));

        var first = new FakeRunner();
        var (ok, okMessage, _) = await Executor(first, new FixedKey(key), ledger: ledger).ExecuteAsync(Guid.NewGuid(), payload, Https, CancellationToken.None);
        Assert.True(ok, okMessage);
        Assert.Equal(1, first.AccountRuns);
        Assert.Single(ledger.Used);

        var logger = new ListLogger();
        foreach (var commandId in new[] { Guid.NewGuid(), Guid.NewGuid() })   // a copy into a new command, and another
        {
            var runner = new FakeRunner();
            var (success, message, resultJson) = await Executor(runner, new FixedKey(key), logger, ledger).ExecuteAsync(commandId, payload, Https, CancellationToken.None);
            Assert.False(success);
            Assert.Equal(ScriptRunExecutor.RunAsAlreadyUsed, message);
            Assert.Equal(0, runner.AccountRuns + runner.ServiceRuns);
            Assert.DoesNotContain(Secret, resultJson ?? "");
        }
        Assert.All(logger.Lines, l => Assert.DoesNotContain(Secret, l));

        // The one-time name is the key's BYTES: the same key written with spaces in its base64 is the same sealed value.
        var sealedValue = SealFor(key);
        var respaced = sealedValue with { Epk = string.Join(" ", sealedValue.Epk.Chunk(8).Select(c => new string(c))) };
        Assert.Equal(ScriptRunAsSealing.SealId(sealedValue), ScriptRunAsSealing.SealId(respaced));
        var spaced = new MemoryLedger();
        Assert.True((await Executor(new FakeRunner(), new FixedKey(key), ledger: spaced).ExecuteAsync(Guid.NewGuid(), Payload(sealedValue), Https, CancellationToken.None)).Success);
        var again = new FakeRunner();
        var (respacedOk, respacedMessage, _) = await Executor(again, new FixedKey(key), ledger: spaced).ExecuteAsync(Guid.NewGuid(), Payload(respaced), Https, CancellationToken.None);
        Assert.False(respacedOk);
        Assert.Equal(ScriptRunExecutor.RunAsAlreadyUsed, respacedMessage);
        Assert.Equal(0, again.AccountRuns);
    }

    [Fact]
    public async Task A_sealed_account_moved_to_another_target_values_or_time_limit_does_not_open_and_does_not_use_up_the_real_one()
    {
        using var key = NewKey();
        var ledger = new MemoryLedger();
        var sealedValue = SealFor(key);
        foreach (var payload in new[]
                 {
                     Payload(sealedValue, request: RequestText.Replace("John Smith,OU=Staff", "Administrator,CN=Users")),   // another target
                     Payload(sealedValue, request: RequestText.Replace("}", ",\"requested\":{\"memberOf\":\"Domain Admins\"}}")),   // other values
                     Payload(sealedValue, request: RequestText.Replace("{", "{ ")),   // the same request written otherwise: the text is bound
                     Payload(sealedValue, timeoutSeconds: 3600),   // another time limit
                 })
        {
            var runner = new FakeRunner();
            var (success, message, _) = await Executor(runner, new FixedKey(key), ledger: ledger).ExecuteAsync(Guid.NewGuid(), payload, Https, CancellationToken.None);
            Assert.False(success);
            Assert.Equal(ScriptRunExecutor.RunAsNotOpened, message);
            Assert.Equal(0, runner.AccountRuns + runner.ServiceRuns);
        }
        Assert.Empty(ledger.Used);   // a value that did not open used nothing up

        var real = new FakeRunner();
        var (ok, okMessage, _) = await Executor(real, new FixedKey(key), ledger: ledger).ExecuteAsync(Guid.NewGuid(), Payload(sealedValue), Https, CancellationToken.None);
        Assert.True(ok, okMessage);
        Assert.Equal(1, real.AccountRuns);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    [InlineData(3)]
    public async Task A_sealed_account_in_another_form_is_refused_before_anything_is_opened(int? form)
    {
        using var key = NewKey();
        var runner = new FakeRunner();
        var ledger = new MemoryLedger();
        var (success, message, _) = await Executor(runner, new FixedKey(key), ledger: ledger).ExecuteAsync(Guid.NewGuid(), Payload(SealFor(key), form: form), Https, CancellationToken.None);
        Assert.False(success);
        Assert.Equal(ScriptRunRequest.RunAsOldForm, message);
        Assert.Equal(0, runner.AccountRuns + runner.ServiceRuns);
        Assert.Empty(ledger.Used);

        // Without a step account the form is not asked for: the service account runs as before.
        Assert.Null(ScriptRunRequest.Parse(Payload(null, form: form)).Refusal);
    }

    [Fact]
    public async Task Without_a_ledger_or_with_one_that_cannot_be_written_a_step_account_is_refused_and_nothing_runs()
    {
        using var key = NewKey();
        foreach (var executor in new Func<FakeRunner, ScriptRunExecutor>[]
                 {
                     r => new ScriptRunExecutor(new On(), new Closed(), r, NullLogger<ScriptRunExecutor>.Instance, new FixedKey(key)),
                     r => Executor(r, new FixedKey(key), ledger: new MemoryLedger { Fails = true }),
                 })
        {
            var runner = new FakeRunner();
            var (success, message, _) = await executor(runner).ExecuteAsync(Guid.NewGuid(), Payload(SealFor(key)), Https, CancellationToken.None);
            Assert.False(success);
            Assert.Equal(ScriptRunExecutor.RunAsNotOpened, message);
            Assert.Equal(0, runner.AccountRuns + runner.ServiceRuns);
        }

        // The service account needs no ledger.
        var plain = new FakeRunner();
        Assert.True((await new ScriptRunExecutor(new On(), new Closed(), plain, NullLogger<ScriptRunExecutor>.Instance).ExecuteAsync(Guid.NewGuid(), Payload(null), Https, CancellationToken.None)).Success);
        Assert.Equal(1, plain.ServiceRuns);
    }

    /// <summary>The same P-256 point with the other Y (p - Y): ECDH gives it the same shared X coordinate.</summary>
    private static string MirroredEpk(string epkBase64)
    {
        using var original = ECDiffieHellman.Create();
        original.ImportSubjectPublicKeyInfo(Convert.FromBase64String(epkBase64), out _);
        var q = original.ExportParameters(false).Q;
        var prime = System.Numerics.BigInteger.Parse("0FFFFFFFF00000001000000000000000000000000FFFFFFFFFFFFFFFFFFFFFFFF", System.Globalization.NumberStyles.HexNumber);
        var y = prime - new System.Numerics.BigInteger(q.Y, isUnsigned: true, isBigEndian: true);
        var yBytes = y.ToByteArray(isUnsigned: true, isBigEndian: true);
        var padded = new byte[32];
        yBytes.CopyTo(padded, 32 - yBytes.Length);
        using var mirrored = ECDiffieHellman.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = q.X, Y = padded } });
        return Convert.ToBase64String(mirrored.ExportSubjectPublicKeyInfo());
    }

    [Fact]
    public async Task The_mirrored_one_time_key_opens_nothing_and_cannot_buy_a_second_run()
    {
        using var key = NewKey();
        var sealedValue = SealFor(key);
        var mirrored = sealedValue with { Epk = MirroredEpk(sealedValue.Epk) };
        Assert.NotEqual(sealedValue.Epk, mirrored.Epk);

        // The premise, observed on this platform: without the key's bytes in the associated data, the twin opens.
        var info = Encoding.UTF8.GetBytes(ScriptRunAsSealing.Info);
        var bare = EcdhSealing.Seal(key.PublicKey, Encoding.UTF8.GetBytes(Secret), info, "fixed"u8);
        Assert.True(EcdhSealing.TryOpen(key, Convert.FromBase64String(MirroredEpk(Convert.ToBase64String(bare.EphemeralSpki))), bare.Nonce, bare.Ciphertext, bare.Tag,
            info, "fixed"u8, out var twin));
        Assert.Equal(Secret, Encoding.UTF8.GetString(twin));

        // With them bound, the twin does not open; and it carries the same one-time name as the real one.
        Assert.Null(ScriptRunAsSealing.Open(key, mirrored, Sha(Body), Function, Later, TimeoutText, RequestSha));
        Assert.Equal(ScriptRunAsSealing.SealId(sealedValue), ScriptRunAsSealing.SealId(mirrored));

        var ledger = new MemoryLedger();
        Assert.True((await Executor(new FakeRunner(), new FixedKey(key), ledger: ledger).ExecuteAsync(Guid.NewGuid(), Payload(sealedValue), Https, CancellationToken.None)).Success);
        var runner = new FakeRunner();
        var (success, message, _) = await Executor(runner, new FixedKey(key), ledger: ledger).ExecuteAsync(Guid.NewGuid(), Payload(mirrored), Https, CancellationToken.None);
        Assert.False(success);
        Assert.Equal(ScriptRunExecutor.RunAsNotOpened, message);
        Assert.Equal(0, runner.AccountRuns + runner.ServiceRuns);
    }

    [Theory]
    [InlineData("request")]
    [InlineData("Request")]
    [InlineData("FUNCTION")]
    public void A_payload_that_gives_a_name_twice_in_any_casing_is_not_read(string repeated)
    {
        using var key = NewKey();
        var payload = Payload(SealFor(key));
        var doubled = string.Concat(payload[..^1], ",\"", repeated, "\":", repeated == "FUNCTION" ? "\"Remove-Everything\"" : "{\"dn\":\"CN=Administrator\"}", "}");
        Assert.Equal(ScriptRunRequest.Unreadable, ScriptRunRequest.Parse(doubled).Refusal);

        var script = payload.Replace("\"name\":\"Example\"", "\"name\":\"Example\",\"BODY\":\"Remove-Item C:\\\\ -Recurse\"");
        Assert.NotEqual(payload, script);
        Assert.Equal(ScriptRunRequest.Unreadable, ScriptRunRequest.Parse(script).Refusal);

        var runAs = payload.Replace("\"v\":2,", "\"v\":2,\"Username\":\"LAB\\\\administrator\",");
        Assert.NotEqual(payload, runAs);
        Assert.Equal(ScriptRunRequest.Unreadable, ScriptRunRequest.Parse(runAs).Refusal);

        Assert.Null(ScriptRunRequest.Parse(payload).Refusal);   // control
    }

    [Fact]
    public void The_ledger_is_one_locked_statement_over_a_table_keyed_by_the_sealed_value_and_the_job_server_uses_it()
    {
        var repository = Source("src/Conduit.DataAccess/Repositories/ScriptRunAsUseRepository.cs");
        Assert.Contains("WHERE NOT EXISTS (SELECT 1 FROM [dbo].[ScriptRunAsUses] WITH (UPDLOCK, HOLDLOCK) WHERE [SealId] = @SealId);", repository);
        Assert.Contains("catch (SqlException ex) when (ex.Number is 2627 or 2601)", repository);

        var migrator = new Conduit.DataAccess.DatabaseMigrator("Server=offline;Database=offline;", NullLogger<Conduit.DataAccess.DatabaseMigrator>.Instance);
        var m40 = Assert.Single(migrator.GetRequiredMigrations(new Conduit.DataAccess.SchemaAnalysisResult { CurrentVersion = 39 }), m => m.Version == 40);
        Assert.Equal(40, m40.Version);
        Assert.Contains("CONSTRAINT [PK_ScriptRunAsUses] PRIMARY KEY CLUSTERED ([SealId])", m40.SqlScript);
        Assert.Contains("IF OBJECT_ID('dbo.ScriptRunAsUses','U') IS NULL", m40.SqlScript);

        var program = Source("src/Conduit.Web/Program.cs");
        Assert.Contains("sp.GetRequiredService<Conduit.Web.Services.IScriptRunAsLedger>()));", program);
    }

    // ── 6. A real Windows sign-in that fails ────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_made_up_account_is_not_signed_in_and_the_sentence_says_so_without_the_password()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var key = NewKey();
        var logger = new ListLogger();
        var account = "nobody-" + Guid.NewGuid().ToString("N")[..12];
        var executor = new ScriptRunExecutor(new On(), new Closed(), new PowerShellScriptProcessRunner(), logger, new FixedKey(key), new MemoryLedger());

        var (success, message, resultJson) = await executor.ExecuteAsync(Guid.NewGuid(), Payload(SealFor(key, username: account)), Https, CancellationToken.None);

        Assert.False(success);
        Assert.StartsWith($"The account {account} could not be signed in on this job server: ", message);
        Assert.EndsWith(".", message);
        Assert.DoesNotContain(Secret, message);
        Assert.DoesNotContain(Secret, resultJson);
        Assert.All(logger.Lines, l => Assert.DoesNotContain(Secret, l));
    }

    // ── 7. Source pins ──────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void The_password_never_reaches_a_command_line_a_log_or_an_exception()
    {
        var process = Source("src/Conduit.Web/Services/PowerShellProcess.cs");
        var windows = Source("src/Conduit.Web/Services/WindowsAccountProcess.cs");
        var run = Source("src/Conduit.Web/Services/ScriptRun.cs");

        // The command line of a run as an account is the same file and arguments the service-account start builds.
        Assert.Contains(".Append('\"').Append(startInfo.FileName).Append(\"\\\" \").Append(startInfo.Arguments);", windows);
        Assert.DoesNotContain("Secret", Between(windows, "var commandLine", "CreateProcessAsUser("));
        // No logger in the process start, and nothing secret in a log call of the executor.
        Assert.DoesNotContain("_logger", windows);
        Assert.DoesNotContain("Log", windows.Replace("LogonUser", "").Replace("Logon32", "").Replace("Logon", "").Replace("Log on as a batch job", ""));
        foreach (var line in run.Split('\n').Where(l => l.Contains("_logger.Log")))
        {
            Assert.DoesNotContain("Secret", line);
            Assert.DoesNotContain("account.", line);
            Assert.DoesNotContain("characters", line);
        }
        // An exception message never carries the secret.
        Assert.DoesNotContain("Exception(account", windows + process);
        Assert.DoesNotContain("Exception($\"", windows);
    }

    // ── Fix 1: the run's processes live in a kill-on-close job ──────────────────────────────────────────────────

    [Fact]
    public async Task Closing_the_job_ends_the_process_and_every_process_it_started_afterwards()
    {
        if (!OperatingSystem.IsWindows()) return;
        // A process of this same account (a run as another account cannot be made here): it waits a moment so it is
        // contained before it starts a child, then starts one, prints the child's id and sleeps.
        const string script =
            "Start-Sleep -Milliseconds 1500; " +
            "$p = New-Object System.Diagnostics.ProcessStartInfo 'ping.exe', '-n 120 127.0.0.1'; " +
            "$p.UseShellExecute = $false; $p.CreateNoWindow = $true; $p.RedirectStandardOutput = $true; " +
            "$c = [System.Diagnostics.Process]::Start($p); [Console]::Out.WriteLine($c.Id); [Console]::Out.Flush(); Start-Sleep -Seconds 120";
        var psi = new ProcessStartInfo(PowerShellProcess.ExecutablePath,
            "-NoProfile -NonInteractive -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script)))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
        };
        using var parent = Process.Start(psi)!;
        Process? child = null;
        try
        {
            using (var job = WindowsAccountProcessStarter.ContainInKillOnCloseJob(parent))
            {
                Assert.NotNull(job);
                var line = await parent.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30));
                child = Process.GetProcessById(int.Parse(line!.Trim(), System.Globalization.CultureInfo.InvariantCulture));
                Assert.False(child.HasExited);
                Assert.False(parent.HasExited);
            }   // the job's only handle closes here

            Assert.True(parent.WaitForExit(10_000), "the contained process still runs after its job closed");
            Assert.True(child.WaitForExit(10_000), "the process it started still runs after the job closed");
        }
        finally
        {
            try { if (!parent.HasExited) parent.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            try { if (child is { HasExited: false }) child.Kill(); } catch (InvalidOperationException) { }
            child?.Dispose();
        }
    }

    [Fact]
    public void Both_starts_contain_the_process_in_a_kill_on_close_job_before_it_can_start_another()
    {
        var windows = Source("src/Conduit.Web/Services/WindowsAccountProcess.cs");

        Assert.Contains("limits.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose;", windows);
        Assert.Contains("private const uint JobObjectLimitKillOnJobClose = 0x2000;", windows);

        // The token start: the job is made, the suspended process assigned, and only then resumed.
        var token = Between(windows, "public static IStartedProcess StartWithToken(", "private static string? AccountOf(");
        var made = token.IndexOf("job = CreateKillOnCloseJob();", StringComparison.Ordinal);
        var created = token.IndexOf("CreateSuspended", StringComparison.Ordinal);
        var assigned = token.IndexOf("AssignProcessToJobObject(job, information.hProcess)", StringComparison.Ordinal);
        var resumed = token.IndexOf("ResumeThread(information.hThread)", StringComparison.Ordinal);
        Assert.True(made >= 0 && made < created && created < assigned && assigned < resumed, "job made, process created suspended, assigned, then resumed");

        // The fallback: a kill-on-close job too; a refused assignment stops the process and says it could not be contained.
        var fallback = Between(windows, "private static AccountProcessStart StartWithSecondarySignIn(", "private static SafeKernelHandle CreateKillOnCloseJob(");
        Assert.Contains("job = CreateKillOnCloseJob();", fallback);
        Assert.Contains("if (!AssignProcessToJobObject(job, process.Handle))", fallback);
        Assert.Contains("return new AccountProcessStart(null, null, NotContained);", Between(fallback, "if (!AssignProcessToJobObject(job, process.Handle))", "var ranAs"));
        Assert.Contains("new JobStartedProcess(process, job, ranAs)", fallback);
        Assert.DoesNotContain("new OwnStartedProcess(", windows);
        Assert.Contains("contained", WindowsAccountProcessStarter.NotContained);

        // Disposal closes the job (ending what is left) and only then lets go of the main process.
        var tokenDispose = Between(windows, "class TokenStartedProcess", "private sealed class ProcessWaitHandle");
        Assert.True(tokenDispose.IndexOf("_job.Dispose();", StringComparison.Ordinal) < tokenDispose.IndexOf("_process.Dispose();", StringComparison.Ordinal));
        Assert.Contains("public void KillTree() => TerminateJobObject(_job, 1);", tokenDispose);
        Assert.Contains("public void KillTree() => TerminateJobObject(_job, 1);", Between(windows, "class JobStartedProcess", "// ── The direct start with a token"));
    }

    // ── Fix 2: a batch sign-in and nothing else ─────────────────────────────────────────────────────────────────

    [Fact]
    public void The_account_is_signed_in_as_a_batch_job_only_and_a_missing_right_says_which_right()
    {
        Assert.Equal("the account is not allowed to sign in as a batch job on this job server (grant it Log on as a batch job)",
            WindowsAccountProcessStarter.SignInReason(1385));
        Assert.Equal("The account LAB\\svc-scripts could not be signed in on this job server: the account is not allowed to sign in as a batch job on this job server (grant it Log on as a batch job).",
            ScriptRunExecutor.RunAsNotSignedIn("LAB\\svc-scripts", WindowsAccountProcessStarter.SignInReason(1385)));

        var windows = Source("src/Conduit.Web/Services/WindowsAccountProcess.cs");
        Assert.Equal(1, Count(windows, "LogonUser(user, domain, buffer,"));
        Assert.Contains("LogonUser(user, domain, buffer, Logon32LogonBatch, Logon32ProviderDefault, out var token)", windows);
        Assert.DoesNotContain("Interactive", windows);
        // The fallback puts the same refusal into the same words.
        Assert.Contains("IsSignInRefusal(ex.NativeErrorCode)", windows);
        Assert.Contains("ErrorLogonTypeNotGranted", Between(windows, "private static bool IsSignInRefusal(", "public static string SignInReason("));
    }

    // ── Fix 3: one lock around every process creation ───────────────────────────────────────────────────────────

    [Fact]
    public void Every_process_this_service_creates_is_created_under_the_one_lock()
    {
        var process = Source("src/Conduit.Web/Services/PowerShellProcess.cs");
        var windows = Source("src/Conduit.Web/Services/WindowsAccountProcess.cs");

        Assert.Contains("internal static readonly object ProcessCreationLock = new();", process);
        Assert.Contains("lock (ProcessCreationLock) own.Start();", process);
        Assert.Contains("lock (PowerShellProcess.ProcessCreationLock) process.Start();", windows);

        // The token start holds it from the first inheritable pipe through creating the process and closing this
        // service's copies of the child's ends; the waiting and reading are elsewhere.
        var locked = Between(windows, "lock (PowerShellProcess.ProcessCreationLock)\n            {", "// In the job before its first instruction runs");
        var pipe = locked.IndexOf("CreateInheritablePipe(out inRead", StringComparison.Ordinal);
        var create = locked.IndexOf("CreateProcessAsUser(token", StringComparison.Ordinal);
        var closed = locked.IndexOf("errWrite?.Dispose();", StringComparison.Ordinal);
        Assert.True(pipe >= 0 && pipe < create && create < closed, "pipes, creation and closing the child's ends all under the lock");
        Assert.Equal(1, Count(windows, "CreateInheritablePipe(out inRead"));
        Assert.DoesNotContain("WaitForExit", locked);

        // Every other process creation in the job server's code takes the same lock.
        var webDirectory = Path.GetFullPath(Path.Combine(ThisDirectory(), "..", "..", "src", "Conduit.Web"));
        var starts = Directory.EnumerateFiles(webDirectory, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar) && !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar))
            .SelectMany(f => File.ReadAllLines(f).Select(l => (File: Path.GetFileName(f), Line: l.Trim())))
            .Where(x => x.Line.Contains("Process.Start(") || x.Line.Contains(".Start();") || x.Line.Contains("CreateProcessAsUser(token"))
            .ToList();
        Assert.NotEmpty(starts);
        foreach (var (file, line) in starts.Where(x => !x.Line.Contains("CreateProcessAsUser(")))
            Assert.True(line.Contains("ProcessCreationLock"), $"{file}: {line}");
    }

    // ── Fix 4: the secret is cleared as soon as the process has started, or failed to ──────────────────────────

    private sealed class FakeStarted : IStartedProcess
    {
        private readonly PowerShellAccount _account;
        private readonly char[] _secret;
        public bool? SecretEmptyWhileRunning { get; private set; }

        public FakeStarted(PowerShellAccount account, char[] secret)
        {
            _account = account;
            _secret = secret;
        }

        public string? RanAs => "LAB\\svc-scripts";
        public StreamWriter StandardInput { get; } = new(new MemoryStream());
        public StreamReader StandardOutput { get; } = new(new MemoryStream());
        public StreamReader StandardError { get; } = new(new MemoryStream());
        public int ExitCode => 0;

        public Task WaitForExitAsync(CancellationToken ct)
        {
            SecretEmptyWhileRunning = _account.Secret.IsEmpty && _secret.All(c => c == '\0');
            return Task.CompletedTask;
        }

        public void KillTree() { }
        public void WaitForExit(int milliseconds) { }
        public void Dispose() { }
    }

    private sealed class FakeStarter : IAccountProcessStarter
    {
        private readonly Func<PowerShellAccount, AccountProcessStart> _start;
        public FakeStarter(Func<PowerShellAccount, AccountProcessStart> start) => _start = start;
        public bool? SecretPresentAtStart { get; private set; }

        public AccountProcessStart Start(ProcessStartInfo startInfo, PowerShellAccount account)
        {
            SecretPresentAtStart = new string(account.Secret) == Secret;
            return _start(account);
        }
    }

    [Fact]
    public async Task The_secret_is_cleared_once_the_process_has_started_before_the_run_is_waited_for()
    {
        var secret = Secret.ToCharArray();
        using var account = new PowerShellAccount("LAB\\svc-scripts", secret);
        FakeStarted? started = null;
        var starter = new FakeStarter(a => new AccountProcessStart(started = new FakeStarted(a, secret), null, null));

        var result = await PowerShellProcess.RunAsAsync("'x'", account, "", TimeSpan.FromSeconds(30), CancellationToken.None, starter);

        Assert.True(result.Started);
        Assert.True(starter.SecretPresentAtStart);              // the starter had it for the sign-in
        Assert.True(started!.SecretEmptyWhileRunning);          // and it was gone while the run was still going
        Assert.True(account.Secret.IsEmpty);
        account.Dispose();                                      // the executor's own using disposes again: harmless
        Assert.True(account.Secret.IsEmpty);
    }

    [Fact]
    public async Task The_secret_is_cleared_when_the_process_could_not_be_started()
    {
        foreach (var refusal in new[] { new AccountProcessStart(null, "the account is disabled", null), new AccountProcessStart(null, null, "could not") })
        {
            var secret = Secret.ToCharArray();
            var account = new PowerShellAccount("LAB\\svc-scripts", secret);
            var starter = new FakeStarter(_ => refusal);

            var result = await PowerShellProcess.RunAsAsync("'x'", account, "", TimeSpan.FromSeconds(30), CancellationToken.None, starter);

            Assert.False(result.Started);
            Assert.True(starter.SecretPresentAtStart);
            Assert.True(account.Secret.IsEmpty);
            Assert.All(secret, c => Assert.Equal('\0', c));
        }

        // And when the starter itself throws.
        var thrownSecret = Secret.ToCharArray();
        var thrownAccount = new PowerShellAccount("LAB\\svc-scripts", thrownSecret);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PowerShellProcess.RunAsAsync("'x'", thrownAccount, "", TimeSpan.FromSeconds(30), CancellationToken.None,
                new FakeStarter(_ => throw new InvalidOperationException("starter failed"))));
        Assert.All(thrownSecret, c => Assert.Equal('\0', c));
    }

    private static int Count(string text, string part)
    {
        var count = 0;
        for (var i = text.IndexOf(part, StringComparison.Ordinal); i >= 0; i = text.IndexOf(part, i + part.Length, StringComparison.Ordinal)) count++;
        return count;
    }

    private static string ThisDirectory([CallerFilePath] string thisFile = "") => Path.GetDirectoryName(thisFile)!;

    private static string Between(string text, string start, string end)
    {
        var from = text.IndexOf(start, StringComparison.Ordinal);
        var to = text.IndexOf(end, from, StringComparison.Ordinal);
        Assert.True(from >= 0 && to > from, $"'{start}' then '{end}'");
        return text[from..to];
    }

    private static string Source(string relative, [CallerFilePath] string thisFile = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relative.Replace('/', Path.DirectorySeparatorChar))).Replace("\r\n", "\n");
}
