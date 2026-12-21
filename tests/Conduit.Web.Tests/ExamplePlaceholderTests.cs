using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>
/// EXAMPLE-TEXT-01 (Jacob 2026-12-21: "we can't have IP addresses or existing or real users in any examples"). The SQL
/// Discovery form showed the old lab server's address, the lab's own connection name and the built-in SQL admin login
/// as its examples; other forms named the lab's domain. An example names a host under example.com, or says in words
/// what to type; never an address, never the lab's domain, never a real built-in account.
/// </summary>
public class ExamplePlaceholderTests
{
    private static string Src([CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "src"));

    // Field-spec placeholders (Placeholder = "..."), markup placeholders (placeholder="...", Placeholder="...") and the
    // "e.g. ..." fallbacks pages build for them.
    private static readonly Regex Example = new(@"(?:Placeholder\s*=\s*|placeholder=)""(?<v>[^""]*)""|""(?<v>e\.g\.[^""]*)""", RegexOptions.Compiled);

    private static readonly (Regex Pattern, string Why)[] Forbidden =
    {
        (new Regex(@"\b\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}\b"), "an IP address"),
        (new Regex(@"\b(domain|demo|corp)\.local\b", RegexOptions.IgnoreCase), "a lab or real-looking domain (use example.com)"),
        (new Regex(@"\bWIN-[A-Z0-9]{6,}\b"), "a real machine name"),
        (new Regex(@"^(sa|administrator|root)$", RegexOptions.IgnoreCase), "a real built-in account"),
    };

    [Fact]
    public void No_example_text_names_an_address_the_lab_or_a_built_in_account()
    {
        var found = Directory.EnumerateFiles(Src(), "*.*", SearchOption.AllDirectories)
            .Where(f => (f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".razor", StringComparison.Ordinal))
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .SelectMany(f => Example.Matches(File.ReadAllText(f)).Select(m => (File: Path.GetFileName(f), Value: m.Groups["v"].Value)))
            .SelectMany(x => Forbidden.Where(p => p.Pattern.IsMatch(x.Value.Trim())).Select(p => $"{x.File}: \"{x.Value}\" is {p.Why}"))
            .ToList();
        Assert.True(found.Count == 0, string.Join(Environment.NewLine, found));
    }

    [Theory]
    [InlineData("192.168.1.56\nsql01")]
    [InlineData("dc01.domain.local")]
    [InlineData("sa")]
    [InlineData("WIN-V4C0OU9VE03")]
    public void The_guard_catches_what_it_is_for(string example) =>
        Assert.Contains(Forbidden, p => p.Pattern.IsMatch(example));
}
