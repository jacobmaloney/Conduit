using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Conduit.Connectors.SqlDiscovery;
using Conduit.Sync.Templates;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>
/// SQL-LICENSE-FACTS-01 (Jacob 2026-12-21, Server Center: "we can [scan] SQL and SQL license data through Conduit").
/// The SQL Discovery scanner emitted physical cores, sockets, VM type, CPU and activity, IdentityCenter's SQL inventory
/// projection reads them, and the base template dropped all nine, so License Center never saw them. And the lab's SQL
/// Server 2025 reports "Standard Developer Edition", which the normalizer read as Standard: a free development server
/// priced as a paid licence.
/// </summary>
public class SqlLicenseFactsTests
{
    private static string Read(string relative, [CallerFilePath] string thisFile = "") =>
        File.ReadAllText(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relative.Replace('/', Path.DirectorySeparatorChar))));

    [Fact]
    public void Every_field_the_scanner_emits_is_in_the_base_template()
    {
        var source = Read("src/Conduit.Connectors.SqlDiscovery/SqlDiscoverySource.cs");
        // The emitted attribute keys: the dictionary initialisers and the attrs["..."] assignments.
        var emitted = Regex.Matches(source, @"(?:attrs)?\[""(?<k>[A-Za-z_]+)""\]\s*=(?!=)")
            .Select(m => m.Groups["k"].Value)
            .Where(k => !k.StartsWith("_", StringComparison.Ordinal))   // _sourceConnection: a routing stamp the sink lifts out
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        Assert.Contains("sqlPhysicalCores", emitted);   // the read itself works

        var template = AttributeTemplateCatalog.Get(AttributeTemplateCatalog.Systems.SqlDiscovery, "computer")!
            .Select(e => e.SourceAttribute).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = emitted.Where(k => !template.Contains(k)).ToList();
        Assert.True(missing.Count == 0, "The scanner emits fields the template drops: " + string.Join(", ", missing));
    }

    [Theory]
    [InlineData("Standard Developer Edition (64-bit)", "Developer")]
    [InlineData("Enterprise Developer Edition (64-bit)", "Developer")]
    [InlineData("Developer Edition (64-bit)", "Developer")]
    [InlineData("Enterprise Edition: Core-based Licensing (64-bit)", "Enterprise")]
    [InlineData("Standard Edition (64-bit)", "Standard")]
    [InlineData("Express Edition (64-bit)", "Express")]
    [InlineData("", "")]
    public void The_edition_is_the_bare_token_License_Center_prices_by(string raw, string expected) =>
        Assert.Equal(expected, SqlServerScanner.NormalizeEdition(raw));
}
