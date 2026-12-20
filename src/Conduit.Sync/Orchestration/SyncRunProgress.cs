namespace Conduit.Sync.Orchestration;

/// <summary>Counts and completion policy shared by normal and exceptional step exits.</summary>
public readonly record struct SyncStepDelta(int Read, int Created, int Updated, int Skipped, int Failed, int Other)
{
    public static SyncStepDelta Exception => new(0, 0, 0, 0, 1, 0);
}

public sealed record SyncRunCompletion(string Status, string? ErrorMessage);

public sealed class SyncRunProgress
{
    /// <summary>
    /// SPLIT-ENUM-01 (the first walk, 2026-11-10: CN=Keys, CN=System and three more built-in containers failed the
    /// run by the zero-record rule): a container read is one part of a directory, and an empty container is an ordinary
    /// part, not a misread source. Set for a partition run; the zero-record rule then does not apply.
    /// </summary>
    public bool PartialRead { get; init; }

    public int Read { get; private set; }
    public int Created { get; private set; }
    public int Updated { get; private set; }
    public int Skipped { get; private set; }
    public int Failed { get; private set; }
    public int FailedSteps { get; private set; }
    public int SucceededSteps { get; private set; }
    /// <summary>
    /// PARTIAL-RUN-01 (Granite day 4, 2026-11-06: IdentityCenter refused 3 of 195 rows by name and the run said Failed):
    /// steps where some objects failed and others were written or kept.
    /// </summary>
    public int PartialSteps { get; private set; }
    private bool _anyMapping, _anyStep, _incremental;
    private string? _firstError;

    public void Add(SyncStepDelta delta, bool isMapping, bool wasIncremental, string? failureReason)
    {
        Read += delta.Read;
        Created += delta.Created;
        Updated += delta.Updated;
        Skipped += delta.Skipped;
        Failed += delta.Failed;
        _anyStep = true;
        _anyMapping |= isMapping;
        _incremental |= wasIncremental;
        if (delta.Failed > 0 && delta.Created + delta.Updated + delta.Skipped > 0)
        {
            PartialSteps++;
            _firstError ??= failureReason;
        }
        else if (delta.Failed > 0)
        {
            FailedSteps++;
            _firstError ??= failureReason;
        }
        else if (delta.Read > 0 || delta.Created > 0 || delta.Updated > 0)
            SucceededSteps++;
    }

    public SyncRunCompletion Complete()
    {
        if (FailedSteps > 0)
            return new(SucceededSteps + PartialSteps > 0 ? "PartialSuccess" : "Failed", _firstError);
        if (PartialSteps > 0)
            return new("PartialSuccess", _firstError);
        if (_anyMapping && Read == 0 && !_incremental && !PartialRead)
            return new("Failed", "Source enumeration returned 0 objects. Check the connection credential, BaseDN, and LDAP filter — a truthful 0-record run is treated as a failure to avoid a silent green success.");
        if (!_anyStep)
            return new("Failed", "No workflow steps executed — the project has no enabled Mapping step. Nothing was synced.");
        // UNRUNNABLE-STEP-01: steps ran, but none read, wrote or failed anything — every one was skipped. That is not a
        // success a person can trust; say so.
        if (SucceededSteps == 0 && Read == 0 && Created == 0 && Updated == 0 && !_incremental && !PartialRead)
            return new("Failed", "Every step of this run was skipped, so nothing was read or written. The run log says why each step was skipped.");
        return new("Succeeded", null);
    }
}
