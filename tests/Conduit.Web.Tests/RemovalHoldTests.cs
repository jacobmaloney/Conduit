using System.Runtime.CompilerServices;
using Conduit.Sync.Orchestration;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>
/// REMOVAL-HOLD-01: one run reports at most max(5, 10% of the class's earlier records) gone; more is held until the
/// records come back or an administrator accepts the removal on a manual run.
/// </summary>
public class RemovalHoldTests
{
    private static IConfiguration Config(string? percent) => new ConfigurationBuilder()
        .AddInMemoryCollection(percent is null ? new Dictionary<string, string?>() : new Dictionary<string, string?> { [RemovalHold.MaxPercentKey] = percent })
        .Build();

    [Theory]
    [InlineData(null, 10)]
    [InlineData("25", 25)]
    [InlineData("0", 10)]      // out of range: the default, never "no limit"
    [InlineData("101", 10)]
    [InlineData("-5", 10)]
    [InlineData("ten", 10)]
    public void The_limit_is_the_configured_percentage_or_ten(string? configured, int expected) =>
        Assert.Equal(expected, RemovalHold.MaxPercent(Config(configured)));

    /// <summary>
    /// The percentage set on the Configuration page wins over the settings file; one not set, or not a whole number
    /// from 1 to 100, falls back to the file's and then to 10. Members of a group have only the page's value or 10.
    /// </summary>
    [Theory]
    [InlineData(null, null, 10, 10)]
    [InlineData(null, "25", 25, 10)]
    [InlineData("30", "25", 30, 30)]
    [InlineData("100", null, 100, 100)]
    [InlineData("0", "25", 25, 10)]     // out of range: never "no limit"
    [InlineData("101", null, 10, 10)]
    [InlineData("-5", null, 10, 10)]
    [InlineData("1.5", null, 10, 10)]
    [InlineData(" 20 ", null, 20, 20)]
    [InlineData("", "25", 25, 10)]
    public void A_percentage_set_on_the_page_wins_and_a_bad_one_falls_back(string? stored, string? file, int records, int members)
    {
        Assert.Equal(records, RemovalHold.RecordPercent(stored, Config(file)));
        Assert.Equal(members, RemovalHold.MembershipPercent(stored));
    }

    /// <summary>The page and the run read the same keys; a renamed key would silently stop the page's setting applying.</summary>
    [Fact]
    public void The_page_and_the_run_read_the_same_stored_keys()
    {
        var page = Source(Path.Combine("src", "Conduit.Web", "Services", "RemovalHoldSettings.cs"));
        var engine = Source(Path.Combine("src", "Conduit.Sync", "Orchestration", "SyncProjectOrchestrator.cs"));
        foreach (var key in new[] { "RemovalHold.StoredRecordPercentKey", "RemovalHold.StoredMembershipPercentKey" })
        {
            Assert.Contains(key, page, StringComparison.Ordinal);
            Assert.Contains(key, engine, StringComparison.Ordinal);
        }
        Assert.Contains("membershipRemovalPercent: membershipPercent", engine, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, 5)]         // a class that held nothing may still lose its floor
    [InlineData(1, 5)]         // a one-record class may lose its one record
    [InlineData(50, 5)]
    [InlineData(51, 6)]        // 10% rounded up
    [InlineData(460, 46)]      // the lab's secure score controls, all re-keyed on 2026-12-20: 460 > 46, held
    [InlineData(2852, 286)]
    public void A_run_may_report_at_most_five_or_a_tenth_of_the_class_gone(int prior, int limit) =>
        Assert.Equal(limit, RemovalHold.Limit(prior, RemovalHold.DefaultMaxPercent));

    [Fact]
    public void It_is_the_limit_the_split_read_has_always_used()
    {
        foreach (var prior in new[] { 0, 7, 49, 51, 999, 12345 })
            Assert.Equal(PartitionGroupFinalizer.DeleteCap(prior, 10), RemovalHold.Limit(prior, 10));
    }

