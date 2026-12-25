using System;
using Conduit.Connectors.EntraID;
using Xunit;

namespace Conduit.Connectors.EntraID.Tests;

/// <summary>CONDUIT-CREDENTIAL-EXPIRY-01: which of an application's secrets is the one in use, and what is reported about it.</summary>
public class EntraSecretExpiryTests
{
    private static readonly DateTimeOffset Soon = new(2027, 1, 10, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Later = new(2027, 9, 1, 0, 0, 0, TimeSpan.Zero);
    private const string Stored = "abC~example-not-a-real-secret";

    [Fact]
    public void The_secret_whose_hint_starts_the_stored_one_gives_its_own_date()
    {
        var standing = EntraSecretExpiry.Pick(new (string?, DateTimeOffset?)[] { ("zzz", Soon), ("abC", Later) }, Stored);

        Assert.Equal(EntraSecretOutcome.Read, standing.Outcome);
        Assert.Equal(Later, standing.ExpiresAt);   // the older secret ending sooner is not the one in use
        Assert.True(standing.Exact);
        Assert.Equal(2, standing.SecretCount);
    }

    [Fact]
    public void A_hint_is_matched_by_case()
    {
        var standing = EntraSecretExpiry.Pick(new (string?, DateTimeOffset?)[] { ("ABC", Soon), ("abC", Later) }, Stored);
        Assert.Equal(Later, standing.ExpiresAt);
        Assert.True(standing.Exact);
    }

    [Fact]
    public void With_no_match_or_several_the_earliest_date_is_reported_and_marked_as_not_exact()
    {
        var none = EntraSecretExpiry.Pick(new (string?, DateTimeOffset?)[] { (null, Later), ("", Soon) }, Stored);
        Assert.Equal(Soon, none.ExpiresAt);
        Assert.False(none.Exact);

        var several = EntraSecretExpiry.Pick(new (string?, DateTimeOffset?)[] { ("abC", Later), ("abC", Soon), ("zzz", Soon.AddDays(-30)) }, Stored);
        Assert.Equal(Soon, several.ExpiresAt);     // earliest of the two that match, not of all three
        Assert.False(several.Exact);
    }

    [Fact]
    public void No_secrets_or_no_end_dates_report_no_date()
    {
        var empty = EntraSecretExpiry.Pick(Array.Empty<(string?, DateTimeOffset?)>(), Stored);
        Assert.Equal((EntraSecretOutcome.Read, (DateTimeOffset?)null, 0), (empty.Outcome, empty.ExpiresAt, empty.SecretCount));

        var undated = EntraSecretExpiry.Pick(new (string?, DateTimeOffset?)[] { ("zzz", null) }, Stored);
        Assert.Null(undated.ExpiresAt);
    }

    [Fact]
    public void The_result_carries_no_secret_hint_or_application_id()
    {
        var names = string.Join(",", Array.ConvertAll(typeof(EntraSecretStanding).GetProperties(), p => p.Name));
        Assert.Equal("Outcome,ExpiresAt,Exact,SecretCount", names);
    }
}
