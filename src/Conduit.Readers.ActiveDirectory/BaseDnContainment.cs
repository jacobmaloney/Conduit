using System.Text;

namespace Conduit.Readers.ActiveDirectory;

/// <summary>
/// The AGENT-SIDE creation containment control (design §8). Given a target OU and the customer's
/// configured set of PERMITTED creation base DNs, decides whether the target is contained within one
/// of them — using COMPONENT-WISE RDN comparison, never string EndsWith.
///
/// Both DNs are parsed into normalized RDN sequences (split on UNESCAPED commas, honouring the
/// <c>\,</c> <c>\+</c> <c>\\</c> escapes; each RDN's attribute-value assertions have their type
/// lowercased, their value unescaped and lowercased, and multi-valued AVAs sorted). The target is
/// contained iff its RDN sequence ENDS WITH a permitted base's RDN sequence.
///
/// DENY-ALL by default and FAIL-CLOSED: a null/blank/malformed target, a null/empty permitted set,
/// and every malformed permitted base all yield <c>false</c> (create nothing). A parse error is never
/// treated as "no restriction".
/// </summary>
public static class BaseDnContainment
{
    /// <summary>
    /// True when <paramref name="dn"/> parses as a well-formed DN (component-wise, honouring escapes).
    /// Used by the settings UI to reject a malformed base DN at save time, reusing the exact same parser
    /// the containment check uses so the two can never diverge.
    /// </summary>
    public static bool IsWellFormedDn(string? dn) => ParseRdns(dn) is { Count: > 0 };

    public static bool IsContained(string? targetOu, IEnumerable<string>? permittedBaseDns)
    {
        var target = ParseRdns(targetOu);
        if (target is null || target.Count == 0)
            return false; // malformed / empty target -> deny
        if (permittedBaseDns is null)
            return false; // no allow-list -> deny-all

        foreach (var baseDn in permittedBaseDns)
        {
            var permitted = ParseRdns(baseDn);
            if (permitted is null || permitted.Count == 0)
                continue; // a malformed permitted base grants nothing (fail-closed)
            if (IsRdnSuffix(target, permitted))
                return true;
        }
        return false; // deny-all default
    }

    /// <summary>
    /// OBJECT-DELETE-01: the delete form of <see cref="IsContained"/>: the target must lie strictly BELOW a permitted
    /// base, so a permitted base itself is never deleted. Same parser, same deny-all and fail-closed rules.
    /// </summary>
    public static bool IsStrictlyBelow(string? dn, IEnumerable<string>? permittedBaseDns)
    {
        var target = ParseRdns(dn);
        if (target is null || target.Count == 0 || permittedBaseDns is null)
            return false;
        foreach (var baseDn in permittedBaseDns)
        {
            var permitted = ParseRdns(baseDn);
            if (permitted is null || permitted.Count == 0)
                continue;
            if (target.Count > permitted.Count && IsRdnSuffix(target, permitted))
                return true;
        }
        return false;
    }

    /// <summary>
    /// The inclusive rule with blocks: inside a permitted base and NOT inside (or equal to) a blocked container.
    /// A block always wins, at any depth. FAIL-CLOSED: one malformed block refuses everything, because a block that
    /// cannot be read must never be skipped.
    /// </summary>
    public static bool IsContained(string? targetOu, CreationScope scope)
        => BlocksAreReadable(scope) && IsContained(targetOu, scope.Permitted) && !IsContained(targetOu, scope.Blocked);

    /// <summary>The delete rule with blocks: strictly below a permitted base, and not inside a blocked container.</summary>
    public static bool IsStrictlyBelow(string? dn, CreationScope scope)
        => BlocksAreReadable(scope) && IsStrictlyBelow(dn, scope.Permitted) && !IsContained(dn, scope.Blocked);

