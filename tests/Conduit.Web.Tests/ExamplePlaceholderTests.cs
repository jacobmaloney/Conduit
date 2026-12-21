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
        // EXAMPLE-TEXT-03 (walk 2026-12-21): "CONTOSO\jane.doe" in the product; the host rule only reads contoso.com.
        (new Regex(@"\b(contoso|fabrikam|northwind|adventure ?works|woodgrove|litware|tailspin)\b", RegexOptions.IgnoreCase), "a vendor's sample company (say it in words)"),
    };

    // EXAMPLE-TEXT-02 (walk 2026-12-21): company.com, domain.com, contoso.com, a vendor's own domain and a real SMTP host
    // were examples too. A host name in example text is under example.com, example.org or example.net; a real
    // service's suffix is written in words ("ending .okta.com"), which this rule does not read as a host.
    private static readonly Regex HostName = new(@"(?<![\w.-])(?:[A-Za-z0-9-]+\.)+(?:com|net|org|io|local|corp|internal|lan)\b", RegexOptions.IgnoreCase);
    private static readonly Regex ReservedExample = new(@"(^|\.)example\.(com|org|net)$", RegexOptions.IgnoreCase);

    private static System.Collections.Generic.IEnumerable<string> Problems(string value)
    {
        var trimmed = value.Trim();
        foreach (var (pattern, why) in Forbidden)
            if (pattern.IsMatch(trimmed)) yield return why;
        foreach (Match host in HostName.Matches(trimmed))
            if (!ReservedExample.IsMatch(host.Value)) yield return string.Concat("a real domain, ", host.Value, " (use example.com)");
    }

    [Fact]
    public void No_example_text_names_an_address_the_lab_or_a_built_in_account()
    {
        var found = Directory.EnumerateFiles(Src(), "*.*", SearchOption.AllDirectories)
            .Where(f => (f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".razor", StringComparison.Ordinal))
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .SelectMany(f => Example.Matches(File.ReadAllText(f)).Select(m => (File: Path.GetFileName(f), Value: m.Groups["v"].Value)))
            .SelectMany(x => Problems(x.Value).Select(why => $"{x.File}: \"{x.Value}\" is {why}"))
            .ToList();
        Assert.True(found.Count == 0, string.Join(Environment.NewLine, found));
    }

    [Theory]
    [InlineData("192.168.1.56\nsql01")]
    [InlineData("dc01.domain.local")]
    [InlineData("sa")]
    [InlineData("WIN-V4C0OU9VE03")]
    [InlineData("your.email@company.com")]
    [InlineData("first.last@contoso.com")]
    [InlineData("CONTOSO\\jane.doe")]
    public void The_guard_catches_what_it_is_for(string example) =>
        Assert.NotEmpty(Problems(example));

    [Theory]
    [InlineData("user@example.com")]
    [InlineData("MSSQLSvc/sql01.example.com:1433")]
    [InlineData("Your Okta address, ending .okta.com")]
    [InlineData("name@domain")]
    public void The_guard_lets_reserved_examples_and_words_through(string example) =>
        Assert.Empty(Problems(example));
}
