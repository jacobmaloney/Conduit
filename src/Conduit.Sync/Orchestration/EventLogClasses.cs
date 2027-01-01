using System;

namespace Conduit.Sync.Orchestration;

/// <summary>
/// EVENT-LOG-NO-REMOVAL-01: the object classes that are logs of events read over a window of days. Their records are
/// never edited and leave the source only by ageing out of that window, so a record that a read no longer returns has
/// not been removed from anything: it is kept at the sink, and no removal is computed, held or reported for the class.
/// </summary>
public static class EventLogClasses
{
    /// <summary>True for a class whose records age out of the source's window (sign-ins, the directory audit log).</summary>
    public static bool AgesOutAtSource(string? objectClass) =>
        string.Equals(objectClass, "signinlog", StringComparison.OrdinalIgnoreCase)
        || string.Equals(objectClass, "directoryaudit", StringComparison.OrdinalIgnoreCase);
}
