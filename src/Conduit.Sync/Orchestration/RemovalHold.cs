using Microsoft.Extensions.Configuration;

namespace Conduit.Sync.Orchestration;

/// <summary>
/// REMOVAL-HOLD-01 (Jacob 2026-12-25: "we need to have some sort of catch so that we don't just wipe out records if
/// we can't get / see them in sync temporarily"). A complete read that suddenly does not see a large part of a class
/// is far more often a read that went wrong (a permission or scope lost for a while, a filter changed, records
/// re-keyed) than that many real departures. Reporting them gone sets off the catalog's lifecycle: accounts go
/// inactive, a person left with no active account is disabled, and with the deprovisioning policy on, terminated, which
/// starts the Leaver workflow on the real directory.
///
/// So one run reports at most <see cref="Limit"/> records of a class gone: max(<see cref="PartitionGroupFinalizer.MinimumDeleteCap"/>,
/// <see cref="MaxPercentKey"/>% of the records it held before). More than that is HELD: nothing is reported gone and
/// nothing is forgotten, and the comparison repeats on every run. A blip heals by itself on the next good read. When
/// the records really are gone, an administrator runs the project by hand and accepts the removal (<see cref="AcceptTriggerFor"/>):
/// for that one run, and only for the classes the previous run held (<see cref="HeldClassesIn"/>), so an unexpected
/// disappearance in another class on the same run is still held. The run's trigger names the person. The same formula
/// the split read has used since UC017-F47 (<see cref="PartitionGroupFinalizer.DeleteCap"/>); its percentage is set
/// apart (<see cref="MaxPercentKey"/> here, Sync:PartitionDeleteMaxPercent there).
///
/// Not held: a record the SOURCE itself says was deleted (a delta's removed marker). That is a statement, not an
/// absence.
/// </summary>
public static class RemovalHold
{
    public const string MaxPercentKey = "Sync:DeleteMaxPercent";
    public const int DefaultMaxPercent = 10;

    /// <summary>The trigger of a manual run on which an administrator accepted a held removal; followed by ":" and who.</summary>
    public const string AcceptTrigger = "ManualAcceptRemovals";

    /// <summary>How a held class is named in the run log; read back by <see cref="HeldClassesIn"/>.</summary>
    public const string HeldLinePrefix = "Tombstoning HELD (class '";

    /// <summary>
    /// The name a held membership removal goes by in the run log (and in the Run dialog), for the groups of
    /// <paramref name="objectClass"/>: one run may remove at most max(5, <see cref="StoredMembershipPercentKey"/>% of a
    /// group's members) of it, more is held on the catalog's side and accepted the same way as a class.
    /// </summary>
    public static string MembershipsOf(string objectClass) => "memberships of " + objectClass;

    /// <summary>The trigger that accepts, naming the person (kept to letters, digits and @ . _ -, within the trigger's 100 characters).</summary>
    public static string AcceptTriggerFor(string? person)
    {
        var who = new string((person ?? string.Empty).Where(c => char.IsLetterOrDigit(c) || c is '@' or '.' or '_' or '-').Take(60).ToArray());
        return who.Length == 0 ? AcceptTrigger : string.Concat(AcceptTrigger, ":", who);
    }

    /// <summary>The classes the given run-log lines say were held. Used for the accepting run, and to show the administrator what they accept.</summary>
    public static IReadOnlySet<string> HeldClassesIn(IEnumerable<string?> messages)
    {
        var held = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var message in messages)
        {
            if (message is null) continue;
            var at = message.IndexOf(HeldLinePrefix, StringComparison.Ordinal);
            if (at < 0) continue;
            var start = at + HeldLinePrefix.Length;
            var end = message.IndexOf("')", start, StringComparison.Ordinal);
            if (end > start) held.Add(message[start..end]);
        }
        return held;
    }

    /// <summary>
    /// The percentage an administrator set on the Configuration page (SystemConfiguration table) for records of a
    /// class. Wins over <see cref="MaxPercentKey"/> in the server's settings file.
    /// </summary>
    public const string StoredRecordPercentKey = "Sync.RemovalHold.RecordPercent";

    /// <summary>The percentage of a group's active members one run may remove; sent to the catalog with each reconcile.</summary>
    public const string StoredMembershipPercentKey = "Sync.RemovalHold.MembershipPercent";

    /// <summary>Who last changed the two percentages on the Configuration page, and when.</summary>
    public const string StoredLastChangeKey = "Sync.RemovalHold.LastChange";

    /// <summary>The configured percentage, or <see cref="DefaultMaxPercent"/> when missing or outside 1-100.</summary>
    public static int MaxPercent(IConfiguration? config) =>
        int.TryParse(config?[MaxPercentKey], out var p) && p is >= 1 and <= 100 ? p : DefaultMaxPercent;

    /// <summary>A stored percentage when it is a whole number from 1 to 100; otherwise null (not set, or not usable).</summary>
    public static int? ParseStoredPercent(string? stored) =>
        int.TryParse(stored?.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var p)
        && p is >= 1 and <= 100 ? p : null;

    /// <summary>
    /// The percentage for records: the one set on the Configuration page, else the settings file's, else
    /// <see cref="DefaultMaxPercent"/>.
    /// </summary>
    public static int RecordPercent(string? stored, IConfiguration? config) => ParseStoredPercent(stored) ?? MaxPercent(config);

    /// <summary>The percentage for group members: the one set on the Configuration page, else <see cref="DefaultMaxPercent"/>.</summary>
    public static int MembershipPercent(string? stored) => ParseStoredPercent(stored) ?? DefaultMaxPercent;

    /// <summary>How many of <paramref name="priorCount"/> earlier records one run may report gone.</summary>
    public static int Limit(int priorCount, int percent) => PartitionGroupFinalizer.DeleteCap(priorCount, percent);

    /// <summary>True for the trigger that accepts (alone, or followed by ":" and who); case-sensitive, so no other trigger reads as one.</summary>
    public static bool Accepted(string? triggeredBy) =>
        triggeredBy is not null
        && (string.Equals(triggeredBy, AcceptTrigger, StringComparison.Ordinal)
            || triggeredBy.StartsWith(AcceptTrigger + ":", StringComparison.Ordinal));
}