    [Theory]
    [InlineData("ManualAcceptRemovals", true)]
    [InlineData("ManualAcceptRemovals:mary.jones@example.com", true)]
    [InlineData("ManualAcceptRemovalsX", false)]
    [InlineData("Manual:ManualAcceptRemovals", false)]   // what the API makes of a caller named so
    [InlineData("IdentityCenter:ManualAcceptRemovals", false)]
    [InlineData("Manual", false)]
    [InlineData("ManualFull", false)]
    [InlineData("Scheduled", false)]
    [InlineData("manualacceptremovals", false)]   // the one exact trigger the Run dialog sends
    [InlineData(null, false)]
    public void Only_an_administrators_accepting_manual_run_lets_a_large_removal_through(string? trigger, bool accepted) =>
        Assert.Equal(accepted, RemovalHold.Accepted(trigger));

    [Theory]
    [InlineData("mary.jones@example.com", "ManualAcceptRemovals:mary.jones@example.com")]
    [InlineData("DOMAIN\\mjones", "ManualAcceptRemovals:DOMAINmjones")]
    [InlineData("  ", "ManualAcceptRemovals")]
    [InlineData(null, "ManualAcceptRemovals")]
    public void The_accepting_trigger_names_the_person_and_still_reads_as_accepting(string? person, string trigger)
    {
        Assert.Equal(trigger, RemovalHold.AcceptTriggerFor(person));
        Assert.True(RemovalHold.Accepted(RemovalHold.AcceptTriggerFor(person)));
        // Within the run's trigger column (100 characters), whoever it is.
        Assert.True(RemovalHold.AcceptTriggerFor(new string('a', 500)).Length <= 100);
    }

    [Fact]
    public void Only_the_classes_the_last_run_held_are_accepted()
    {
        var lines = new[]
        {
            "    Tombstoning HELD (class 'graph.securescorecontrols'): 460 of 460 earlier record(s) were not seen, over the limit of 46 ...",
            "    Tombstoning HELD (class 'User'): 900 of 2000 earlier record(s) were not seen ...",
            "    Tombstoning (class 'group'): complete read detected 3 disappeared record(s) of 329 prior; emitting ...",
            null,
            "    Tombstoning HELD (class '"   // cut short: names nothing
        };
        var held = RemovalHold.HeldClassesIn(lines);
        Assert.Equal(2, held.Count);
        Assert.Contains("graph.securescorecontrols", held);
        Assert.Contains("user", held);          // the engine's class names differ in case only
        Assert.DoesNotContain("group", held);
        // The engine writes exactly what it reads back.
        var engine = Source("src/Conduit.Sync/Orchestration/SyncProjectOrchestrator.cs");
        Assert.Contains("$\"    Tombstoning HELD (class '{objectClass}'):", engine);
        Assert.Equal("Tombstoning HELD (class '", RemovalHold.HeldLinePrefix);
        Assert.Contains("\"%Tombstoning HELD (class '%\"", Source("src/Conduit.DataAccess/Repositories/SyncRunRepository.cs"));
    }

