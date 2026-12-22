using Conduit.Core.SyncModels;
using Conduit.Readers.ActiveDirectory;
using Conduit.Sync.Connectors;

namespace Conduit.Web.Services;

/// <summary>
/// MAP-EVERY-ATTRIBUTE-01 (Jacob 2026-12-22: "let's get to the every attribute on the list ... use the automap, maybe
/// a check mark to get extended attributes as well"): the mappings Auto-Fill adds, beyond the template's, when the
/// operator ticks "Every attribute of the class". One row per attribute the source has for the class, carried
/// through under its own name, for each attribute no row maps yet.
///
/// Left out, always: an attribute that holds a secret (the list the attribute page withholds,
/// <see cref="ObjectAttributesReading.IsWithheld"/>), one the directory only works out when asked for by name, one
/// whose values are bytes, and the reader's own stamps. So ticking the box never brings a password, a recovery key
/// or a photo into the target.
/// </summary>
public static class EveryAttributeMapping
{
    /// <summary>The syntaxes of a directory schema whose values are carried as text.</summary>
    private static readonly HashSet<string> TextSyntaxes = new(StringComparer.OrdinalIgnoreCase) { "String", "Integer", "LargeInteger", "DateTime", "DN", "Boolean", "Sid" };

    /// <summary>The rows for a class of a directory whose schema was read.</summary>
    public static List<AttributeMapping> FromSchema(IEnumerable<DirectorySchemaAttribute> schema, IReadOnlyCollection<AttributeMapping> already) =>
        FromNames(schema.Where(a => !a.Constructed && TextSyntaxes.Contains(a.Syntax ?? string.Empty)).Select(a => a.Name), already);

    /// <summary>The attributes of a directory class that may be carried, by name, in name order: what a mapping row may read from.</summary>
    public static IReadOnlyList<string> Carried(IEnumerable<DirectorySchemaAttribute> schema) =>
        Carried(schema.Where(a => !a.Constructed && TextSyntaxes.Contains(a.Syntax ?? string.Empty)).Select(a => a.Name));

    /// <summary>The names of a source's fields that may be carried, in name order, each once.</summary>
    public static IReadOnlyList<string> Carried(IEnumerable<string?> names) =>
        names.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!.Trim()).Where(MayBeCarried)
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();

    private static bool MayBeCarried(string name) =>
        !name.StartsWith('_') && !ObjectAttributesReading.IsWithheld(name) && !AdAttributeValues.IsBinaryAttribute(name);

    /// <summary>The rows for the attribute names a source returned (the keys of the records it read).</summary>
    public static List<AttributeMapping> FromNames(IEnumerable<string?> names, IReadOnlyCollection<AttributeMapping> already)
    {
        var mapped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in already)
        {
            if (!string.IsNullOrWhiteSpace(row.SourceAttribute)) mapped.Add(row.SourceAttribute.Trim());
            if (!string.IsNullOrWhiteSpace(row.SinkAttribute)) mapped.Add(row.SinkAttribute.Trim());
        }
        var order = already.Count == 0 ? 0 : already.Max(m => m.SortOrder) + 1;
        var rows = new List<AttributeMapping>();
        foreach (var name in Carried(names))
        {
            if (!mapped.Add(name)) continue;
            rows.Add(new AttributeMapping { Id = Guid.NewGuid(), SourceAttribute = name, SinkAttribute = name, SortOrder = order++ });
        }
        return rows;
    }

    /// <summary>What Refresh Attributes read, in words for the operator.</summary>
    public static string RefreshNote(int attributes, bool sourceAnswered) =>
        !sourceAnswered ? "The source's attributes could not be read. Test the connection, then try again. The lists offer the template's names."
        : string.Concat("The source was read again: ", attributes.ToString("N0"), attributes == 1 ? " attribute" : " attributes", " can be picked. No row was changed.");

    /// <summary>What ticking the box added, or why it added nothing, in words for the operator.</summary>
    public static string Note(int added, bool sourceAnswered) =>
        !sourceAnswered ? "The source's attributes could not be read, so only the template's rows were filled. Test the connection, then try again."
        : added == 0 ? "Every attribute the source has for this class is already mapped."
        : added == 1 ? "1 more attribute of the class was added, carried through under its own name."
        : string.Concat(added.ToString("N0"), " more attributes of the class were added, each carried through under its own name.");
}
