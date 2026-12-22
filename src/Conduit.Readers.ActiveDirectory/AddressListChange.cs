namespace Conduit.Readers.ActiveDirectory;

/// <summary>What is done to one e-mail address of a directory object's address list.</summary>
public enum AddressListChangeKind { Add, Remove, MakePrimary }

/// <summary>
/// The outcome of <see cref="AddressListChange.Apply"/>: the complete new list when the change alters it, nothing when
/// the list already is as asked, or the reason the change is not made.
/// </summary>
public sealed record AddressListOutcome(IReadOnlyList<string>? NewList, string? Refusal)
{
    /// <summary>True when the list is to be written.</summary>
    public bool Changed => NewList is not null;
}

/// <summary>
/// ADDRESS-LIST-WRITE-01: one e-mail address added to, removed from or made the primary of a directory object's address
/// list (proxyAddresses), worked out from the list as it is NOW. The one definition of the rule: the agent applies it
/// to the values it reads from the directory, and the catalog applies it to its own copy once the directory confirms.
///
/// An entry is "type:value". The type's case carries meaning for e-mail: "SMTP:" is the address mail is sent as,
/// "smtp:" is an alias. Entries of every other type (SIP, X500, ...) are carried through exactly as read.
/// </summary>
public static class AddressListChange
{
    /// <summary>The directory attribute that holds the list.</summary>
    public const string Attribute = "proxyAddresses";

    public const string OpAdd = "AddProxyAddress";
    public const string OpRemove = "RemoveProxyAddress";
    public const string OpMakePrimary = "SetPrimaryProxyAddress";

    /// <summary>The longest e-mail address taken.</summary>
    public const int MaxAddressLength = 254;

    /// <summary>The most entries a list is grown to.</summary>
    public const int MaxEntries = 200;

    private const string Primary = "SMTP:";
    private const string Alias = "smtp:";

    /// <summary>The change an operation name asks for; false for any other operation.</summary>
    public static bool TryReadKind(string? operation, out AddressListChangeKind kind)
    {
        switch (operation)
        {
            case OpAdd: kind = AddressListChangeKind.Add; return true;
            case OpRemove: kind = AddressListChangeKind.Remove; return true;
            case OpMakePrimary: kind = AddressListChangeKind.MakePrimary; return true;
            default: kind = default; return false;
        }
    }

    /// <summary>
    /// An e-mail address as this operation takes one: name@domain, one "@", a dot in the domain; the name letters,
    /// digits and . _ - + ' ; the domain letters, digits, dots and hyphens. No type prefix, no space, no semicolon
    /// (the catalog joins a list with one) and no letter outside ASCII (no look-alike domain).
    /// </summary>
    public static bool IsAddress(string? candidate)
    {
        if (string.IsNullOrEmpty(candidate) || candidate.Length > MaxAddressLength) return false;
        var at = candidate.IndexOf('@');
        if (at <= 0 || at != candidate.LastIndexOf('@') || at == candidate.Length - 1) return false;
        var name = candidate.AsSpan(0, at);
        var domain = candidate.AsSpan(at + 1);
        if (name[0] == '.' || name[^1] == '.' || domain[0] is '.' or '-' || domain[^1] is '.' or '-' || domain.IndexOf('.') < 0) return false;
        if (name.IndexOf("..") >= 0 || domain.IndexOf("..") >= 0) return false;
        foreach (var c in name)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '+' or '\'')) return false;
        foreach (var c in domain)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '-')) return false;
        return true;
    }

    /// <summary>The e-mail address of an entry ("smtp:" in either case), or null for an entry of another type.</summary>
    public static string? EmailOf(string? entry)
    {
        var raw = entry?.Trim();
        if (string.IsNullOrEmpty(raw)) return null;
        return raw.StartsWith(Alias, StringComparison.OrdinalIgnoreCase) ? raw[Alias.Length..].Trim() : null;
    }

    /// <summary>True for the entry mail is sent as: its type is written "SMTP:" in upper case.</summary>
    public static bool IsPrimary(string? entry) => entry is not null && entry.TrimStart().StartsWith(Primary, StringComparison.Ordinal);

    /// <summary>The entries of a stored list: separated by semicolons or line breaks, blanks dropped.</summary>
    public static IReadOnlyList<string> Split(string? stored) =>
        (stored ?? string.Empty).Split(new[] { ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// The list after one change. Add: the address joins as an alias, or as the primary when the list holds no e-mail
    /// address yet. Remove: the address goes; the primary goes only when it is the last e-mail address. Make primary:
    /// the address becomes "SMTP:" and every other e-mail address an alias. Addresses compare without regard to case,
    /// as the directory compares them. A change the list already shows alters nothing.
    /// </summary>
    public static AddressListOutcome Apply(IReadOnlyList<string>? current, AddressListChangeKind kind, string? address)
    {
        var wanted = address?.Trim();
        if (!IsAddress(wanted)) return new(null, "that is not an e-mail address (name@domain).");
        var list = (current ?? Array.Empty<string>()).Where(e => !string.IsNullOrWhiteSpace(e)).Select(e => e.Trim()).ToList();
        bool Is(string entry) => string.Equals(EmailOf(entry), wanted, StringComparison.OrdinalIgnoreCase);
        var held = list.FindIndex(Is);
        var emails = list.Count(e => EmailOf(e) is not null);

        switch (kind)
        {
            case AddressListChangeKind.Add:
                if (held >= 0) return new(null, null);
                if (list.Count >= MaxEntries) return new(null, $"the list already holds {MaxEntries} addresses.");
                list.Add(string.Concat(emails == 0 ? Primary : Alias, wanted));
                return new(list, null);

            case AddressListChangeKind.Remove:
                if (held < 0) return new(null, null);
                if (IsPrimary(list[held]) && emails > 1)
                    return new(null, "it is the primary address. Make another address the primary first.");
                list.RemoveAll(Is);
                return new(list, null);

            default:
                if (held < 0) return new(null, "the address is not on the list. Add it first.");
                if (IsPrimary(list[held]) && list.Count(IsPrimary) == 1) return new(null, null);
                for (var i = 0; i < list.Count; i++)
                    if (EmailOf(list[i]) is { } email)
                        list[i] = string.Concat(i == held ? Primary : Alias, email);
                return new(list, null);
        }
    }
}
