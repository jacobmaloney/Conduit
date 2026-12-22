using Conduit.Core.SyncModels;

namespace Conduit.Web.Services;

/// <summary>
/// Auto-fill that keeps what is there: the suggested rows a mapping does not have yet, appended after the rows it
/// has. A suggested row is left out when the mapping already writes that target attribute (the operator's row wins,
/// whatever its source), so a target is never mapped twice. Used by a step's Auto-Fill and by the project form's.
/// </summary>
public static class MappingAutoFill
{
    /// <summary>The rows of <paramref name="suggested"/> to append to <paramref name="existing"/>, in the suggested order, with their sort order set to follow it.</summary>
    public static List<AttributeMapping> MissingFrom(IReadOnlyCollection<AttributeMapping> existing, IEnumerable<AttributeMapping> suggested)
    {
        var targets = new HashSet<string>(
            existing.Select(m => m.SinkAttribute ?? string.Empty).Where(t => !string.IsNullOrWhiteSpace(t)),
            StringComparer.OrdinalIgnoreCase);
        var next = existing.Count == 0 ? 0 : existing.Max(m => m.SortOrder) + 1;
        var added = new List<AttributeMapping>();
        foreach (var row in suggested)
        {
            if (string.IsNullOrWhiteSpace(row.SinkAttribute) || !targets.Add(row.SinkAttribute)) continue;
            row.SortOrder = next++;
            added.Add(row);
        }
        return added;
    }

    /// <summary>
    /// STEP-TEMPLATE-GAINED-01 (IdentityCenter UC040-F70): what the template for a step's class holds that the step does
    /// not map, in words for the operator; null when there is nothing. Names at most five targets, then counts the rest.
    /// It states a difference, not a fault: a row removed on purpose is listed too.
    /// </summary>
    public static string? GainedNote(IReadOnlyList<string> unmappedTargets, string objectClass)
    {
        if (unmappedTargets.Count == 0) return null;
        var named = string.Join(", ", unmappedTargets.Take(5));
        var rest = unmappedTargets.Count - 5;
        return string.Concat(
            "The template for ", objectClass, unmappedTargets.Count == 1 ? " has 1 attribute this step does not map: " : string.Concat(" has ", unmappedTargets.Count, " attributes this step does not map: "),
            named, rest > 0 ? string.Concat(" and ", rest, " more") : string.Empty,
            ". Auto-Fill Mappings, then Add new rows only, adds them.");
    }

    /// <summary>What "Add new rows only" did, in words for the operator: how many rows it appended, and that nothing is kept until the project is saved.</summary>
    public static string AddedNote(int added) => added switch
    {
        0 => "This step already maps every attribute of the template; nothing was added.",
        1 => "Added 1 mapping the step did not have. Save changes to keep it.",
        _ => $"Added {added} mappings the step did not have. Save changes to keep them."
    };

    /// <summary>
    /// MAP-ALL-STEPS-ADD-01: what "Auto-map all steps" did, for the operator. <paramref name="unread"/> counts steps
    /// whose source could not say which attributes the class has, so they got the template's rows only.
    /// </summary>
    public static string AllStepsNote(int steps, int rows, int noTemplate, int unread, bool addedOnly)
    {
        var did = steps == 0
            ? (addedOnly ? "Every step already has these mappings; nothing was added." : "No step was mapped.")
            : addedOnly
                ? $"Added {rows} mapping(s) across {steps} step(s); the mappings that were there are kept. Save changes to keep the new ones."
                : $"Mapped {steps} step(s) with {rows} mapping(s). Save changes to keep them.";
        if (noTemplate > 0)
            did += $" {noTemplate} step(s) have no template for their class and carry every source field through as it is.";
        if (unread > 0)
            did += $" For {unread} step(s) the source gave no attribute names for the class: it holds no records of it, or it refused the read. Only the template's mappings were used there.";
        return did;
    }
}
