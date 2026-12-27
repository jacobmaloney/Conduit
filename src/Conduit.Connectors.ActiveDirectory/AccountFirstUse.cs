using System.Globalization;

namespace Conduit.Connectors.ActiveDirectory;

/// <summary>
/// FIRST-SIGN-IN-01: whether an Active Directory account is still waiting for its first use, from what the directory
/// itself says at this moment. A password handed over by a link is set only on such an account: enabled, never signed in
/// with, and with no password chosen for it since it was created. An account whose userAccountControl or pwdLastSet cannot be
/// read counts as used, so a service account that may not read these refuses every account.
/// <para>A missing lastLogon or lastLogonTimestamp reads as never signed in: that is how the directory shows an account nobody
/// used, and LDAP answers the same when the service account may not read them. The two cannot be told apart. pwdLastSet still
/// refuses then once a password was set later than the create; it does not tell a sign-in with the password of the create.</para>
/// </summary>
public static class AccountFirstUse
{
    /// <summary>The attributes <see cref="WhyUsed"/> reads.</summary>
    public static readonly string[] Attributes = { "userAccountControl", "pwdLastSet", "lastLogon", "lastLogonTimestamp", "whenCreated" };

    /// <summary>A create sets its password a moment after the account exists; a password set later than this was somebody's choice.</summary>
    public static readonly TimeSpan CreateTakes = TimeSpan.FromMinutes(15);

    private const long AccountDisabled = 0x2;

    /// <summary>Why the account is not waiting for its first use, or null when it is. <paramref name="read"/> gives an attribute's text, or null when it is not set.</summary>
    public static string? WhyUsed(Func<string, string?> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        if (!long.TryParse(read("userAccountControl"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var flags))
            return "whether the account is enabled could not be read.";
        if ((flags & AccountDisabled) != 0) return "the account is disabled.";

        foreach (var name in new[] { "lastLogon", "lastLogonTimestamp" })
        {
            if (!TryFileTime(read(name), out var signedIn)) return "when the account was last used could not be read.";
            if (signedIn > 0) return "somebody has already signed in with this account.";
        }

        // 0 means "must choose a new password at the next sign-in", which is how a new account waits.
        if (read("pwdLastSet") is not { } set || !TryFileTime(set, out var passwordSet)) return "when the password was last set could not be read.";
        if (passwordSet <= 0) return null;
        if (!DateTime.TryParseExact(read("whenCreated"), "yyyyMMddHHmmss'.0Z'", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var created))
            return "when the account was created could not be read.";
        return DateTime.FromFileTimeUtc(passwordSet) - created > CreateTakes
            ? "a password was already set for this account after it was created." : null;
    }

    private static bool TryFileTime(string? text, out long value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return true;
        return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) && value <= DateTime.MaxValue.ToFileTimeUtc();
    }
}
