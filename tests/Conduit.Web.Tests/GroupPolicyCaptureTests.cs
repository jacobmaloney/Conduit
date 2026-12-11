using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Conduit.DataAccess;
using Conduit.DataAccess.Repositories;
using Conduit.Readers.ActiveDirectory.GroupPolicy;
using Conduit.Sync.Connectors;
using Conduit.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using FakeFiles = Conduit.Web.Tests.GroupPolicyReadTests.FakeFiles;

namespace Conduit.Web.Tests;

/// <summary>
/// UC041 (record and list versions): a Group Policy object as found, for a stored version. The walk, the hashing and
/// the bounds run here over the fake file access of the read's tests (its read-through is the real one over the
/// fake's bytes); the LDAP read, the Windows sign-in and the hand-over to IdentityCenter cannot run in a unit test,
/// so the executor's gates are exercised up to the connection lookup and the wiring is pinned by source.
/// </summary>
public class GroupPolicyCaptureTests
{
    private const string Root = GroupPolicyReadTests.Root;

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static byte[] Bytes(int length, byte seed) => Enumerable.Range(0, length).Select(i => (byte)(i * 31 + seed)).ToArray();

    private static readonly byte[] Ini = Encoding.ASCII.GetBytes("[General]\r\nVersion=786447\r\n");

    /// <summary>What the hand-over was given, in order.</summary>
    private sealed class Kept
    {
        public List<(string Sha256, int Length)> Calls { get; } = new();
        public Func<string, string?>? Refuse { get; set; }
        public string? Keep(string sha256, byte[] content)
        {
            Assert.Equal(Sha(content), sha256);   // the hash handed over is the hash of the bytes handed over
            Calls.Add((sha256, content.Length));
            return Refuse?.Invoke(sha256);
        }
    }

    private static FakeFiles Policy() => new FakeFiles()
        .File("GPT.INI", Ini)
        .File(@"Machine\Registry.pol", Bytes(300, 1))
        .File(@"Machine\Microsoft\Windows NT\SecEdit\GptTmpl.inf", Bytes(900, 2))
        .File(@"User\Preferences\Drives\Drives.xml", Bytes(1234, 3))
        .File(@"Machine\Scripts\Startup\start.cmd", Bytes(10, 4));

    // ── The list of files ────────────────────────────────────────────────────

