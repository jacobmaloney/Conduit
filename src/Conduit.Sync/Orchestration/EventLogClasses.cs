using System;
using System.Collections.Generic;

namespace Conduit.Sync.Orchestration;

/// <summary>
/// EVENT-LOG-NO-REMOVAL-01: the object classes that are logs or feeds of dated entries. Their records are never
/// edited by the tenant and leave the source only by ageing out of the window it keeps, so a record that a read no
/// longer returns has not been removed from anything: it is kept at the sink, and no removal is computed, held or
/// reported for the class.
/// </summary>
public static class EventLogClasses
{
    private static readonly HashSet<string> Classes = new(StringComparer.OrdinalIgnoreCase)
    {
        "signinlog",                  // sign-ins, a window of days
        "directoryaudit",             // the directory audit log, the same window
        // EVENT-LOG-NO-REMOVAL-02 (2027-01-02): with the audit log fixed, the daily tenant sync ended partial on the
        // next feed of the kind (55 of 373 Message center posts "not seen"). These are what Microsoft publishes and
        // retires on its own schedule, and dated security records kept for a retention period:
        "graph.messagecenter",        // Message center posts
        "graph.serviceissues",        // service incidents and advisories
        "graph.securityalerts",       // security alerts
        "graph.securityincidents",    // security incidents
        "graph.securescores",         // Secure Score history, one entry a day
    };

    /// <summary>True for a class whose records age out of the source's window rather than being removed.</summary>
    public static bool AgesOutAtSource(string? objectClass) => objectClass is not null && Classes.Contains(objectClass);
}
