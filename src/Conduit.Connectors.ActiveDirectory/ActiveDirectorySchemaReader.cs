using System.DirectoryServices.Protocols;
using Conduit.Sync.Connectors;
using Microsoft.Extensions.Logging;

namespace Conduit.Connectors.ActiveDirectory;

/// <summary>
/// The directory's own schema, read from its schema naming context on the sink's bind: every class and every
/// attribute as the directory defines them, extensions included, so nothing is a fixed list. For a class the
/// attributes are its own (mayContain, mustContain and their system forms), its superclasses' up to top, and those
/// of every auxiliary class along the way. Read-only. Throws when the directory cannot be read; the caller keeps
/// what it had.
/// </summary>
public sealed class ActiveDirectorySchemaReader : IConnectorSchemaReader
{
    private const int PageSize = 500;
    /// <summary>systemFlags bit 0x4: the directory computes the value on read; it cannot be searched or written.</summary>
    private const int ConstructedFlag = 0x4;

    private readonly Func<Task<LdapConnection>> _open;
    private readonly ILogger _logger;

    public ActiveDirectorySchemaReader(Func<Task<LdapConnection>> open, ILogger logger)
    {
        _open = open ?? throw new ArgumentNullException(nameof(open));
        _logger = logger;
    }

    /// <summary>One class as the schema states it: its parent, its auxiliary classes and the attributes it names itself.</summary>
    public sealed record ClassRow(string Name, string? SubClassOf, IReadOnlyList<string> Auxiliary, IReadOnlyList<string> Attributes);

    public async Task<IReadOnlyList<DirectorySchemaClass>> ReadAsync(IReadOnlyList<string> objectClasses, CancellationToken cancellationToken)
    {
        using var connection = await _open().ConfigureAwait(false);
        return await Task.Run(() =>
        {
            var schemaDn = ReadSchemaNamingContext(connection) ?? throw new InvalidOperationException("The directory's schema naming context could not be read.");
            var classes = new Dictionary<string, ClassRow>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in Paged(connection, schemaDn, "(objectClass=classSchema)",
                         new[] { "lDAPDisplayName", "subClassOf", "auxiliaryClass", "systemAuxiliaryClass", "mayContain", "mustContain", "systemMayContain", "systemMustContain" }, cancellationToken))
            {
                var name = First(entry, "lDAPDisplayName");
                if (string.IsNullOrWhiteSpace(name)) continue;
                classes[name] = new ClassRow(name, First(entry, "subClassOf"),
                    All(entry, "auxiliaryClass").Concat(All(entry, "systemAuxiliaryClass")).ToList(),
                    All(entry, "mayContain").Concat(All(entry, "mustContain")).Concat(All(entry, "systemMayContain")).Concat(All(entry, "systemMustContain")).ToList());
            }
            var attributes = new Dictionary<string, DirectorySchemaAttribute>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in Paged(connection, schemaDn, "(objectClass=attributeSchema)",
                         new[] { "lDAPDisplayName", "attributeSyntax", "isSingleValued", "systemFlags", "attributeID" }, cancellationToken))
            {
                var name = First(entry, "lDAPDisplayName");
                if (string.IsNullOrWhiteSpace(name)) continue;
                var constructed = int.TryParse(First(entry, "systemFlags"), out var flags) && (flags & ConstructedFlag) != 0;
                // EXTENSION-NAMED-01: by who issued the attribute's identifier. The schema's own base-schema flag was
                // tried first and is not it: on a real directory it is absent from employeeType, roomNumber and
                // 2,600 other attributes the directory ships with (seen 2026-12-25).
                attributes[name] = new DirectorySchemaAttribute(name, SyntaxOf(First(entry, "attributeSyntax")),
                    string.Equals(First(entry, "isSingleValued"), "TRUE", StringComparison.OrdinalIgnoreCase), constructed,
                    Shipped: Conduit.Readers.ActiveDirectory.DirectoryAttributeWriteRule.IsShippedIdentifier(First(entry, "attributeID")));
            }
            _logger.LogInformation("Directory schema read: {Classes} class(es), {Attributes} attribute(s).", classes.Count, attributes.Count);
            return (IReadOnlyList<DirectorySchemaClass>)objectClasses.Select(c => new DirectorySchemaClass(c, Resolve(classes, attributes, c))).ToList();
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The attributes an object of <paramref name="objectClass"/> may carry, by name: the class's own, its
    /// superclasses' and every auxiliary class's on the way. Empty when the schema does not hold the class. An
    /// attribute a class names that the schema does not define is left out.
    /// </summary>
    public static IReadOnlyList<DirectorySchemaAttribute> Resolve(
        IReadOnlyDictionary<string, ClassRow> classes, IReadOnlyDictionary<string, DirectorySchemaAttribute> attributes, string objectClass)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>();
        pending.Push(objectClass);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (!seen.Add(current) || !classes.TryGetValue(current, out var row)) continue;
            foreach (var attribute in row.Attributes) names.Add(attribute);
            foreach (var auxiliary in row.Auxiliary) pending.Push(auxiliary);
            if (!string.IsNullOrWhiteSpace(row.SubClassOf)) pending.Push(row.SubClassOf);   // top names itself; the seen set ends the walk
        }
        return names.Select(n => attributes.TryGetValue(n, out var a) ? a : null).Where(a => a is not null).Select(a => a!)
            .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The value shape an attributeSyntax OID stands for, in the words the product uses.</summary>
    public static string SyntaxOf(string? attributeSyntax) => attributeSyntax switch
    {
        "2.5.5.1" => "DN",
        "2.5.5.8" => "Boolean",
        "2.5.5.9" => "Integer",
        "2.5.5.16" => "LargeInteger",
        "2.5.5.11" => "DateTime",
        "2.5.5.10" => "Binary",
        "2.5.5.15" => "Binary",
        "2.5.5.17" => "Sid",
        "2.5.5.2" or "2.5.5.3" or "2.5.5.4" or "2.5.5.5" or "2.5.5.6" or "2.5.5.12" => "String",
        _ => "Other",
    };

    private static string? ReadSchemaNamingContext(LdapConnection connection)
    {
        var response = (SearchResponse)connection.SendRequest(new SearchRequest(string.Empty, "(objectClass=*)", SearchScope.Base, new[] { "schemaNamingContext" }));
        return response.Entries.Count == 0 ? null : First(response.Entries[0], "schemaNamingContext");
    }

    private static IEnumerable<SearchResultEntry> Paged(LdapConnection connection, string baseDn, string filter, string[] attributes, CancellationToken ct)
    {
        var page = new PageResultRequestControl(PageSize);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var request = new SearchRequest(baseDn, filter, SearchScope.OneLevel, attributes);
            request.Controls.Add(page);
            var response = (SearchResponse)connection.SendRequest(request);
            foreach (SearchResultEntry entry in response.Entries) yield return entry;
            var cookie = response.Controls.OfType<PageResultResponseControl>().FirstOrDefault()?.Cookie;
            if (cookie is null || cookie.Length == 0) yield break;
            page.Cookie = cookie;
        }
    }

    private static string? First(SearchResultEntry entry, string attribute) =>
        entry.Attributes.Contains(attribute) && entry.Attributes[attribute].Count > 0 ? entry.Attributes[attribute][0]?.ToString() : null;

    private static IEnumerable<string> All(SearchResultEntry entry, string attribute) =>
        entry.Attributes.Contains(attribute)
            ? entry.Attributes[attribute].GetValues(typeof(string)).Cast<string>().Where(v => !string.IsNullOrWhiteSpace(v))
            : Enumerable.Empty<string>();
}