    [Fact]
    public void A_whole_policy_is_listed_by_path_with_each_files_size_and_hash_and_every_file_is_kept_once()
    {
        var files = Policy();
        var kept = new Kept();
        var capture = GroupPolicyFolderCapture.Capture(files, Root, kept.Keep);

        Assert.True(capture.Complete);
        Assert.Empty(capture.Notes);
        Assert.Equal(5, capture.FileCount);
        Assert.Equal(Ini.Length + 300 + 900 + 1234 + 10, capture.TotalBytes);
        Assert.Equal(new[] { "GPT.INI", @"Machine\Microsoft\Windows NT\SecEdit\GptTmpl.inf", @"Machine\Registry.pol", @"Machine\Scripts\Startup\start.cmd", @"User\Preferences\Drives\Drives.xml" },
            capture.Files.Select(f => f.RelativePath).ToArray());
        Assert.Equal(new[] { true, true, true, false, false }, capture.Files.Select(f => f.Interpreted).ToArray());
        Assert.All(capture.Files, f => { Assert.True(f.Kept); Assert.Null(f.NotKeptReason); });
        Assert.Equal(Sha(Ini), capture.Files[0].Sha256);
        Assert.Equal((300L, Sha(Bytes(300, 1))), (capture.Files[2].Size, capture.Files[2].Sha256));
        Assert.Equal((1234L, Sha(Bytes(1234, 3))), (capture.Files[4].Size, capture.Files[4].Sha256));

        // Each file handed over once; the files this product reads settings from first.
        Assert.Equal(5, kept.Calls.Count);
        Assert.Equal(new[] { Sha(Ini), Sha(Bytes(900, 2)), Sha(Bytes(300, 1)) }, kept.Calls.Take(3).Select(c => c.Sha256).ToArray());
        // Every path read through is the root or below it, and nothing was opened by the settings read's door.
        Assert.All(files.Digested, d => Assert.StartsWith(Root + @"\", d.Path, StringComparison.Ordinal));
        Assert.Empty(files.Opened);
    }

    [Fact]
    public void Two_files_with_the_same_bytes_are_handed_over_once_and_both_are_kept()
    {
        var same = Bytes(500, 9);
        var files = new FakeFiles().File("GPT.INI", Ini).File(@"Machine\Scripts\a.cmd", same).File(@"User\Scripts\b.cmd", same);
        var kept = new Kept();
        var capture = GroupPolicyFolderCapture.Capture(files, Root, kept.Keep);

        Assert.True(capture.Complete);
        Assert.Equal(2, kept.Calls.Count);
        Assert.Single(kept.Calls, c => c.Sha256 == Sha(same));
        Assert.All(capture.Files, f => Assert.True(f.Kept));
        Assert.Equal(Sha(same), capture.Files.Single(f => f.RelativePath == @"User\Scripts\b.cmd").Sha256);
    }

    // ── The bounds ───────────────────────────────────────────────────────────

    [Fact]
    public void A_file_over_the_bound_for_one_file_is_listed_with_its_size_and_hash_and_marked_as_not_kept()
    {
        var big = Bytes(5000, 7);
        var files = Policy().File(@"Machine\Applications\setup.msi", big);
        var kept = new Kept();
        var capture = GroupPolicyFolderCapture.Capture(files, Root, kept.Keep, new GroupPolicyCaptureLimits(MaxFileBytes: 2000));

        var listed = capture.Files.Single(f => f.RelativePath == @"Machine\Applications\setup.msi");
        Assert.False(listed.Kept);
        Assert.Equal(5000, listed.Size);
        Assert.Equal(Sha(big), listed.Sha256);
        Assert.Equal("The file is larger than the 2,000 bytes kept for one file, so its bytes were not kept.", listed.NotKeptReason);
        Assert.False(capture.Complete);
        // Its bytes were never handed over, and no read through was allowed to hold more than the bound.
        Assert.DoesNotContain(kept.Calls, c => c.Sha256 == Sha(big));
        Assert.All(files.Digested, d => Assert.InRange(d.KeepBytes, 0, 2000));
        // Every other file stands.
        Assert.Equal(5, capture.Files.Count(f => f.Kept));
    }

    [Fact]
    public void When_the_bound_for_the_whole_record_is_reached_the_remaining_files_are_listed_hashed_and_marked_as_not_kept()
    {
        var files = new FakeFiles().File("GPT.INI", Ini);
        for (var i = 0; i < 6; i++) files.File(@"Machine\Scripts\f" + i + ".bin", Bytes(1000, (byte)(10 + i)));
        var kept = new Kept();
        var capture = GroupPolicyFolderCapture.Capture(files, Root, kept.Keep, new GroupPolicyCaptureLimits(MaxFileBytes: 4000, MaxCommandBytes: Ini.Length + 2500));

        // The version file and two of the six fit; the third would pass the bound, and nothing after it is kept.
        Assert.Equal(new[] { true, true, true, false, false, false, false }, capture.Files.Select(f => f.Kept).ToArray());
        Assert.Equal(3, kept.Calls.Count);
        Assert.True(kept.Calls.Sum(c => (long)c.Length) <= Ini.Length + 2500);
        Assert.False(capture.Complete);
        var left = capture.Files.Where(f => !f.Kept).ToList();
        Assert.All(left, f => Assert.Equal($"The {Ini.Length + 2500:N0} bytes kept for one record were already reached, so this file's bytes were not kept.", f.NotKeptReason));
        // Still listed with size and hash, so a later record can tell whether they changed.
        Assert.All(left, f => { Assert.Equal(1000, f.Size); Assert.NotNull(f.Sha256); });
        Assert.Equal(Sha(Bytes(1000, 15)), capture.Files[^1].Sha256);
        Assert.Equal(7, capture.FileCount);
        // After the bound was reached, a file is only read through: nothing more is held.
        var afterReached = files.Digested.SkipWhile(d => d.KeepBytes > 0).ToList();
        Assert.Equal(3, afterReached.Count);
        Assert.All(afterReached, d => Assert.Equal(0, d.KeepBytes));
    }

    [Fact]
    public void A_file_too_large_to_read_through_is_listed_by_its_size_only()
    {
        var files = Policy().File(@"Machine\Applications\huge.bin", new byte[300_000]);
        var capture = GroupPolicyFolderCapture.Capture(files, Root, new Kept().Keep, new GroupPolicyCaptureLimits(MaxFileBytes: 2000, MaxHashedBytes: 100_000));

        var huge = capture.Files.Single(f => f.RelativePath == @"Machine\Applications\huge.bin");
        Assert.Equal(300_000, huge.Size);
        Assert.Null(huge.Sha256);
        Assert.False(huge.Kept);
        Assert.Contains("larger than the 100,000 bytes this product reads through", huge.NotKeptReason);
        Assert.False(capture.Complete);
    }

    [Fact]
    public void The_products_bounds_are_four_megabytes_a_file_and_eight_a_record()
    {
        Assert.Equal(4 * 1024 * 1024, GroupPolicyCaptureBounds.MaxFileBytes);
        Assert.Equal(8 * 1024 * 1024, GroupPolicyCaptureBounds.MaxCommandBytes);
        var defaults = new GroupPolicyCaptureLimits();
        Assert.Equal((GroupPolicyCaptureBounds.MaxFileBytes, (long)GroupPolicyCaptureBounds.MaxCommandBytes, GroupPolicyCaptureBounds.MaxHashedBytes), (defaults.MaxFileBytes, defaults.MaxCommandBytes, defaults.MaxHashedBytes));
        // The walk's own caps are the settings read's, unchanged.
        var walk = new GroupPolicyReadLimits();
        Assert.Equal((8, 500, 2000, 2000), (walk.MaxDepth, walk.MaxDirectories, walk.MaxEntriesPerDirectory, walk.MaxFiles));
    }

    [Fact]
    public void A_read_through_hashes_a_buffer_at_a_time_and_holds_the_bytes_only_within_the_keep_size()
    {
        var large = Bytes(250_000, 3);   // several buffers
        using (var stream = new MemoryStream(large))
        {
            var held = GroupPolicyFileDigest.FromStream(stream, 300_000, 1_000_000);
            Assert.Equal((250_000L, Sha(large)), (held.Size, held.Sha256));
            Assert.Equal(large, held.Content);
        }
        using (var stream = new MemoryStream(large))
        {
            var notHeld = GroupPolicyFileDigest.FromStream(stream, 249_999, 1_000_000);
            Assert.Equal((250_000L, Sha(large)), (notHeld.Size, notHeld.Sha256));
            Assert.Null(notHeld.Content);
        }
        using (var stream = new MemoryStream(large))
        {
            var unhashed = GroupPolicyFileDigest.FromStream(stream, 0, 100_000);
            Assert.Equal(250_000, unhashed.Size);
            Assert.Null(unhashed.Sha256);
            Assert.Null(unhashed.Content);
        }
        using (var empty = new MemoryStream(Array.Empty<byte>()))
        {
            var nothing = GroupPolicyFileDigest.FromStream(empty, 10, 10);
            Assert.Equal((0L, Sha(Array.Empty<byte>())), (nothing.Size, nothing.Sha256));
            Assert.Empty(nothing.Content!);
        }
    }

    // ── What cannot be read, and a hand-over that is refused ─────────────────

    [Fact]
    public void An_unreadable_file_and_a_link_are_listed_as_not_kept_and_the_rest_stand()
    {
        var files = Policy();
        files.Unreadable.Add(Root + @"\Machine\Registry.pol");
        files.LinkFiles.Add(Root + @"\Machine\Scripts\Startup\start.cmd");
        var capture = GroupPolicyFolderCapture.Capture(files, Root, new Kept().Keep);

        var unreadable = capture.Files.Single(f => f.RelativePath == @"Machine\Registry.pol");
        Assert.Equal((false, (string?)null, GroupPolicyFolderCapture.UnreadableText), (unreadable.Kept, unreadable.Sha256, unreadable.NotKeptReason));
        var link = capture.Files.Single(f => f.RelativePath == @"Machine\Scripts\Startup\start.cmd");
        Assert.Equal((false, "This is a link to another place; links are not followed."), (link.Kept, link.NotKeptReason));
        Assert.Equal(3, capture.Files.Count(f => f.Kept));
        Assert.False(capture.Complete);
    }

    [Fact]
    public void A_hand_over_that_is_refused_marks_that_file_with_the_reason_and_the_walk_goes_on()
    {
        var files = Policy();
        var kept = new Kept { Refuse = sha => sha == Sha(Bytes(300, 1)) ? "IdentityCenter did not take this file's bytes (HTTP 413)." : null };
        var capture = GroupPolicyFolderCapture.Capture(files, Root, kept.Keep);

        var refused = capture.Files.Single(f => f.RelativePath == @"Machine\Registry.pol");
        Assert.False(refused.Kept);
        Assert.Equal("IdentityCenter did not take this file's bytes (HTTP 413).", refused.NotKeptReason);
        Assert.Equal(Sha(Bytes(300, 1)), refused.Sha256);
        Assert.Equal(4, capture.Files.Count(f => f.Kept));
        Assert.False(capture.Complete);

        // A hand-over that throws is a file not kept, not a failed record.
        var thrown = GroupPolicyFolderCapture.Capture(Policy(), Root, (_, _) => throw new HttpRequestException("down"));
        Assert.All(thrown.Files, f => Assert.Equal("The file's bytes could not be handed over for keeping.", f.NotKeptReason));
        Assert.Equal(5, thrown.Files.Count);
    }

    [Fact]
    public void The_walks_caps_and_refusals_are_the_settings_reads_and_a_cut_walk_is_not_complete()
    {
        var many = new FakeFiles().File("GPT.INI", Ini);
        for (var i = 0; i < 12; i++) many.File(@"Machine\Scripts\f" + i.ToString("00") + ".txt", new byte[] { (byte)i });
        var capture = GroupPolicyFolderCapture.Capture(many, Root, new Kept().Keep, null, new GroupPolicyReadLimits(MaxFiles: 5));
        Assert.Equal(5, capture.Files.Count);
        Assert.False(capture.Complete);
        Assert.Contains(capture.Notes, n => n.Part == "Folder" && n.Message.Contains("more than 5 files"));

        var linked = Policy();
        linked.RootIsLink = true;
        var kept = new Kept();
        Assert.Equal("The policy's folder is a link to another place, so it is not read.",
            Assert.Throws<GroupPolicyReadRefusedException>(() => GroupPolicyFolderCapture.Capture(linked, Root, kept.Keep)).Message);
        Assert.Empty(linked.Digested);
        Assert.Empty(kept.Calls);

        // A folder link inside is noted and never entered.
        var inner = Policy().Link(@"Machine\Elsewhere").Outside(Root + @"\Machine\Elsewhere\secret.txt", new byte[5]);
        var noted = GroupPolicyFolderCapture.Capture(inner, Root, new Kept().Keep);
        Assert.DoesNotContain(noted.Files, f => f.RelativePath.Contains("secret"));
        Assert.Contains(noted.Notes, n => n.Part == @"Machine\Elsewhere");
        Assert.False(noted.Complete);
    }

    [Fact]
    public void A_cancelled_record_stops_before_the_next_file()
    {
        using var source = new CancellationTokenSource();
        var files = Policy();
        var calls = 0;
        Assert.Throws<OperationCanceledException>(() => GroupPolicyFolderCapture.Capture(files, Root, (_, _) => { if (++calls == 2) source.Cancel(); return null; }, null, null, source.Token));
        Assert.Equal(2, files.Digested.Count);
    }

    [Fact]
    public async Task The_record_runs_under_the_reads_gate_and_clock_and_as_the_stored_sign_in_when_the_service_is_refused()
    {
        var gate = new GroupPolicyReadGate();
        var files = Policy();
        files.RefuseFirstIdentity = true;
        var kept = new Kept();
        var capture = await AdAgentGroupPolicyExecutor.RunWithinAsync(files, new Conduit.Connectors.ActiveDirectory.AdLogonCredential("EXAMPLE\\reader", "the-secret-value"),
            stop => GroupPolicyFolderCapture.Capture(files, Root, kept.Keep, null, null, stop), TimeSpan.FromSeconds(30), CancellationToken.None, gate);
        Assert.Equal(1, files.SecondIdentityRuns);
        Assert.True(capture.Complete);
        Assert.Equal(5, kept.Calls.Count);

        // While one is still running, another is refused with the read's own sentence.
        for (var i = 0; i < 500 && gate.IsHeld; i++) await Task.Delay(10);
        var stalled = Policy();
        using var stall = new ManualResetEventSlim(false);
        stalled.Stall = stall;
        await Assert.ThrowsAsync<TimeoutException>(() => AdAgentGroupPolicyExecutor.RunWithinAsync(stalled, null,
            stop => GroupPolicyFolderCapture.Capture(stalled, Root, kept.Keep, null, null, stop), TimeSpan.FromMilliseconds(150), CancellationToken.None, gate));
        var refused = await Assert.ThrowsAsync<GroupPolicyReadRefusedException>(() => AdAgentGroupPolicyExecutor.RunWithinAsync(Policy(), null,
            stop => GroupPolicyFolderCapture.Capture(Policy(), Root, kept.Keep, null, null, stop), TimeSpan.FromSeconds(30), CancellationToken.None, gate));
        Assert.Equal(AdAgentGroupPolicyExecutor.BusyText, refused.Message);
        stall.Set();
        Assert.Equal(TimeSpan.FromSeconds(300), AdAgentGroupPolicyExecutor.CaptureTimeout);
    }

    // ── The content hash ─────────────────────────────────────────────────────

    private static Dictionary<string, string?> Attributes(string version = "786447") => new(StringComparer.OrdinalIgnoreCase)
    {
        ["displayName"] = "Sample Policy", ["flags"] = "0", ["versionNumber"] = version, ["gPCFileSysPath"] = Root,
        ["gPCMachineExtensionNames"] = "[{35378EAC-683F-11D2-A89A-00C04FBBCFA2}{D02B1F72-3407-48AE-BA88-E8213C6761F1}]", ["gPCUserExtensionNames"] = null,
        ["gPCFunctionalityVersion"] = "2", ["gPCWQLFilter"] = null,
    };

    [Fact]
    public void The_content_hash_is_the_same_for_the_same_policy_however_much_was_kept_and_differs_when_anything_differs()
    {
        var whole = GroupPolicyFolderCapture.Capture(Policy(), Root, new Kept().Keep);
        var nothingKept = GroupPolicyFolderCapture.Capture(Policy(), Root, (_, _) => "no");
        var hash = GroupPolicyCapture.ComputeContentHash(Attributes(), whole.Files);

        Assert.True(GroupPolicyCapture.IsSha256Hex(hash));
        Assert.Equal(hash, GroupPolicyCapture.ComputeContentHash(Attributes(), nothingKept.Files));
        // The order the files or the attributes are given in, and the case of a name, do not matter.
        Assert.Equal(hash, GroupPolicyCapture.ComputeContentHash(Attributes().Reverse().Select(a => new KeyValuePair<string, string?>(a.Key.ToUpperInvariant(), a.Value)), whole.Files.AsEnumerable().Reverse()));
        // An attribute that is absent and one that is empty are the same policy.
        var emptied = Attributes();
        emptied["gPCWQLFilter"] = "";
        Assert.Equal(hash, GroupPolicyCapture.ComputeContentHash(emptied, whole.Files));

        // One byte of one file, one attribute, one file more: a different policy.
        var changed = Policy().File(@"Machine\Scripts\Startup\start.cmd", Bytes(10, 5));
        Assert.NotEqual(hash, GroupPolicyCapture.ComputeContentHash(Attributes(), GroupPolicyFolderCapture.Capture(changed, Root, new Kept().Keep).Files));
        Assert.NotEqual(hash, GroupPolicyCapture.ComputeContentHash(Attributes("786448"), whole.Files));
        var more = Policy().File(@"User\Scripts\Logon\logon.cmd", Bytes(3, 6));
        Assert.NotEqual(hash, GroupPolicyCapture.ComputeContentHash(Attributes(), GroupPolicyFolderCapture.Capture(more, Root, new Kept().Keep).Files));
        // A value cannot pass for two values: the lengths are part of what is hashed.
        var joined = Attributes();
        joined["displayName"] = "Sample Policy\nflags:1:0";
        Assert.NotEqual(hash, GroupPolicyCapture.ComputeContentHash(joined, whole.Files));

        Assert.False(GroupPolicyCapture.IsSha256Hex(null));
        Assert.False(GroupPolicyCapture.IsSha256Hex(hash[..63]));
        Assert.False(GroupPolicyCapture.IsSha256Hex(hash[..63] + "g"));
    }

    // ── The answer on the wire ───────────────────────────────────────────────

    [Fact]
    public void The_record_round_trips_and_never_carries_a_files_bytes()
    {
        var capture = GroupPolicyFolderCapture.Capture(Policy(), Root, new Kept().Keep);
        capture.PolicyGuid = "{31B2F340-016D-11D2-945F-00C04FB984F9}";
        foreach (var (name, value) in Attributes()) capture.Attributes[name] = value;
        capture.ContentHash = GroupPolicyCapture.ComputeContentHash(capture.Attributes, capture.Files);

        var json = GroupPolicyCaptureJson.Serialize(capture, AdAgentGroupPolicyExecutor.MaxResultBytes);
        var back = GroupPolicyCaptureJson.Deserialize(json)!;

        Assert.True(back.Complete);
        Assert.Equal(capture.ContentHash, back.ContentHash);
        Assert.Equal(capture.Files.Select(f => (f.RelativePath, f.Size, f.Sha256, f.Kept, f.Interpreted)), back.Files.Select(f => (f.RelativePath, f.Size, f.Sha256, f.Kept, f.Interpreted)));
        Assert.Equal("Sample Policy", back.Attributes["displayName"]);
        Assert.Null(back.Attributes["gPCWQLFilter"]);
        Assert.Equal(capture.ContentHash, GroupPolicyCapture.ComputeContentHash(back.Attributes, back.Files));
        Assert.DoesNotContain("\"content\"", json);
        Assert.DoesNotContain(Convert.ToBase64String(Bytes(300, 1)), json);
        Assert.Contains("'Sample Policy': 5 file(s)", AdAgentGroupPolicyExecutor.DescribeCapture(capture));
        Assert.Null(GroupPolicyCaptureJson.Deserialize("{not json"));
        Assert.Null(GroupPolicyCaptureJson.Deserialize(" "));
    }

    [Fact]
    public void A_list_too_long_for_the_wire_is_shortened_keeps_its_counts_and_says_it_is_not_complete()
    {
        var capture = new GroupPolicyCapture { Complete = true, ContentHash = new string('a', 64) };
        for (var i = 0; i < 2000; i++)
            capture.Files.Add(new GroupPolicyCapturedFile { RelativePath = @"Machine\Scripts\Startup\some-folder\file" + i.ToString("0000") + ".txt", Size = i, Sha256 = new string('b', 64), Kept = true });
        capture.FileCount = 2000;
        capture.TotalBytes = 123456;

        var json = GroupPolicyCaptureJson.Serialize(capture, AdAgentGroupPolicyExecutor.MaxResultBytes);
        Assert.True(Encoding.UTF8.GetByteCount(json) <= AdAgentGroupPolicyExecutor.MaxResultBytes);
        var back = GroupPolicyCaptureJson.Deserialize(json)!;
        Assert.False(back.Complete);
        Assert.Equal(2000, back.FileCount);
        Assert.Equal(123456, back.TotalBytes);
        Assert.InRange(back.Files.Count, 100, 1999);
        Assert.Equal(new string('a', 64), back.ContentHash);
        Assert.True(AdAgentGroupPolicyExecutor.MaxResultBytes < 64 * 1024);

        // A short list is not touched.
        var small = GroupPolicyCaptureJson.Deserialize(GroupPolicyCaptureJson.Serialize(new GroupPolicyCapture { Complete = true, FileCount = 1, Files = { new GroupPolicyCapturedFile { RelativePath = "GPT.INI", Kept = true } } }, AdAgentGroupPolicyExecutor.MaxResultBytes))!;
        Assert.True(small.Complete);
        Assert.Single(small.Files);
    }

    // ── The executor: the gates that run before any repository or LDAP call ──

    private static AdAgentGroupPolicyExecutor Build(FakeFiles files)
    {
        var dbConfig = new DatabaseConfig { ConnectionString = "Server=(local);Database=__none__;Trusted_Connection=False;Connect Timeout=1;" };
        return new AdAgentGroupPolicyExecutor(Array.Empty<IConnectorAdapter>(), new SinkConnectionCredentialMapRepository(dbConfig), new TenantRepository(dbConfig),
            files, NullLogger<AdAgentGroupPolicyExecutor>.Instance);
    }

    private const string GoodGuid = "0f8fad5b-d9cb-469f-a165-70867728950e";

    [Theory]
    [InlineData(null, "empty payload")]
    [InlineData("{not json", "malformed payload JSON")]
    [InlineData("{\"schemaVersion\":2,\"operation\":\"CaptureGroupPolicy\",\"sourceConnectionName\":\"c\",\"objectGuid\":\"" + GoodGuid + "\"}", "unsupported schemaVersion 2")]
    [InlineData("{\"schemaVersion\":1,\"operation\":\"ReadGroupPolicySettings\",\"sourceConnectionName\":\"c\",\"objectGuid\":\"" + GoodGuid + "\"}", "is not allowed")]
    [InlineData("{\"schemaVersion\":1,\"operation\":\"CaptureGroupPolicy\",\"objectGuid\":\"" + GoodGuid + "\"}", "sourceConnectionName is missing")]
    [InlineData("{\"schemaVersion\":1,\"operation\":\"CaptureGroupPolicy\",\"sourceConnectionName\":\"c\",\"objectGuid\":\"not-a-guid\"}", "objectGuid is missing or not a GUID")]
    [InlineData("{\"schemaVersion\":1,\"operation\":\"CaptureGroupPolicy\",\"sourceConnectionName\":\"c\",\"objectGuid\":\"" + GoodGuid + "\",\"path\":\"x\"}", "never from a request")]
    [InlineData("{\"schemaVersion\":1,\"operation\":\"CaptureGroupPolicy\",\"sourceConnectionName\":\"c\",\"objectGuid\":\"" + GoodGuid + "\",\"gPCFileSysPath\":\"x\"}", "never from a request")]
    public async Task A_payload_that_is_not_exactly_the_record_is_refused_before_anything_is_touched_or_handed_over(string? payload, string reason)
    {
        var files = new FakeFiles();
        var uploads = 0;
        var (ok, message, resultJson) = await Build(files).CaptureAsync(Guid.NewGuid(), payload, (_, _, _) => { uploads++; return Task.FromResult<string?>(null); }, CancellationToken.None);

        Assert.False(ok);
        Assert.Contains(reason, message);
        Assert.StartsWith("CaptureGroupPolicy: ", message);
        Assert.Contains("\"ldapError\"", resultJson);
        Assert.Empty(files.Listed);
        Assert.Empty(files.Digested);
        Assert.Equal(0, uploads);
    }

    [Fact]
    public async Task A_well_formed_record_reaches_the_connection_lookup_and_the_settings_read_takes_no_record_field()
    {
        var files = new FakeFiles();
        var uploads = 0;
        var payload = "{\"schemaVersion\":1,\"operation\":\"CaptureGroupPolicy\",\"sourceConnectionName\":\"c\",\"objectGuid\":\"" + GoodGuid + "\",\"connectionId\":\"" + GoodGuid + "\",\"requestedByName\":\"Ada Admin\"}";
        var (ok, message, _) = await Build(files).CaptureAsync(Guid.NewGuid(), payload, (_, _, _) => { uploads++; return Task.FromResult<string?>(null); }, CancellationToken.None);
        Assert.False(ok);   // the catalog is unreachable in a unit test: a clean failure at the tenant lookup
        Assert.DoesNotContain("never from a request", message);
        Assert.Equal(0, uploads);
        Assert.Empty(files.Listed);

        // The settings read still tolerates only IdentityCenter's own connectionId.
        var read = payload.Replace("CaptureGroupPolicy", "ReadGroupPolicySettings");
        var (_, readMessage, _) = await Build(files).ExecuteAsync(Guid.NewGuid(), read, CancellationToken.None);
        Assert.Contains("never from a request", readMessage);
    }

    // ── Source pins: what cannot run without a directory, a share and IdentityCenter ──

    private static string Read(string relative, [CallerFilePath] string thisFile = "") =>
        File.ReadAllText(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relative.Replace('/', Path.DirectorySeparatorChar)))).Replace("\r\n", "\n");

