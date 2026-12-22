using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Conduit.Connectors.EntraID;
using Conduit.Sync.Orchestration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Graph.Models.ODataErrors;
using Xunit;

namespace Conduit.Connectors.EntraID.Tests;

/// <summary>
/// ENTRA-SYNC-FIDELITY-01, found by the first live run on 2026-12-20: an incremental read (the default) carried only
/// 15 user fields; a full user read failed outright on a tenant without Entra ID P1/P2; a refused class read zero
/// with the reason only in the service log; and a missing licence was reported as a missing permission.
/// </summary>
public class EntraSyncFidelityTests
{
    [Fact]
    public void The_incremental_user_read_carries_every_field_of_the_full_read_except_sign_in_activity()
    {
        var expected = EntraIDSource.UserSelectFields.Where(f => f != "signInActivity").ToArray();
        Assert.Equal(expected, EntraIDSource.UserDeltaSelectFields);
        Assert.DoesNotContain("signInActivity", EntraIDSource.UserDeltaSelectFields);
        foreach (var field in new[] { "userType", "usageLocation", "lastPasswordChangeDateTime",
                     "onPremisesExtensionAttributes", "businessPhones", "proxyAddresses", "employeeType" })
            Assert.Contains(field, EntraIDSource.UserDeltaSelectFields);
    }

    [Fact]
    public void The_full_read_without_a_premium_licence_drops_only_sign_in_activity()
    {
        Assert.Contains("signInActivity", EntraIDSource.UserSelectFields);
        Assert.Equal(EntraIDSource.UserSelectFields.Length - 1, EntraIDSource.UserSelectFieldsWithoutSignIn.Length);
        Assert.DoesNotContain("signInActivity", EntraIDSource.UserSelectFieldsWithoutSignIn);
    }

    [Fact]
    public void The_incremental_group_read_keeps_the_group_kind_and_leaves_out_only_the_field_delta_rejects()
    {
        Assert.Contains("groupTypes", EntraIDSource.GroupDeltaSelectFields);
        Assert.Contains("createdDateTime", EntraIDSource.GroupDeltaSelectFields);
        Assert.DoesNotContain("onPremisesDistinguishedName", EntraIDSource.GroupDeltaSelectFields);
        Assert.Equal(EntraIDSource.GroupSelectFields.Length - 1, EntraIDSource.GroupDeltaSelectFields.Length);
    }

    private static ODataError Refusal(string code) =>
        new() { ResponseStatusCode = 403, Error = new MainError { Code = code, Message = "refused" } };

    [Fact]
    public void A_missing_premium_licence_is_named_as_the_licence_not_as_a_permission()
    {
        var licence = GraphRead.RefusalReason(Refusal(GraphRead.PremiumLicenseMissingCode), "AuditLog.Read.All");
        Assert.Contains("P1 or P2 licence", licence);
        Assert.DoesNotContain("AuditLog.Read.All", licence);

        var scope = GraphRead.RefusalReason(Refusal("Authorization_RequestDenied"), "AuditLog.Read.All");
        Assert.Contains("lacks Graph scope AuditLog.Read.All", scope);
    }

    [Fact]
    public void A_plain_refusal_of_data_that_needs_a_licence_names_the_licence_and_the_scope()
    {
        // Risky users kept saying "lacks scope" on a tenant where the scope was granted and Entra ID P2 was missing.
        var both = GraphRead.RefusalReason(Refusal("Forbidden"), EntraProtectionSource.RiskScope, EntraProtectionSource.RiskLicence);
        Assert.Equal("Graph refused it: the tenant may lack Microsoft Entra ID P2, or the app registration lacks Graph scope IdentityRiskyUser.Read.All", both);

        // Graph's own licence code still wins.
        Assert.Contains("P1 or P2 licence", GraphRead.RefusalReason(Refusal(GraphRead.PremiumLicenseMissingCode), EntraProtectionSource.RiskScope, EntraProtectionSource.RiskLicence));
    }

    [Fact]
    public async Task A_refused_class_is_written_to_the_run_log_with_its_reason()
    {
        var lines = new List<(string Level, string Message)>();
        SourceRunLogContext.Append = (level, message) => { lines.Add((level, message)); return Task.CompletedTask; };
        try
        {
            var read = await GraphRead.TryAsync<object>(
                NullLogger.Instance, "mfaregistration", "userRegistrationDetails", "AuditLog.Read.All",
                () => throw Refusal(GraphRead.PremiumLicenseMissingCode), _ => { });

            Assert.False(read);
            var line = Assert.Single(lines);
            Assert.Equal("Warning", line.Level);
            Assert.Contains("mfaregistration was not read", line.Message);
            Assert.Contains("P1 or P2 licence", line.Message);
        }
        finally
        {
            SourceRunLogContext.Append = null;
        }
    }

    [Fact]
    public async Task A_required_read_refused_for_the_licence_says_to_add_the_licence()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => GraphRead.TryAsync<object>(
            NullLogger.Instance, "signinlog", "auditLogs/signIns", "AuditLog.Read.All",
            () => throw Refusal(GraphRead.PremiumLicenseMissingCode), _ => { }, required: true));
        Assert.Contains("Add the licence", ex.Message);
        Assert.DoesNotContain("Grant AuditLog.Read.All", ex.Message);
    }

    [Fact]
    public async Task Outside_a_run_a_refusal_still_returns_false_without_a_run_log()
    {
        SourceRunLogContext.Append = null;
        var read = await GraphRead.TryAsync<object>(
            NullLogger.Instance, "riskyuser", "identityProtection/riskyUsers", "IdentityRiskyUser.Read.All",
            () => throw Refusal("Forbidden"), _ => { });
        Assert.False(read);
    }
}
