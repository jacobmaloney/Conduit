using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Conduit.Readers.ActiveDirectory.GroupPolicy;

/// <summary>
/// One policy linked on a container, as the container's gPLink attribute lists it. <see cref="Options"/> is the
/// number after the semicolon: bit 1 = the link is disabled, bit 2 = the link is enforced.
/// <see cref="Order"/> is the link order the directory's own console shows: 1 is applied last and wins. The
/// attribute stores the list the other way round, so the last entry of the attribute has order 1.
/// </summary>
public sealed record GpLinkEntry(string PolicyDn, Guid? PolicyGuid, int Options, int Order = 0)
{
    public bool LinkDisabled => (Options & 1) != 0;
    public bool Enforced => (Options & 2) != 0;
}

/// <summary>A gPLink value as read: the entries in the attribute's own order, and every piece that could not be read.</summary>
public sealed record GpLinkList(IReadOnlyList<GpLinkEntry> Entries, IReadOnlyList<string> Malformed);

/// <summary>
/// UC041: the gPLink attribute of an organizational unit, a domain or a site:
/// <c>[LDAP://cn={GUID},cn=policies,cn=system,DC=...;N][...]</c>. Pure text in, entries out; a piece that does not
/// read is reported in <see cref="GpLinkList.Malformed"/> and never thrown. <see cref="Format"/> writes the same
/// shape back.
/// </summary>
public static class GpLink
{
    private const string Scheme = "LDAP://";
    /// <summary>The longest attribute value read; a longer one is reported as one malformed piece.</summary>
    public const int MaxLength = 256 * 1024;

    public static GpLinkList Parse(string? value)
    {
        var entries = new List<GpLinkEntry>();
        var malformed = new List<string>();
        if (string.IsNullOrWhiteSpace(value)) return new GpLinkList(entries, malformed);
        if (value.Length > MaxLength)
        {
            malformed.Add("The list of linked policies is longer than this product reads.");
            return new GpLinkList(entries, malformed);
        }

        var position = 0;
        while (position < value.Length)
        {
            var open = value.IndexOf('[', position);
            if (open < 0)
            {
                Note(malformed, value[position..]);
                break;
            }
            Note(malformed, value[position..open]);
            var close = value.IndexOf(']', open + 1);
            if (close < 0)
            {
                Note(malformed, value[open..]);
                break;
            }
            var piece = value[(open + 1)..close].Trim();
            position = close + 1;
            if (piece.Length == 0) continue;   // the directory writes "[]"-free lists; an empty pair says nothing
            if (TryReadPiece(piece, out var entry)) entries.Add(entry!);
            else Note(malformed, piece);
        }

        for (var i = 0; i < entries.Count; i++)
            entries[i] = entries[i] with { Order = entries.Count - i };
        return new GpLinkList(entries, malformed);
    }

    /// <summary>The attribute value for these entries, in the order given (the attribute's own order). Empty for none.</summary>
    public static string Format(IEnumerable<GpLinkEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var text = new StringBuilder();
        foreach (var entry in entries)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.PolicyDn)) continue;
            text.Append('[').Append(Scheme).Append(entry.PolicyDn.Trim()).Append(';')
                .Append((entry.Options & 3).ToString(CultureInfo.InvariantCulture)).Append(']');
        }
        return text.ToString();
    }

    /// <summary>The identifier a policy's distinguished name starts with (<c>CN={GUID},...</c>), or null.</summary>
    public static Guid? PolicyGuidOf(string? policyDn)
    {
        if (string.IsNullOrWhiteSpace(policyDn)) return null;
        var first = policyDn.Trim();
        var comma = first.IndexOf(',');
        if (comma >= 0) first = first[..comma];
        var equals = first.IndexOf('=');
        if (equals < 0 || !first[..equals].Trim().Equals("cn", StringComparison.OrdinalIgnoreCase)) return null;
        return Guid.TryParse(first[(equals + 1)..].Trim(), out var guid) && guid != Guid.Empty ? guid : null;
    }

    private static bool TryReadPiece(string piece, out GpLinkEntry? entry)
    {
        entry = null;
        if (!piece.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase)) return false;
        var body = piece[Scheme.Length..];
        var semicolon = body.LastIndexOf(';');
        if (semicolon <= 0) return false;
        var dn = body[..semicolon].Trim();
        if (dn.Length == 0 || !dn.Contains('=')) return false;
        if (!int.TryParse(body[(semicolon + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var options) || options > 3) return false;
        entry = new GpLinkEntry(dn, PolicyGuidOf(dn), options);
        return true;
    }

    private static void Note(List<string> malformed, string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0) return;
        malformed.Add(trimmed.Length > 200 ? string.Concat(trimmed.AsSpan(0, 200), "…") : trimmed);
    }
}