    [Fact]
    public void The_record_resolves_the_policy_exactly_as_the_read_does_and_writes_nothing()
    {
        var executor = Read("src/Conduit.Web/Services/AdAgentGroupPolicyExecutor.cs");
        // One resolution (parse, tenant, object, path rule) for both commands; neither has its own.
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(executor, @"GroupPolicyPath\.TryAccept\("));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(executor, @"sink\.ResolveByGuidAsync\("));
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(executor, @"RunAsync\((Operation|CaptureOperation), ").Count);
        Assert.Contains("RunAsync(CaptureOperation, CaptureTolerated, commandId, payloadJson, ct, async policy =>", executor);
        Assert.Contains("var capture = await CaptureWithinAsync(_files, credential, root, upload, CaptureTimeout, ct);", executor);
        // Reading is inside the sign-in, the hand-over after it has returned; nothing blocks on the hand-over inside it.
        Assert.Contains("while (GroupPolicyFolderCapture.Next(session, read => files.Run(credential, read), stop) is { } pending)", executor);
        Assert.Contains("refused = await upload(pending.Sha256, pending.Content, stop).ConfigureAwait(false);", executor);
        Assert.DoesNotContain("GetAwaiter().GetResult()", executor);
        Assert.Equal("CaptureGroupPolicy", AdAgentGroupPolicyExecutor.CaptureOperation);
        foreach (var name in new[] { "displayName", "flags", "versionNumber", "gPCFileSysPath", "gPCMachineExtensionNames", "gPCUserExtensionNames", "gPCFunctionalityVersion", "gPCWQLFilter" })
            Assert.Contains(name, AdAgentGroupPolicyExecutor.PolicyAttributes);

        var capture = Read("src/Conduit.Web/Services/GroupPolicyFolderCapture.cs");
        Assert.Contains("var listing = GroupPolicyFolderReader.List(_files, _root, walkLimits, ct);", capture);
        foreach (var write in new[] { "FileAccess.Write", "FileMode.Create", "File.Delete", "File.Move", "WriteAllBytes", "WriteAllText", "ILogger" })
            Assert.DoesNotContain(write, capture);

        var access = Read("src/Conduit.Web/Services/GroupPolicyFileAccess.cs");
        var digest = access[access.IndexOf("public GroupPolicyFileDigest Digest(string path, int keepBytes, long hashBytes)", StringComparison.Ordinal)..];
        digest = digest[..digest.IndexOf("private static SafeFileHandle OpenForRead", StringComparison.Ordinal)];
        int In(string text) { var at = digest.IndexOf(text, StringComparison.Ordinal); Assert.True(at >= 0, "missing: " + text); return at; }
        var steps = new[]
        {
            In("using var handle = OpenForRead(path);"),
            In("var attributes = File.GetAttributes(handle);"),
            In("if ((attributes & FileAttributes.ReparsePoint) != 0) return new GroupPolicyFileDigest(0, null, null, LinkRefusal);"),
            In("new FileStream(handle, FileAccess.Read"),
            In("return GroupPolicyFileDigest.FromStream(stream, keepBytes, hashBytes);"),
        };
        Assert.Equal(steps.OrderBy(x => x).ToArray(), steps);
    }

    [Fact]
    public void The_command_is_dispatched_by_its_type_and_a_files_bytes_go_to_the_command_that_was_claimed()
    {
        var poller = Read("src/Conduit.Web/Services/IcAgentCommandPollerService.cs");
        Assert.Contains("private const string CommandCaptureGroupPolicy = \"CaptureGroupPolicy\";", poller);
        Assert.Contains("else if (string.Equals(command.CommandType, CommandCaptureGroupPolicy, StringComparison.OrdinalIgnoreCase))", poller);
        Assert.Contains("(success, message, resultJson) = await CaptureGroupPolicyAsync(client, baseUrl, command.Id, command.PayloadJson, ct);", poller);
        Assert.Contains("var uploader = new GroupPolicyBlobUploader(client, baseUrl, commandId);", poller);
        Assert.Contains("return await executor.CaptureAsync(commandId, payloadJson, uploader.UploadAsync, ct);", poller);
    }

    [Fact]
    public void A_refusal_reads_as_the_servers_own_reason()
    {
        Assert.Equal("One file is at most 4 MB", GroupPolicyBlobUploader.ErrorOf("{\"error\":\"One file is at most 4 MB\"}"));
        Assert.Equal("Bad Gateway", GroupPolicyBlobUploader.ErrorOf("Bad Gateway"));
        Assert.Equal("{\"status\":\"x\"}", GroupPolicyBlobUploader.ErrorOf("{\"status\":\"x\"}"));
        Assert.Equal(string.Empty, GroupPolicyBlobUploader.ErrorOf(" "));
        Assert.Equal(string.Empty, GroupPolicyBlobUploader.ErrorOf(null));
    }

    // ── Reading inside the sign-in, handing over outside it ──────────────────

    [Fact]
    public async Task The_share_is_only_touched_inside_the_sign_in_and_a_files_bytes_are_never_handed_over_inside_it()
    {
        var files = Policy();
        files.RefuseFirstIdentity = true;   // every read needs the stored sign-in
        var handedOver = new List<(string Sha256, int InsideRun, bool SecondIdentity)>();
        var capture = await AdAgentGroupPolicyExecutor.CaptureWithinAsync(files, new Conduit.Connectors.ActiveDirectory.AdLogonCredential("EXAMPLE\\reader", "the-secret-value"), Root,
            (sha256, content, _) =>
            {
                Assert.Equal(Sha(content), sha256);
                handedOver.Add((sha256, files.InsideRun, files.SecondIdentity));
                return Task.FromResult<string?>(null);
            }, TimeSpan.FromSeconds(30), CancellationToken.None, new GroupPolicyReadGate());

        Assert.True(capture.Complete);
        Assert.Equal(5, handedOver.Count);
        // Never while the file access reports "inside Run", and never as the second identity.
        Assert.All(handedOver, h => { Assert.Equal(0, h.InsideRun); Assert.False(h.SecondIdentity); });
        // And every listing and every read through happened inside it.
        Assert.Equal(0, files.TouchesOutsideRun);
        // Each file was refused as the service and read again as the stored sign-in: none is listed as unreadable.
        Assert.Equal(10, files.Digested.Count);
        Assert.Equal(1 + 5, files.SecondIdentityRuns);
        Assert.Equal(0, files.InsideRun);

        // With no stored sign-in a file the share refuses is read twice, listed as not kept, and the rest of the record stands.
        var alone = Policy();
        alone.Unreadable.Add(Root + @"\Machine\Registry.pol");
        var partial = await AdAgentGroupPolicyExecutor.CaptureWithinAsync(alone, null, Root, (_, _, _) => Task.FromResult<string?>(null), TimeSpan.FromSeconds(30), CancellationToken.None, new GroupPolicyReadGate());
        Assert.Equal(GroupPolicyFolderCapture.UnreadableText, partial.Files.Single(f => f.RelativePath == @"Machine\Registry.pol").NotKeptReason);
        Assert.Equal(4, partial.Files.Count(f => f.Kept));
        Assert.Equal(5, partial.Files.Count);
        // The same record as the one-call form gives.
        var plain = GroupPolicyFolderCapture.Capture(Policy(), Root, new Kept().Keep);
        Assert.Equal(plain.Files.Select(f => (f.RelativePath, f.Size, f.Sha256, f.Kept)), capture.Files.Select(f => (f.RelativePath, f.Size, f.Sha256, f.Kept)));
    }

    [Fact]
    public async Task A_refused_or_failed_hand_over_and_a_deadline_behave_as_in_the_one_call_form()
    {
        var files = Policy();
        var capture = await AdAgentGroupPolicyExecutor.CaptureWithinAsync(files, null, Root,
            (sha256, _, _) => sha256 == Sha(Bytes(300, 1)) ? throw new HttpRequestException("down") : Task.FromResult<string?>(null),
            TimeSpan.FromSeconds(30), CancellationToken.None, new GroupPolicyReadGate());
        Assert.Equal(GroupPolicyFolderCapture.HandOverFailedText, capture.Files.Single(f => f.RelativePath == @"Machine\Registry.pol").NotKeptReason);
        Assert.Equal(4, capture.Files.Count(f => f.Kept));

        // A hand-over that never answers is given up at the deadline, its token cancelled, and the gate opens again.
        var gate = new GroupPolicyReadGate();
        var stalled = Policy();
        await Assert.ThrowsAsync<TimeoutException>(() => AdAgentGroupPolicyExecutor.CaptureWithinAsync(stalled, null, Root,
            async (_, _, stop) => { await Task.Delay(Timeout.Infinite, stop); return null; }, TimeSpan.FromMilliseconds(200), CancellationToken.None, gate));
        for (var i = 0; i < 500 && gate.IsHeld; i++) await Task.Delay(10);
        Assert.False(gate.IsHeld);
        Assert.Single(stalled.Digested);   // one file was read; nothing more after the hand-over was given up
    }

    // ── The hand-over itself: paced, and "slow down" is waited out ───────────

    /// <summary>A clock the uploader's waits move, and an IdentityCenter that counts requests against a limit per minute of that clock.</summary>
    private sealed class FakeIdentityCenter : HttpMessageHandler
    {
        public DateTime Now = new(2026, 12, 11, 8, 0, 0, DateTimeKind.Utc);
        public List<TimeSpan> Waits { get; } = new();
        public List<(DateTime At, string Url, int Bytes, int Status)> Requests { get; } = new();
        /// <summary>The answers to give in order, by status; when it runs out, the limit decides.</summary>
        public Queue<(int Status, string? RetryAfter, string? Body)> Script { get; } = new();
        public int LimitPerMinute = int.MaxValue;
        public bool Unreachable;

        public Task Delay(TimeSpan wait, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Waits.Add(wait);
            Now += wait;
            return Task.CompletedTask;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Unreachable) throw new HttpRequestException("no route");
            var bytes = (await request.Content!.ReadAsByteArrayAsync(ct)).Length;
            Assert.Equal(HttpMethod.Put, request.Method);
            Assert.Equal("application/octet-stream", request.Content.Headers.ContentType!.MediaType);
            int status; string? retryAfter = null; string? body = null;
            if (Script.Count > 0) (status, retryAfter, body) = Script.Dequeue();
            else if (Requests.Count(r => r.At > Now.AddSeconds(-60)) >= LimitPerMinute) (status, retryAfter) = (429, "60");   // every request counts, as the real limiter counts them
            else status = 200;
            Requests.Add((Now, request.RequestUri!.ToString(), bytes, status));
            var response = new HttpResponseMessage((System.Net.HttpStatusCode)status) { Content = new StringContent(body ?? (status == 200 ? "{\"status\":\"Stored\"}" : "{\"error\":\"Rate limit exceeded\"}")) };
            if (retryAfter is not null) response.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
            return response;
        }
    }

    private static readonly Guid UploadCommand = Guid.Parse("dddddddd-0000-0000-0000-00000000aaaa");

    private static GroupPolicyBlobUploader Uploader(FakeIdentityCenter server) =>
        new(new HttpClient(server), "https://ic.example.test", UploadCommand, server.Delay, () => server.Now);

    [Fact]
    public async Task Slow_down_is_waited_out_for_as_long_as_the_server_asks_and_the_same_file_is_sent_again()
    {
        var server = new FakeIdentityCenter();
        server.Script.Enqueue((429, "7", null));
        server.Script.Enqueue((200, null, null));
        var content = Bytes(300, 1);

        Assert.Null(await Uploader(server).UploadAsync(Sha(content), content, CancellationToken.None));

        Assert.Equal(new[] { 429, 200 }, server.Requests.Select(r => r.Status).ToArray());
        Assert.All(server.Requests, r => Assert.Equal("https://ic.example.test/api/agent/commands/" + UploadCommand + "/blobs/" + Sha(content), r.Url));
        Assert.All(server.Requests, r => Assert.Equal(300, r.Bytes));
        Assert.Equal(new[] { TimeSpan.FromSeconds(7) }, server.Waits.ToArray());

        // With no Retry-After the wait is the uploader's own and grows; a wait the server asks for is bounded.
        var silent = new FakeIdentityCenter();
        silent.Script.Enqueue((429, null, null));
        silent.Script.Enqueue((429, null, null));
        silent.Script.Enqueue((429, "86400", null));
        silent.Script.Enqueue((200, null, null));
        Assert.Null(await Uploader(silent).UploadAsync(Sha(content), content, CancellationToken.None));
        Assert.Equal(new[] { TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), GroupPolicyBlobUploader.MaxSlowDownWait }, silent.Waits.ToArray());
    }

    [Fact]
    public async Task A_file_is_given_up_only_after_the_retries_are_used_and_then_says_so_plainly()
    {
        var server = new FakeIdentityCenter();
        for (var i = 0; i < 20; i++) server.Script.Enqueue((429, "60", null));
        var content = Bytes(300, 1);

        var reason = await Uploader(server).UploadAsync(Sha(content), content, CancellationToken.None);

        Assert.Equal(GroupPolicyBlobUploader.TooBusyText, reason);
        Assert.Equal(1 + GroupPolicyBlobUploader.MaxSlowDownRetries, server.Requests.Count);
        Assert.Equal(GroupPolicyBlobUploader.MaxSlowDownRetries, server.Waits.Count(w => w == TimeSpan.FromSeconds(60)));
        Assert.DoesNotContain("429", reason);

        // Any other refusal is not retried and carries the server's own reason; an unreachable server is asked once.
        var refusing = new FakeIdentityCenter();
        refusing.Script.Enqueue((413, null, "{\"error\":\"One file is at most 4 MB\"}"));
        Assert.Equal("IdentityCenter did not take this file's bytes (HTTP 413: One file is at most 4 MB).", await Uploader(refusing).UploadAsync(Sha(content), content, CancellationToken.None));
        Assert.Single(refusing.Requests);

        var down = new FakeIdentityCenter { Unreachable = true };
        var uploader = Uploader(down);
        Assert.Equal(GroupPolicyBlobUploader.UnreachableText, await uploader.UploadAsync(Sha(content), content, CancellationToken.None));
        down.Unreachable = false;
        Assert.Equal(GroupPolicyBlobUploader.UnreachableText, await uploader.UploadAsync(Sha(content), content, CancellationToken.None));
        Assert.Empty(down.Requests);
    }

    [Fact]
    public async Task A_policy_of_more_than_a_hundred_files_is_paced_under_the_request_limit_and_every_file_is_kept()
    {
        var files = new FakeFiles().File("GPT.INI", Ini);
        for (var i = 0; i < 149; i++) files.File(@"Machine\Scripts\f" + i.ToString("000") + ".cmd", Bytes(20 + i, (byte)i));   // 150 files, every content distinct
        var server = new FakeIdentityCenter { LimitPerMinute = 100 };
        var uploader = Uploader(server);

        var capture = await AdAgentGroupPolicyExecutor.CaptureWithinAsync(files, null, Root, uploader.UploadAsync, TimeSpan.FromSeconds(30), CancellationToken.None, new GroupPolicyReadGate());

        Assert.Equal(150, capture.FileCount);
        Assert.All(capture.Files, f => { Assert.True(f.Kept, f.NotKeptReason); Assert.Null(f.NotKeptReason); });
        Assert.True(capture.Complete);
        // Paced: the limit was never reached, so nothing had to be sent twice; and never more than 80 in any minute of the clock.
        Assert.Equal(150, server.Requests.Count);
        Assert.All(server.Requests, r => Assert.Equal(200, r.Status));
        Assert.All(server.Requests, r => Assert.InRange(server.Requests.Count(o => o.At > r.At.AddSeconds(-60) && o.At <= r.At), 1, GroupPolicyBlobUploader.Burst + 60));
        Assert.True(GroupPolicyBlobUploader.Burst + 60 < 100);
        Assert.Equal(GroupPolicyBlobUploader.Burst, server.Requests.Count(r => r.At == server.Requests[0].At));   // the first burst went at once

        // The same policy when the allowance is already nearly used by other requests: "slow down" is waited out and every file is still kept.
        var busy = new FakeIdentityCenter { LimitPerMinute = 30 };
        var kept = await AdAgentGroupPolicyExecutor.CaptureWithinAsync(files, null, Root, Uploader(busy).UploadAsync, TimeSpan.FromSeconds(30), CancellationToken.None, new GroupPolicyReadGate());
        Assert.All(kept.Files, f => Assert.True(f.Kept, f.NotKeptReason));
        Assert.Contains(busy.Requests, r => r.Status == 429);
        Assert.Equal(150, busy.Requests.Count(r => r.Status == 200));
    }
}