    [Fact]
    public void The_whole_read_path_holds_before_it_emits_and_counts_the_hold()
    {
        var engine = Source("src/Conduit.Sync/Orchestration/SyncProjectOrchestrator.cs").Replace("\r\n", "\n");
        // The hold sits between "nothing disappeared" and the emission, so a held class reaches no sink.
        var none = engine.IndexOf("complete read, no disappeared records. Nothing to delete.", StringComparison.Ordinal);
        var hold = engine.IndexOf("else if (await HoldLargeRemovalAsync(run, objectClass, disappeared, priorIdsForDelete.Count - notSpokenFor,\n                             ctx.AcceptedClasses?.Contains(objectClass) == true))", StringComparison.Ordinal);
        var emit = engine.IndexOf("var emit = acceptedHere && tombstoneSink is IAcceptedRemovalTombstoneSink acceptingSink\n                            ? await acceptingSink.EmitAcceptedTombstonesAsync(icUpsertSource, disappeared, ct)\n                            : await tombstoneSink.EmitTombstonesAsync(icUpsertSource, disappeared, ct);", StringComparison.Ordinal);
        // Only the accepted class passes the sink's own cap; a source's own "deleted" never does.
        Assert.Contains("var acceptedHere = ctx.AcceptedClasses?.Contains(objectClass) == true;", engine);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(engine, "EmitAcceptedTombstonesAsync"));
        Assert.True(none > 0 && none < hold && hold < emit);
        Assert.Contains("ctx.AcceptedClasses?.Contains(objectClass) == true))\n                {\n                    // REMOVAL-HOLD-01: held, not failed: but the run says it did not finish its work, so it is seen.\n                    failed++;\n                }", engine);
        // Accepted only from the run's own trigger, only for the classes the previous run held, for both kinds of run.
        Assert.Contains("if (RemovalHold.Accepted(run.TriggeredBy))\n            {\n                acceptedClasses = RemovalHold.HeldClassesIn(await _runRepo.GetHeldLinesOfLatestRunAsync(project.Id, run.Id));", engine);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(engine, System.Text.RegularExpressions.Regex.Escape("checkpoints, partition, group, acceptedClasses);")).Count);
        var helper = engine[engine.IndexOf("private async Task<bool> HoldLargeRemovalAsync(", StringComparison.Ordinal)..];
        helper = helper[..helper.IndexOf("/// <summary>What a single step returns.", StringComparison.Ordinal)];
        Assert.Contains("var limit = RemovalHold.Limit(priorCount, percent);", helper);
        Assert.Contains("if (disappeared.Count <= limit) return false;", helper);
        Assert.Contains("Tombstoning HELD", helper);
        // A source's own "deleted" is a statement, not an absence: that path is not held.
        var declared = engine[engine.IndexOf("if (sourceTombstoneIds.Count > 0)", StringComparison.Ordinal)..];
        Assert.DoesNotContain("HoldLargeRemovalAsync", declared[..declared.IndexOf("EmitTombstonesAsync(icUpsertSource, sourceTombstoneIds", StringComparison.Ordinal)]);
    }

    [Fact]
    public void The_Run_dialog_accepts_for_one_run_only()
    {
        var page = Source("src/Conduit.Web/Pages/Sync/SyncProjects.razor").Replace("\r\n", "\n");
        Assert.Contains("<input class=\"icb-form-checkbox\" type=\"checkbox\" id=\"acceptLargeRemoval\" @bind=\"acceptLargeRemoval\" />", page);
        Assert.DoesNotContain("BrandCheckboxField", page);
        // Read once and cleared, before the run starts, and cleared on cancel.
        Assert.Contains("var accept = acceptLargeRemoval && heldClasses.Count > 0;\n        acceptLargeRemoval = false;", page);
        Assert.Contains("showRunConfirmModal = false;\n        acceptLargeRemoval = false;\n    }", page);
        Assert.Contains("accept ? Conduit.Sync.Orchestration.RemovalHold.AcceptTriggerFor(acceptedBy) : \"Manual\"", page);
        // Offered only when the last run held something, and the run names who accepted.
        Assert.Contains("@if (heldClasses.Count > 0)", page);
        Assert.Contains("var accept = acceptLargeRemoval && heldClasses.Count > 0;", page);
        Assert.Contains("(await AuthState.GetAuthenticationStateAsync()).User.Identity?.Name", page);
        // On this page, only the Run dialog sends the accepting trigger.
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(page, "RemovalHold\\.AcceptTrigger"));
        // Nowhere else in the product makes it.
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(ThisFile())!, "..", "..", "src"));
        var makers = Directory.GetFiles(root, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".razor", StringComparison.Ordinal))
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar) && !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar))
            .Where(f => File.ReadAllText(f).Contains("AcceptTrigger", StringComparison.Ordinal))
            .Select(Path.GetFileName).OrderBy(n => n).ToList();
        Assert.Equal(new[] { "RemovalHold.cs", "SyncProjects.razor" }, makers);
    }

    [Fact]
    public void A_full_sync_keeps_the_list_of_earlier_records_so_a_held_removal_is_not_forgotten()
    {
        var repo = Source("src/Conduit.DataAccess/Repositories/SyncProjectRepository.cs").Replace("\r\n", "\n");
        var reset = repo[repo.IndexOf("public async Task ResetForFullSyncAsync(", StringComparison.Ordinal)..];
        reset = reset[..reset.IndexOf("tx.Commit();", StringComparison.Ordinal)];
        Assert.DoesNotContain("DELETE FROM SinkRecordHashes", reset);
        Assert.Contains("UPDATE SinkRecordHashes SET ContentHash = '--------------------------------------------'", reset);
        // The same untrusted fingerprint the rest of the product writes.
        Assert.Equal("--------------------------------------------", Conduit.DataAccess.Repositories.SinkRecordHashRepository.NotTrusted);
    }

    private static string ThisFile([CallerFilePath] string thisFile = "") => thisFile;

    private static string Source(string relative, [CallerFilePath] string thisFile = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relative));
}