    /// <summary>
    /// Why <see cref="IsContained(string?, CreationScope)"/> said no, in words for the person who asked for the change;
    /// null when the target is contained. It tells apart the three things an administrator fixes in different places:
    /// no permitted container at all, a blocked container, and an object outside every permitted container.
    /// The decision stays with <see cref="IsContained(string?, CreationScope)"/>; this only words it.
    /// </summary>
    public static string? WhyNotContained(string? targetDn, CreationScope scope, string connectionName)
    {
        if (IsContained(targetDn, scope))
            return null;
        if (!BlocksAreReadable(scope))
            return $"a blocked container listed for connection '{connectionName}' could not be read, so every change is refused until it is corrected.";
        if (scope.Permitted is null || !scope.Permitted.Any(IsWellFormedDn))
            return $"no container is permitted for changes on connection '{connectionName}'.";
        var block = scope.Blocked?.FirstOrDefault(b => IsContained(targetDn, new[] { b }));
        if (block is not null && IsContained(targetDn, scope.Permitted))
            return $"the object is in a container where changes are blocked for connection '{connectionName}' ({block}).";
        return $"the object is outside the containers where changes are permitted for connection '{connectionName}'.";
    }

    private static bool BlocksAreReadable(CreationScope scope)
        => scope.Blocked is null || scope.Blocked.All(IsWellFormedDn);

    // target's RDN list must END WITH baseDn's RDN list (component-wise, both already normalized).
    private static bool IsRdnSuffix(List<string> target, List<string> baseDn)
    {
        if (baseDn.Count > target.Count)
            return false;
        var offset = target.Count - baseDn.Count;
        for (var i = 0; i < baseDn.Count; i++)
        {
            if (!string.Equals(target[offset + i], baseDn[i], StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    // Parse a DN into a list of normalized RDN strings. Returns null on any malformed component.
    private static List<string>? ParseRdns(string? dn)
    {
        if (string.IsNullOrWhiteSpace(dn))
            return null;

        var rdnStrings = SplitUnescaped(dn, ',');
        if (rdnStrings is null)
            return null;

        var result = new List<string>(rdnStrings.Count);
        foreach (var rdn in rdnStrings)
        {
            var avaStrings = SplitUnescaped(rdn, '+');
            if (avaStrings is null || avaStrings.Count == 0)
                return null;

            var avas = new List<string>(avaStrings.Count);
            foreach (var ava in avaStrings)
            {
                var norm = NormalizeAva(ava);
                if (norm is null)
                    return null;
                avas.Add(norm);
            }
            avas.Sort(StringComparer.Ordinal); // multi-valued RDN order is not significant
            result.Add(string.Join("+", avas));
        }
        return result;
    }

    // "type=value" -> "lowertype=unescaped-lower-value". Null on malformed.
    private static string? NormalizeAva(string ava)
    {
        var eq = -1;
        for (var i = 0; i < ava.Length; i++)
        {
            if (ava[i] == '=' && !IsEscaped(ava, i)) { eq = i; break; }
        }
        if (eq <= 0)
            return null;

        var type = ava[..eq].Trim();
        var rawValue = ava[(eq + 1)..].Trim();
        if (type.Length == 0 || rawValue.Length == 0)
            return null;

        return type.ToLowerInvariant() + "=" + Unescape(rawValue).ToLowerInvariant();
    }

    // Backslash + one char -> that char literally (covers \, \+ \\ \< etc.).
    private static string Unescape(string s)
    {
        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 1 < s.Length) { sb.Append(s[i + 1]); i++; }
            else sb.Append(s[i]);
        }
        return sb.ToString();
    }

    // Split on an unescaped separator; null if any empty component (a malformed DN like "a,,b").
    private static List<string>? SplitUnescaped(string s, char sep)
    {
        var parts = new List<string>();
        var sb = new StringBuilder();
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == sep && !IsEscaped(s, i))
            {
                parts.Add(sb.ToString());
                sb.Clear();
            }
            else
            {
                sb.Append(s[i]);
            }
        }
        parts.Add(sb.ToString());

        return parts.Any(p => p.Trim().Length == 0) ? null : parts;
    }

    private static bool IsEscaped(string s, int index)
    {
        var backslashes = 0;
        for (var i = index - 1; i >= 0 && s[i] == '\\'; i--)
            backslashes++;
        return (backslashes % 2) == 1;
    }
}

/// <summary>
/// What the write paths enforce for one connection: the permitted bases and the blocked containers. A value type on
/// purpose: its default (no lists) permits nothing.
/// </summary>
public readonly record struct CreationScope(IReadOnlyList<string>? Permitted, IReadOnlyList<string>? Blocked)
{
    public static CreationScope DenyAll => new(System.Array.Empty<string>(), System.Array.Empty<string>());
}
