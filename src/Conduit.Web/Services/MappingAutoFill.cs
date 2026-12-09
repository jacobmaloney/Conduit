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

    /// <summary>What "Add new rows only" did, in words for the operator: how many rows it appended, and that nothing is kept until the project is saved.</summary>
    public static string AddedNote(int added) => added switch
    {
        0 => "This step already maps every attribute of the template; nothing was added.",
        1 => "Added 1 mapping the step did not have. Save changes to keep it.",
        _ => $"Added {added} mappings the step did not have. Save changes to keep them."
    };
}
