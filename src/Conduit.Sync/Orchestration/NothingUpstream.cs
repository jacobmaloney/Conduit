using System.Collections.Generic;

namespace Conduit.Sync.Orchestration;

/// <summary>
/// NOTHING-UPSTREAM-01: what a run's log says when a step has no records from the Mapping step before it. A missing
/// Mapping step (null) is a fault in the workflow; a Mapping step that read nothing (empty) is an ordinary run.
/// </summary>
public static class NothingUpstream
{
    public static string Level<T>(IReadOnlyCollection<T>? lastBatch) => lastBatch is null ? "Warning" : "Info";

    public static string Say<T>(string step, IReadOnlyCollection<T>? lastBatch) => lastBatch is null
        ? $"{step} has no Mapping step before it in this workflow, so it has nothing to work on. Skipped."
        : $"{step}: the Mapping step before it read nothing this run, so there is nothing to work on.";
}
