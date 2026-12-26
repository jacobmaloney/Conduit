using System.Text.Json;
using System.Net;
using Conduit.Sync.Connectors;
using Conduit.Sync.Orchestration;
using Conduit.Sync.Security;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Conduit.Connectors.IdentityCenter.Tests;

public class IdentityCenterMembershipIntegrityTests
{
    private static IdentityCenterSink Sink(HttpMessageHandler handler, string table = "Objects")
    {
        IdentityCenterTableContext.Sink = table;
        return new(Guid.NewGuid(), new SingleClientHttpFactory(handler),
            new StubCredentialProtector("https://fixture.invalid", "fixture-only"), NullLogger<IdentityCenterSink>.Instance);
    }

    private static GroupMembership[] Edges(int count) =>
        [new("group-1", Enumerable.Range(0, count).Select(i => "member-" + i).ToArray())];

    [Fact]
    public async Task Later_successful_chunk_does_not_hide_earlier_failure_or_advance_checkpoint()
    {
        var handler = new SequenceHandler(call => call == 1
            ? new(HttpStatusCode.BadRequest) { Content = new StringContent("refused") }
            : Ok(1));
        var sink = Sink(handler);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => sink.EmitGroupMembershipsAsync("fixture", Edges(1001), default));
        Assert.Equal(2, handler.Calls);
        Assert.Contains("failedChunks=1", error.Message);
        Assert.Contains("edgesPersisted=1", error.Message);
        var checkpoints = new SyncCheckpointBuffer(); var saved = "prior";
        Assert.False(checkpoints.Offer(Guid.NewGuid(), new() { Token = "new" }, true, SyncStepDelta.Exception.Failed));
        await checkpoints.CommitAsync(true, (_, cursor) => { saved = cursor.Token; return Task.CompletedTask; }, default);
        Assert.Equal("prior", saved);
    }

    [Theory]
    [InlineData("{\"edgesPersisted\":0,\"membersResolved\":0,\"membersUnresolved\":1,\"groupsResolved\":1,\"groupsUnresolved\":0}")]
    [InlineData("{\"edgesPersisted\":0,\"membersResolved\":0,\"membersUnresolved\":0,\"groupsResolved\":0,\"groupsUnresolved\":1}")]
    [InlineData("invalid-json")]
    [InlineData("{}")]
    [InlineData("{\"edgesPersisted\":\"1\",\"membersResolved\":1,\"membersUnresolved\":0,\"groupsResolved\":1,\"groupsUnresolved\":0}")]
    [InlineData("{\"edgesPersisted\":-1,\"membersResolved\":1,\"membersUnresolved\":0,\"groupsResolved\":1,\"groupsUnresolved\":0}")]
    [InlineData("{\"edgesPersisted\":2,\"membersResolved\":1,\"membersUnresolved\":0,\"groupsResolved\":1,\"groupsUnresolved\":0}")]
    [InlineData("{\"edgesPersisted\":0,\"membersResolved\":0,\"membersUnresolved\":0,\"groupsResolved\":1,\"groupsUnresolved\":0}")]
    public async Task Unresolved_or_unreadable_success_response_is_an_incomplete_effect(string body)
    {
        var sink = Sink(new SequenceHandler(_ => new(HttpStatusCode.OK) { Content = new StringContent(body) }));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => sink.EmitGroupMembershipsAsync("fixture", Edges(1), default));
        Assert.Contains("incomplete", error.Message);
    }

    /// <summary>
    /// MEMBERSHIP-RECONCILE-01 (UC034-F19): once every chunk landed, the sink names the pushed groups (a group with no
    /// members included) and when the push began, so IC can mark removed the rows it did not refresh. A push with a
    /// failed chunk does not reconcile (its rows were not all refreshed), and a refused reconcile is not an incomplete push.
    /// </summary>
    [Fact]
    public async Task A_complete_push_reconciles_the_pushed_groups_and_a_failed_push_does_not()
    {
        var handler = new CapturingHandler(call => call <= 2 ? Ok(call == 1 ? 1000 : 1) : new(HttpStatusCode.OK) { Content = new StringContent("{\"groupsResolved\":2,\"groupsUnresolved\":0,\"membershipsRemoved\":3}") });
        var before = DateTime.UtcNow;
        var edges = new List<GroupMembership>(Edges(1001)) { new("group-empty", Array.Empty<string>()) };
        Assert.Equal(1001, await Sink(handler).EmitGroupMembershipsAsync("fixture", edges, default));
        Assert.Equal(3, handler.Calls);
        Assert.EndsWith("/api/objects/group-memberships/reconcile", handler.Urls[2]);
        using var doc = JsonDocument.Parse(handler.Bodies[2]);
        var groups = doc.RootElement.GetProperty("groupSourceUniqueIds").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Equal(new[] { "group-1", "group-empty" }, groups);
        var since = doc.RootElement.GetProperty("seenSinceUtc").GetDateTime();
        Assert.InRange(since, before.AddMinutes(-16), before.AddMinutes(-14));   // the push's start minus the window

        var failing = new CapturingHandler(call => call == 1 ? new(HttpStatusCode.BadRequest) { Content = new StringContent("refused") } : Ok(1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Sink(failing).EmitGroupMembershipsAsync("fixture", Edges(1001), default));
        Assert.Equal(2, failing.Calls);   // two chunks, no reconcile

        var refusedReconcile = new CapturingHandler(call => call == 1 ? Ok(1) : new(HttpStatusCode.NotFound));
        Assert.Equal(1, await Sink(refusedReconcile).EmitGroupMembershipsAsync("fixture", Edges(1), default));
        Assert.Equal(2, refusedReconcile.Calls);
    }

    /// <summary>
    /// GROUP-MEMBER-COVERAGE-01: IdentityCenter answers each bulk call with one result per entry; the sink adds up, per
    /// group and across the group's chunks, the members IdentityCenter does not hold and reports them with the size of
    /// the member list it read, so a member list there can say it is partial. An answer without per-entry results (an
    /// older IdentityCenter) reports no counts at all, never a partial tally.
    /// </summary>
    [Fact]
    public async Task A_complete_push_reports_each_groups_member_count_and_how_many_the_catalog_does_not_hold()
    {
        static HttpResponseMessage Chunk(int members, int unresolved) => new(HttpStatusCode.OK)
        {
            Content = new StringContent($"{{\"edgesPersisted\":{members - unresolved},\"membersResolved\":{members - unresolved},\"membersUnresolved\":{unresolved},\"groupsResolved\":1,\"groupsUnresolved\":0," +
                $"\"entries\":[{{\"groupSourceUniqueId\":\"group-1\",\"groupResolved\":true,\"membersResolved\":{members - unresolved},\"membersUnresolved\":{unresolved}}}]}}")
        };
        var handler = new CapturingHandler(call => call == 1 ? Chunk(1000, 600) : call == 2 ? Chunk(1, 1)
            : new(HttpStatusCode.OK) { Content = new StringContent("{\"groupsResolved\":2,\"groupsUnresolved\":0,\"membershipsRemoved\":0,\"memberCountsStored\":2}") });
        var edges = new List<GroupMembership>(Edges(1001)) { new("group-empty", Array.Empty<string>()) };
        var outcome = await Sink(handler).EmitGroupMembershipsAsync("fixture", edges, membersOutsideReadScopeExpected: true, default);
        Assert.Equal(new GroupMembershipOutcome(400, 601), outcome);
        using var doc = JsonDocument.Parse(handler.Bodies[2]);
        var counts = doc.RootElement.GetProperty("memberCounts").EnumerateArray()
            .Select(e => (e.GetProperty("groupSourceUniqueId").GetString()!, e.GetProperty("membersAtSource").GetInt32(), e.GetProperty("membersNotHeld").GetInt32())).ToList();
        Assert.Equal(new[] { ("group-1", 1001, 601), ("group-empty", 0, 0) }, counts);

        // No per-entry results in an answer: the reconcile still runs, with no counts.
        var older = new CapturingHandler(call => call == 1 ? Ok(1) : new(HttpStatusCode.OK) { Content = new StringContent("{\"groupsResolved\":1,\"groupsUnresolved\":0,\"membershipsRemoved\":0}") });
        Assert.Equal(1, await Sink(older).EmitGroupMembershipsAsync("fixture", Edges(1), default));
        using var olderDoc = JsonDocument.Parse(older.Bodies[1]);
        Assert.Equal(JsonValueKind.Null, olderDoc.RootElement.GetProperty("memberCounts").ValueKind);
    }

    /// <summary>
    /// REMOVAL-HOLD-01: the catalog keeps the memberships of a group that would lose too many at once and says how many
    /// groups it held; the sink reports that, and asks the catalog to let them go only when an administrator accepted.
    /// </summary>
    [Fact]
    public async Task The_reconcile_reports_groups_the_catalog_held_and_carries_an_accepted_removal()
    {
        static HttpResponseMessage Reconcile(int held) => new(HttpStatusCode.OK)
        {
            Content = new StringContent($"{{\"groupsResolved\":1,\"groupsUnresolved\":0,\"membershipsRemoved\":0,\"groupsHeld\":{held}}}")
        };
        var held = new CapturingHandler(call => call == 1 ? Ok(1) : Reconcile(1));
        var outcome = await Sink(held).EmitGroupMembershipsAsync("fixture", Edges(1), membersOutsideReadScopeExpected: false, default);
        Assert.Equal(1, outcome.GroupsHeld);
        using (var doc = JsonDocument.Parse(held.Bodies[1]))
            Assert.False(doc.RootElement.GetProperty("acceptLargeRemoval").GetBoolean());

        var accepted = new CapturingHandler(call => call == 1 ? Ok(1) : Reconcile(0));
        outcome = await Sink(accepted).EmitGroupMembershipsAsync("fixture", Edges(1), membersOutsideReadScopeExpected: false, default, acceptLargeRemoval: true);
        Assert.Equal(0, outcome.GroupsHeld);
        using (var doc = JsonDocument.Parse(accepted.Bodies[1]))
            Assert.True(doc.RootElement.GetProperty("acceptLargeRemoval").GetBoolean());
        // The percentage set on the Configuration page travels with the reconcile; without one the catalog uses its default.
        var withPercent = new CapturingHandler(call => call == 1 ? Ok(1) : Reconcile(0));
        await Sink(withPercent).EmitGroupMembershipsAsync("fixture", Edges(1), membersOutsideReadScopeExpected: false, default, membershipRemovalPercent: 25);
        using (var doc = JsonDocument.Parse(withPercent.Bodies[1]))
            Assert.Equal(25, doc.RootElement.GetProperty("maxRemovalPercent").GetInt32());
        using (var doc = JsonDocument.Parse(held.Bodies[1]))
            Assert.True(!doc.RootElement.TryGetProperty("maxRemovalPercent", out var none) || none.ValueKind == JsonValueKind.Null);
        // An incomplete push (a member the catalog does not hold) still says what the reconcile held.
        var heldAndIncomplete = new CapturingHandler(call => call == 1
            ? new(HttpStatusCode.OK) { Content = new StringContent("{\"edgesPersisted\":0,\"membersResolved\":0,\"membersUnresolved\":1,\"groupsResolved\":1,\"groupsUnresolved\":0}") }
            : Reconcile(2));
        var incomplete = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Sink(heldAndIncomplete).EmitGroupMembershipsAsync("fixture", Edges(1), membersOutsideReadScopeExpected: false, default));
        Assert.Equal(2, incomplete.Data[GroupMembershipOutcome.GroupsHeldDataKey]);
        Assert.Equal("memberships of group", Conduit.Sync.Orchestration.RemovalHold.MembershipsOf("group"));
        Assert.Contains("memberships of group", Conduit.Sync.Orchestration.RemovalHold.HeldClassesIn(new[] { "    Tombstoning HELD (class 'memberships of group'): 2 group(s) would lose ..." }));
    }

    [Fact]
    public async Task Complete_chunks_return_the_persisted_count_and_people_target_remains_unsupported_noop()
    {
        var handler = new SequenceHandler(call => Ok(call == 1 ? 1000 : 1));
        Assert.Equal(1001, await Sink(handler).EmitGroupMembershipsAsync("fixture", Edges(1001), default));
        Assert.Equal(3, handler.Calls);   // two chunks and the reconcile (MEMBERSHIP-RECONCILE-01)
        var unsupported = new SequenceHandler(_ => throw new InvalidOperationException("No request is permitted."));
        Assert.Equal(0, await Sink(unsupported, "Identities").EmitGroupMembershipsAsync("fixture", Edges(1), default));
        Assert.Equal(0, unsupported.Calls);
    }

    [Fact]
    public async Task Duplicate_resolved_members_can_acknowledge_one_distinct_persisted_edge()
    {
        var handler = new SequenceHandler(_ => new(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"edgesPersisted\":1,\"membersResolved\":2,\"membersUnresolved\":0,\"groupsResolved\":1,\"groupsUnresolved\":0}")
        });
        Assert.Equal(1, await Sink(handler).EmitGroupMembershipsAsync("fixture",
            [new("group-1", new[] { "member-1", "member-1" })], default));
    }

    [Fact]
    public async Task Cancellation_is_preserved()
    {
        var sink = Sink(new SequenceHandler(_ => throw new OperationCanceledException()));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sink.EmitGroupMembershipsAsync("fixture", Edges(1), default));
    }

    /// <summary>
    /// A project that reads accounts from chosen containers and groups from more of the directory has groups naming
    /// members it never reads. Told so, the push leaves those pairs out, counts them and succeeds; not told, the same
    /// answer stays an incomplete effect (Jacob's first Granite read, 2026-11-24: 40,022 such pairs, one failed step).
    /// </summary>
    [Fact]
    public async Task Members_outside_the_read_scope_are_counted_not_failed_only_when_the_project_is_narrowed()
    {
        const string body = "{\"edgesPersisted\":2,\"membersResolved\":2,\"membersUnresolved\":3,\"groupsResolved\":1,\"groupsUnresolved\":0}";
        HttpResponseMessage Answer(int _) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

        var outcome = await Sink(new SequenceHandler(Answer)).EmitGroupMembershipsAsync("fixture", Edges(5), membersOutsideReadScopeExpected: true, default);
        Assert.Equal(2, outcome.EdgesPersisted);
        Assert.Equal(3, outcome.MembersNotHeld);

        var strict = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Sink(new SequenceHandler(Answer)).EmitGroupMembershipsAsync("fixture", Edges(5), membersOutsideReadScopeExpected: false, default));
        Assert.Contains("membersUnresolved=3", strict.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Sink(new SequenceHandler(Answer)).EmitGroupMembershipsAsync("fixture", Edges(5), default));
    }

    [Fact]
    public async Task A_group_the_sink_does_not_hold_and_a_failed_chunk_stay_failures_in_a_narrowed_project()
    {
        const string noGroup = "{\"edgesPersisted\":0,\"membersResolved\":0,\"membersUnresolved\":0,\"groupsResolved\":0,\"groupsUnresolved\":1}";
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Sink(new SequenceHandler(_ => new(HttpStatusCode.OK) { Content = new StringContent(noGroup) }))
                .EmitGroupMembershipsAsync("fixture", Edges(1), membersOutsideReadScopeExpected: true, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Sink(new SequenceHandler(_ => new(HttpStatusCode.InternalServerError)))
                .EmitGroupMembershipsAsync("fixture", Edges(1), membersOutsideReadScopeExpected: true, default));
    }

    /// <summary>
    /// EMPTY-GROUP-RECONCILE-01 (UC040-F59): a run whose groups all read empty uploads no members and still names the
    /// groups in one reconcile, each with a count of zero, so the members they lost are removed on the other side.
    /// </summary>
    [Fact]
    public async Task Groups_read_with_no_members_are_reconciled_with_a_count_of_zero_and_nothing_is_uploaded()
    {
        var handler = new CapturingHandler(_ => new(HttpStatusCode.OK) { Content = new StringContent("{\"groupsResolved\":2,\"groupsUnresolved\":0,\"membershipsRemoved\":3,\"memberCountsStored\":2}") });
        var groups = new GroupMembership[] { new("group-a", Array.Empty<string>()), new("group-b", Array.Empty<string>()) };
        var outcome = await Sink(handler).EmitGroupMembershipsAsync("fixture", groups, membersOutsideReadScopeExpected: false, default);
        Assert.Equal(new GroupMembershipOutcome(0, 0), outcome);
        Assert.Equal(1, handler.Calls);
        Assert.EndsWith("/api/objects/group-memberships/reconcile", handler.Urls[0]);
        using var doc = JsonDocument.Parse(handler.Bodies[0]);
        Assert.Equal(new[] { "group-a", "group-b" }, doc.RootElement.GetProperty("groupSourceUniqueIds").EnumerateArray().Select(e => e.GetString()!).ToArray());
        Assert.Equal(new[] { ("group-a", 0, 0), ("group-b", 0, 0) }, doc.RootElement.GetProperty("memberCounts").EnumerateArray()
            .Select(e => (e.GetProperty("groupSourceUniqueId").GetString()!, e.GetProperty("membersAtSource").GetInt32(), e.GetProperty("membersNotHeld").GetInt32())).ToArray());
    }

    [Theory]
    [InlineData(3, false, true)]    // a list with members always goes
    [InlineData(0, true, true)]     // the directory source always reads the list: no value is no members
    [InlineData(0, false, false)]   // any other source: an empty list is what a refused roster call looks like too
    public void An_empty_member_list_goes_to_the_sink_only_from_a_source_that_always_reads_it(int members, bool alwaysReads, bool goes) =>
        Assert.Equal(goes, MemberScopeRule.MemberListGoesToSink(members, alwaysReads));

    [Theory]
    [InlineData(5, 5, true)]     // every group empty: what an account that may not read member lists is told
    [InlineData(200, 200, true)]
    [InlineData(4, 4, false)]    // too few to tell
    [InlineData(200, 199, false)]
    [InlineData(0, 0, false)]
    public void Every_group_empty_is_held_back_and_said(int read, int empty, bool suspect)
    {
        Assert.Equal(suspect, MemberScopeRule.AllEmptyIsSuspect(read, empty));
        Assert.Contains("no membership was removed", MemberScopeRule.AllEmptyHeldLine(7));
    }

    [Fact]
    public void The_rule_and_its_run_log_line()
    {
        Assert.False(MemberScopeRule.MembersOutsideReadScopeExpected(0));
        Assert.True(MemberScopeRule.MembersOutsideReadScopeExpected(2));
        Assert.Null(MemberScopeRule.LeftOutLine(0));
        var line = MemberScopeRule.LeftOutLine(40022);
        Assert.Contains("left out 40022 membership(s)", line);
        Assert.Contains("not a failure", line);
    }

    private static HttpResponseMessage Ok(int count) => new(HttpStatusCode.OK)
    {
        Content = new StringContent($"{{\"edgesPersisted\":{count},\"membersResolved\":{count},\"membersUnresolved\":0,\"groupsResolved\":1,\"groupsUnresolved\":0}}")
    };

    private sealed class SequenceHandler(Func<int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(respond(++Calls));
    }

    private sealed class CapturingHandler(Func<int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public List<string> Urls { get; } = new();
        public List<string> Bodies { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Urls.Add(request.RequestUri?.ToString() ?? string.Empty);
            Bodies.Add(request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(ct));
            return respond(Calls);
        }
    }
}
