using System.Runtime.CompilerServices;
using System.Text.Json;
using Conduit.Connectors.EntraID;
using Conduit.Web.Services;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>
/// M365-LICENCE-IN-RUN-01: assigning one licence to an account. Each refusal with its reason, the cases that pass,
/// and the order the executor works in. The Graph calls themselves are proven in the connector's own tests
/// (EntraDirectoryWriterLicenceTests); the executor as a whole needs a database and a credential and is pinned here
/// by its source.
/// </summary>
public class EntraLicenceGateTests
{
    private const string UserId = "7c9e6679-7425-40de-944b-e07fc1f90ae7";
    private const string Sku = "3b555118-da6a-4418-894f-7df1e2096870";
    private const string OtherSku = "061f9ace-7d42-4136-88ac-31dc755f143f";
    private static readonly Guid SkuGuid = Guid.Parse(Sku);

    private static string Payload(string extra, string cls = "user") =>
        "{\"schemaVersion\":1,\"sourceConnectionName\":\"Example Entra\",\"connectionId\":\"c1\",\"operation\":\"AssignLicense\",\"objectClass\":\"" + cls
        + "\",\"objectGuid\":\"" + UserId + "\"" + (extra.Length > 0 ? "," + extra : "") + "}";

    private static string Refusal(string json)
    {
        var (p, refusal) = EntraWriteGate.Parse(json);
        Assert.Null(p);
        return refusal!;
    }

    private static EntraDirectoryWriter.AccountLicenceFacts Account(string? usageLocation = "US", params string[] held) =>
        new("John Smith", usageLocation, held.Select(Guid.Parse).ToHashSet(), IsMember: true);

    private static EntraDirectoryWriter.ProductFacts Product(string sku = Sku, string? part = "O365_BUSINESS_PREMIUM", string? status = "Enabled", int seats = 5, int consumed = 1) =>
        new(Guid.Parse(sku), part, status, seats, consumed);

    private static string PlanRefusal(EntraDirectoryWriter.AccountLicenceFacts? account, IReadOnlyList<EntraDirectoryWriter.ProductFacts>? products, string? usageLocation = null)
    {
        var (plan, refusal) = EntraWriteGate.PlanLicence(account, products, SkuGuid, usageLocation);
        Assert.Null(plan);   // nothing to send
        return refusal!;
    }

    // ── The payload ──

    [Fact]
    public void A_licence_assignment_parses_with_a_product_and_with_or_without_a_usage_location()
    {
        var (plain, _) = EntraWriteGate.Parse(Payload("\"skuId\":\"" + Sku.ToUpperInvariant() + "\""));
        Assert.Equal("AssignLicense", plain!.Operation);
        Assert.Equal(Sku, plain.SkuId);
        Assert.Null(plain.UsageLocation);

        var (withUsage, _) = EntraWriteGate.Parse(Payload("\"skuId\":\"" + Sku + "\",\"usageLocation\":\" gb \""));
        Assert.Equal("GB", withUsage!.UsageLocation);   // upper-cased here

        var (blank, _) = EntraWriteGate.Parse(Payload("\"skuId\":\"" + Sku + "\",\"usageLocation\":\"  \""));
        Assert.NotNull(blank);
        Assert.Null(blank!.UsageLocation);

        Assert.False(EntraWriteGate.IsPrivileged(EntraWriteGate.OpAssignLicence));
        Assert.False(EntraWriteGate.IsAccountRemoval(EntraWriteGate.OpAssignLicence));
    }

    [Fact]
    public void A_payload_without_a_product_or_with_a_malformed_one_is_refused()
    {
        Assert.Equal("ApplyEntraWrite: AssignLicense names no product (skuId is missing).", Refusal(Payload("")));
        Assert.Equal("ApplyEntraWrite: AssignLicense names no product (skuId is missing).", Refusal(Payload("\"skuId\":\"  \"")));
        Assert.Equal("ApplyEntraWrite: skuId is not a valid id.", Refusal(Payload("\"skuId\":\"O365_BUSINESS_PREMIUM\"")));
        Assert.Equal("ApplyEntraWrite: skuId is not a valid id.", Refusal(Payload("\"skuId\":\"00000000-0000-0000-0000-000000000000\"")));
    }

    [Theory]
    [InlineData("USA")]
    [InlineData("U")]
    [InlineData("U1")]
    [InlineData("U\\n")]
    public void A_usage_location_that_is_not_two_letters_is_refused(string usageLocation) =>
        Assert.Equal("ApplyEntraWrite: the usage location is a two-letter country code.",
            Refusal(Payload("\"skuId\":\"" + Sku + "\",\"usageLocation\":\"" + usageLocation + "\"")));

    [Theory]
    [InlineData("group")]
    [InlineData("device")]
    [InlineData("application")]
    public void A_licence_is_assigned_to_a_user_account_only(string cls) =>
        Assert.Equal($"ApplyEntraWrite: AssignLicense applies to a user account, not to '{cls}'.", Refusal(Payload("\"skuId\":\"" + Sku + "\"", cls)));

    // ── The live checks ──

    [Fact]
    public void An_account_that_is_not_found_is_refused()
    {
        Assert.Equal("ApplyEntraWrite: refused: the account was not found in Entra.", PlanRefusal(null, null));
        Assert.Equal("ApplyEntraWrite: refused: the organisation's products could not be read.", PlanRefusal(Account(), null));
    }

    [Fact]
    public void A_guest_is_refused_whatever_else_is_true()
    {
        const string text = "ApplyEntraWrite: refused: this account is a guest, not a member of this organisation. A guest is given a licence in Microsoft Entra, not from here.";
        var guest = new EntraDirectoryWriter.AccountLicenceFacts("Jane Doe", "US", new HashSet<Guid>(), IsMember: false);
        Assert.Equal(text, PlanRefusal(guest, new[] { Product() }));
        // Even one that already holds it: nothing about a guest's licences is answered from here.
        Assert.Equal(text, PlanRefusal(guest with { SkuIds = new HashSet<Guid> { SkuGuid } }, new[] { Product() }));
        // An account whose kind Entra did not say is not taken for a member.
        Assert.False(new EntraDirectoryWriter.AccountLicenceFacts("Jane Doe", "US", new HashSet<Guid>()).IsMember);
    }

    [Fact]
    public void A_usage_location_is_not_set_on_an_administrators_or_a_synced_account()
    {
        static EntraDirectoryWriter.AccountFacts Facts(bool role = false, bool roleGroup = false, bool synced = false) => new("John Smith", role, roleGroup, synced, true);
        const string admin = "ApplyEntraWrite: refused: this account has no usage location, and an administrator's details are not changed from here. Set its usage location in Microsoft Entra, then assign the licence again.";
        const string synced = "ApplyEntraWrite: refused: this account has no usage location, and it is synced from on-premises Active Directory. Set its usage location there or in Microsoft Entra, then assign the licence again.";
        Assert.Null(EntraWriteGate.CheckUsageLocationEdit(Facts()));
        Assert.Equal(admin, EntraWriteGate.CheckUsageLocationEdit(Facts(role: true)));
        Assert.Equal(admin, EntraWriteGate.CheckUsageLocationEdit(Facts(roleGroup: true)));
        Assert.Equal(admin, EntraWriteGate.CheckUsageLocationEdit(Facts(role: true, synced: true)));
        Assert.Equal(synced, EntraWriteGate.CheckUsageLocationEdit(Facts(synced: true)));
        Assert.Equal("ApplyEntraWrite: refused: the account was not found in Entra.", EntraWriteGate.CheckUsageLocationEdit(null));
        // It refuses exactly what the attribute rule refuses, and nothing else.
        foreach (var facts in new[] { Facts(), Facts(role: true), Facts(roleGroup: true), Facts(synced: true) })
            Assert.Equal(EntraWriteGate.CheckAccountEdit(facts) is null, EntraWriteGate.CheckUsageLocationEdit(facts) is null);
    }

    [Fact]
    public void When_the_usage_location_was_set_and_the_licence_was_not_the_message_says_both()
    {
        Assert.Equal("ApplyEntraWrite: AssignLicense failed: the account's usage location was set to GB, and the licence of O365_BUSINESS_PREMIUM was not assigned (see the Conduit agent log). Assign the licence again.",
            EntraWriteGate.LicenceNotAssignedAfterUsageLocation(new EntraWriteGate.LicencePlan("O365_BUSINESS_PREMIUM", false, "GB", false)));

        var executor = Source("src/Conduit.Web/Services/EntraAgentWriteExecutor.cs");
        // Caught around the assignment only, and only when a usage location was set; a cancelled run is not a failure to report.
        // LICENCE-USAGE-LOCATION-WAIT-01: the assignment now sits in the loop that asks again; the catch around it is the same.
        Assert.Contains("                        }\n                    }\n                    catch (Exception ex) when (plan.UsageLocationToSet is not null && !(ex is OperationCanceledException && ct.IsCancellationRequested))", executor);
        Assert.True(executor.IndexOf("await writer.AssignLicenceAsync(target, skuId, ct);", StringComparison.Ordinal) < executor.IndexOf("threw after the usage location was set.", StringComparison.Ordinal));
        var caught = executor.IndexOf("threw after the usage location was set.", StringComparison.Ordinal);
        var said = executor.IndexOf("return (false, EntraWriteGate.LicenceNotAssignedAfterUsageLocation(plan));", StringComparison.Ordinal);
        var result = executor.IndexOf("LastResultJson = EntraWriteGate.LicenceResult(skuId, plan.PartNumber, alreadyAssigned: false", StringComparison.Ordinal);
        Assert.True(caught > 0 && said > caught && result > said, "the failure returns before any result is left behind");
        // Graph's own words stay in the local log: the text handed back is built from the plan alone.
        Assert.DoesNotContain("ex.Message", executor[caught..said]);
    }

    [Fact]
    public void A_product_the_organisation_does_not_hold_is_refused_by_its_id()
    {
        Assert.Equal($"ApplyEntraWrite: refused: this organisation does not hold the product with id {Sku}.",
            PlanRefusal(Account(), new[] { Product(OtherSku, "INTUNE_A") }));
        Assert.Equal($"ApplyEntraWrite: refused: this organisation does not hold the product with id {Sku}.",
            PlanRefusal(Account(), Array.Empty<EntraDirectoryWriter.ProductFacts>()));
    }

    [Theory]
    [InlineData("Suspended", "Suspended")]
    [InlineData("Deleted", "Deleted")]
    [InlineData("LockedOut", "LockedOut")]
    [InlineData(null, "unknown")]
    [InlineData("Not a word!", "unknown")]
    public void A_product_whose_subscription_is_not_active_is_refused_by_name(string? status, string reported) =>
        Assert.Equal($"ApplyEntraWrite: refused: the organisation's subscription for O365_BUSINESS_PREMIUM is not active (Microsoft reports it as {reported}). Renew it, then assign the licence again.",
            PlanRefusal(Account(), new[] { Product(status: status) }));

    [Fact]
    public void A_product_with_no_free_licence_is_refused_with_the_count()
    {
        Assert.Equal("ApplyEntraWrite: refused: no licence of O365_BUSINESS_PREMIUM is free: all 5 of 5 are in use.",
            PlanRefusal(Account(), new[] { Product(seats: 5, consumed: 5) }));
        // More in use than held (a subscription was reduced): the count in use is the one Microsoft reports.
        Assert.Equal("ApplyEntraWrite: refused: no licence of O365_BUSINESS_PREMIUM is free: 7 of 5 are in use.",
            PlanRefusal(Account(), new[] { Product(seats: 5, consumed: 7) }));
        Assert.Equal("ApplyEntraWrite: refused: the organisation has no licence of O365_BUSINESS_PREMIUM to assign.",
            PlanRefusal(Account(), new[] { Product(seats: 0, consumed: 0) }));
    }

    [Fact]
    public void An_account_with_no_usage_location_and_none_given_is_refused()
    {
        Assert.Equal(EntraWriteGate.UsageLocationNeeded, PlanRefusal(Account(usageLocation: null), new[] { Product() }));
        Assert.Equal("ApplyEntraWrite: refused: this account has no usage location, and one is needed before a licence can be assigned. Set the account's usage location (a two-letter country code), then assign the licence again.",
            EntraWriteGate.UsageLocationNeeded);
        // The gate does not trust that Parse ran: a value that is not two letters is no usage location.
        Assert.Equal(EntraWriteGate.UsageLocationNeeded, PlanRefusal(Account(usageLocation: null), new[] { Product() }, "USA"));
    }

    [Fact]
    public void An_account_that_already_holds_the_licence_has_nothing_to_do_even_when_the_product_is_full_or_run_out()
    {
        foreach (var product in new[] { Product(), Product(seats: 1, consumed: 1), Product(status: "Suspended"), Product(seats: 0, consumed: 0) })
        {
            // Asked again after it worked, with no usage location on the account and a different one given: still nothing to do.
            var (plan, refusal) = EntraWriteGate.PlanLicence(Account(null, Sku), new[] { product }, SkuGuid, "GB");
            Assert.Null(refusal);
            Assert.True(plan!.AlreadyAssigned);
            Assert.Null(plan.UsageLocationToSet);
            Assert.Equal("O365_BUSINESS_PREMIUM", plan.PartNumber);
        }
    }

    [Fact]
    public void The_usage_location_is_set_only_when_the_account_has_none()
    {
        var (missing, _) = EntraWriteGate.PlanLicence(Account(usageLocation: null), new[] { Product() }, SkuGuid, "gb");
        Assert.False(missing!.AlreadyAssigned);
        Assert.Equal("GB", missing.UsageLocationToSet);

        // An account that has one keeps it, whatever was given.
        var (has, _) = EntraWriteGate.PlanLicence(Account(usageLocation: "US"), new[] { Product() }, SkuGuid, "GB");
        Assert.False(has!.AlreadyAssigned);
        Assert.Null(has.UsageLocationToSet);

        var (none, _) = EntraWriteGate.PlanLicence(Account(usageLocation: "US"), new[] { Product() }, SkuGuid, null);
        Assert.Null(none!.UsageLocationToSet);
    }

    [Fact]
    public void A_subscription_in_its_grace_period_is_still_assigned_and_the_message_says_so()
    {
        var (plan, refusal) = EntraWriteGate.PlanLicence(Account(), new[] { Product(status: "Warning", seats: 5, consumed: 4) }, SkuGuid, null);
        Assert.Null(refusal);
        Assert.True(plan!.InGracePeriod);
        Assert.Equal("Assigned a licence of O365_BUSINESS_PREMIUM to the Entra account [John Smith]. The organisation's subscription for O365_BUSINESS_PREMIUM has run out and is in its grace period: renew it, or this licence stops working.",
            EntraWriteGate.LicenceAssignedMessage("John Smith", plan));
    }

    [Fact]
    public void The_message_names_the_account_and_the_product_and_says_when_the_usage_location_was_set()
    {
        Assert.Equal("Assigned a licence of O365_BUSINESS_PREMIUM to the Entra account [John Smith].",
            EntraWriteGate.LicenceAssignedMessage("John Smith", new EntraWriteGate.LicencePlan("O365_BUSINESS_PREMIUM", false, null, false)));
        Assert.Equal("Assigned a licence of O365_BUSINESS_PREMIUM to the Entra account [John Smith]. The account had no usage location, so it was set to GB first.",
            EntraWriteGate.LicenceAssignedMessage("John Smith", new EntraWriteGate.LicencePlan("O365_BUSINESS_PREMIUM", false, "GB", false)));
    }

    [Fact]
    public void A_product_with_no_part_number_is_named_by_its_id()
    {
        var (plan, _) = EntraWriteGate.PlanLicence(Account(), new[] { Product(part: " ") }, SkuGuid, null);
        Assert.Equal(Sku, plan!.PartNumber);
    }

    [Fact]
    public void What_comes_back_says_what_happened()
    {
        using var assigned = JsonDocument.Parse(EntraWriteGate.LicenceResult(SkuGuid, "O365_BUSINESS_PREMIUM", alreadyAssigned: false, usageLocationSet: true));
        Assert.Equal(Sku, assigned.RootElement.GetProperty("skuId").GetString());
        Assert.Equal("O365_BUSINESS_PREMIUM", assigned.RootElement.GetProperty("skuPartNumber").GetString());
        Assert.False(assigned.RootElement.GetProperty("alreadyAssigned").GetBoolean());
        Assert.True(assigned.RootElement.GetProperty("usageLocationSet").GetBoolean());
        Assert.Equal(4, assigned.RootElement.EnumerateObject().Count());

        using var had = JsonDocument.Parse(EntraWriteGate.LicenceResult(SkuGuid, "O365_BUSINESS_PREMIUM", alreadyAssigned: true, usageLocationSet: false));
        Assert.True(had.RootElement.GetProperty("alreadyAssigned").GetBoolean());
        Assert.False(had.RootElement.GetProperty("usageLocationSet").GetBoolean());
    }

    // ── The switch, the ceiling and the order of the work ──

    [Fact]
    public void It_has_a_switch_of_its_own_that_is_off_until_chosen_and_goes_off_with_the_first()
    {
        Assert.Equal("EntraWrites.Licences.Enabled", EntraWriteSwitch.Licences.Key);
        Assert.Equal("EntraWrites.Licences.Enabled.LastChange", EntraWriteSwitch.Licences.LastChangeKey);
        Assert.Equal("Assign a licence to an account in Microsoft Entra when IdentityCenter asks, when true.", EntraWriteSwitch.Licences.Description);
        Assert.Equal("Entra licence assignment", EntraWriteSwitch.Licences.Subject);
        Assert.Equal("EntraLicenceAssignmentSwitchedOn", EntraWriteSwitch.Licences.AuditOn);
        Assert.Equal("EntraLicenceAssignmentSwitchedOff", EntraWriteSwitch.Licences.AuditOff);
        // In the list the first switch takes off with it, and the list the Configuration page draws.
        Assert.Contains(EntraWriteSwitch.Licences, EntraWriteSwitch.Dependents);
        Assert.Equal("ApplyEntraWrite: this job server does not assign licences yet. An administrator switches that on in Conduit, under Configuration, General.",
            EntraWriteGate.LicencesSwitchedOff);

        // Asked before any credential is looked up, so nothing is read and nothing is sent while it is off.
        var executor = Source("src/Conduit.Web/Services/EntraAgentWriteExecutor.cs");
        var sw = executor.IndexOf("if (op == EntraWriteGate.OpAssignLicence && !await _switch.IsOnAsync(EntraWriteSwitch.Licences))\n            return (false, EntraWriteGate.LicencesSwitchedOff);", StringComparison.Ordinal);
        var mapping = executor.IndexOf("_credentialMap.GetTenantIdByNameAsync", StringComparison.Ordinal);
        var credential = executor.IndexOf("EntraDirectoryWriter.CreateAsync(_protector", StringComparison.Ordinal);
        Assert.True(sw > 0 && mapping > sw && credential > mapping);
    }

    [Fact]
    public void The_configuration_page_names_the_choice_and_what_it_does()
    {
        var page = Source("src/Conduit.Web/Pages/Configuration.razor");
        Assert.Contains("ReferenceEquals(choice, EntraWriteSwitch.Licences) ? \"Also assign licences\"", page);
        Assert.Contains("Assigning a licence is a separate choice.", page);
        Assert.Contains("gives a member account one licence of a product the organisation holds while a licence of it is free; a guest is not given one. It sets the account's usage location only when the account has none, never changes one it has, and never sets one on an administrator's account or one synced from on-premises Active Directory. It takes no licence away, and it assigns at most \",\n            EntraWriteGate.MaxLicenceAssignmentsPerHour.ToString(), \" licences in an hour and \", EntraWriteGate.MaxLicenceAssignmentsPerDay.ToString(), \" in a day.\")", page);
        Assert.Contains("Whoever may assign a licence in IdentityCenter can assign one, which the organisation pays for, in every Entra tenant this job server holds a credential for.", page);
        // Three texts per choice, and the licence choice is named in each: it never falls through to another choice's words.
        Assert.Equal(3, page.Split("ReferenceEquals(choice, EntraWriteSwitch.Licences)").Length - 1);
    }

    [Fact]
    public void It_has_a_ceiling_of_its_own()
    {
        Assert.Equal(30, EntraWriteGate.MaxLicenceAssignmentsPerHour);
        Assert.Equal("ApplyEntraWrite: refused: this job server has assigned as many licences as it assigns in an hour. Try again later, or assign it in Microsoft Entra.",
            EntraWriteGate.LicenceCeilingReached);
        var executor = Source("src/Conduit.Web/Services/EntraAgentWriteExecutor.cs");
        Assert.Contains("private static readonly SlidingCeiling LicenceCeiling = new(EntraWriteGate.MaxLicenceAssignmentsPerHour, TimeSpan.FromHours(1));", executor);

        // And one for the day, taken first: a place of the hour is never spent on an assignment the day refuses.
        Assert.Equal(100, EntraWriteGate.MaxLicenceAssignmentsPerDay);
        Assert.Equal("ApplyEntraWrite: refused: this job server has assigned as many licences as it assigns in one day. Try again tomorrow, or assign it in Microsoft Entra.",
            EntraWriteGate.LicenceDayCeilingReached);
        Assert.Contains("private static readonly SlidingCeiling LicenceDayCeiling = new(EntraWriteGate.MaxLicenceAssignmentsPerDay, TimeSpan.FromDays(1));", executor);
        Assert.Contains("if (ceilingRefusal is null && !LicenceDayCeiling.TryTake(DateTime.UtcNow)) ceilingRefusal = EntraWriteGate.LicenceDayCeilingReached;\n                    if (ceilingRefusal is null && !LicenceCeiling.TryTake(DateTime.UtcNow)) ceilingRefusal = EntraWriteGate.LicenceCeilingReached;", executor);
        var day = new SlidingCeiling(EntraWriteGate.MaxLicenceAssignmentsPerDay, TimeSpan.FromDays(1));
        var dayStart = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < EntraWriteGate.MaxLicenceAssignmentsPerDay; i++) Assert.True(day.TryTake(dayStart.AddMinutes(i)));
        Assert.False(day.TryTake(dayStart.AddHours(23)));
        Assert.True(day.TryTake(dayStart.AddHours(24)));

        // The ceiling this is: the set number in an hour, and no more.
        var ceiling = new SlidingCeiling(EntraWriteGate.MaxLicenceAssignmentsPerHour, TimeSpan.FromHours(1));
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < EntraWriteGate.MaxLicenceAssignmentsPerHour; i++) Assert.True(ceiling.TryTake(start.AddSeconds(i)));
        Assert.False(ceiling.TryTake(start.AddMinutes(59)));
        Assert.True(ceiling.TryTake(start.AddMinutes(60)));
    }

    [Fact]
    public void The_executor_reads_first_answers_an_account_that_has_it_without_a_send_and_takes_a_place_only_to_send()
    {
        var executor = Source("src/Conduit.Web/Services/EntraAgentWriteExecutor.cs");
        var arm = executor.IndexOf("case EntraWriteGate.OpAssignLicence:", StringComparison.Ordinal);
        var end = executor.IndexOf("case EntraWriteGate.OpAddOwner when", arm, StringComparison.Ordinal);
        Assert.True(arm > 0 && end > arm);
        var body = executor[arm..end];

        var read = body.IndexOf("await writer.GetAccountLicenceFactsAsync(target, ct);", StringComparison.Ordinal);
        var plan = body.IndexOf("EntraWriteGate.PlanLicence(holder, holder is null ? null : await writer.GetProductsAsync(ct), skuId, payload.UsageLocation);", StringComparison.Ordinal);
        var refused = body.IndexOf("return (false, licenceRefusal!);", StringComparison.Ordinal);
        var already = body.IndexOf("if (plan.AlreadyAssigned)", StringComparison.Ordinal);
        var alreadyReturn = body.IndexOf("return (true, $\"The Entra account [{holder!.DisplayName}] already had a licence of {plan.PartNumber}.\");", StringComparison.Ordinal);
        var edit = body.IndexOf("EntraWriteGate.CheckUsageLocationEdit(await writer.GetAccountFactsAsync(target, ct));", StringComparison.Ordinal);
        var ceiling = body.IndexOf("LicenceDayCeiling.TryTake(DateTime.UtcNow)", StringComparison.Ordinal);
        var refusedLate = body.IndexOf("return (false, ceilingRefusal);", StringComparison.Ordinal);
        var usage = body.IndexOf("await writer.SetUsageLocationAsync(target, location, ct);", StringComparison.Ordinal);
        var send = body.IndexOf("await writer.AssignLicenceAsync(target, skuId, ct);", StringComparison.Ordinal);
        Assert.True(read >= 0 && plan > read && refused > plan && already > refused && alreadyReturn > already
            && edit > alreadyReturn && ceiling > edit && refusedLate > ceiling && usage > refusedLate && send > usage,
            "read, plan, refuse, answer an account that has it, the attribute rule, both ceilings, refuse, usage location, send: in that order");
        // The attribute rule is read only when a usage location would be set: the licence alone does not ask it.
        Assert.Contains("string? ceilingRefusal = plan.UsageLocationToSet is null ? null\n                        : EntraWriteGate.CheckUsageLocationEdit(", body);

        // One place sends each, and the usage location is sent only inside the plan's own condition.
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(executor, @"writer\.AssignLicenceAsync\("));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(executor, @"writer\.SetUsageLocationAsync\("));
        Assert.True(body.IndexOf("if (plan.UsageLocationToSet is { } location)", StringComparison.Ordinal) is var guard && guard > refusedLate && guard < usage);
        // Both answers that succeed leave a result behind; a refusal leaves none.
        Assert.Equal(2, body.Split("LastResultJson = EntraWriteGate.LicenceResult(").Length - 1);
        // Assigning takes no licence away. (ENTRA-LEAVER-STEPS-01 added an operation of its own that does, for a leaver; it is not this one.)
        Assert.DoesNotContain("RemoveLicen", body);
    }

    private static string Source(string relative, [CallerFilePath] string thisFile = "") =>
        File.ReadAllText(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relative.Replace('/', Path.DirectorySeparatorChar)))).Replace("\r\n", "\n");

    // ── LICENCE-USAGE-LOCATION-WAIT-01 (first live licence, 2026-12-30) ──

    private static Microsoft.Graph.Models.ODataErrors.ODataError Answer(string said) =>
        new() { Error = new Microsoft.Graph.Models.ODataErrors.MainError { Message = said } };

    [Fact]
    public void Only_Microsoft_Entras_answer_that_the_usage_location_is_not_valid_is_asked_again()
    {
        Assert.True(EntraWriteGate.IsUsageLocationNotRegisteredYet(Answer("License assignment cannot be done for user with invalid usage location.")));
        Assert.False(EntraWriteGate.IsUsageLocationNotRegisteredYet(Answer("Subscription with SKU does not have any available licenses.")));
        Assert.False(EntraWriteGate.IsUsageLocationNotRegisteredYet(new InvalidOperationException("invalid usage location")));   // not Microsoft's answer
        Assert.False(EntraWriteGate.IsUsageLocationNotRegisteredYet(null));
        // A minute in all, and never without end.
        Assert.Equal(4, EntraWriteGate.UsageLocationWaits.Count);
        Assert.Equal(TimeSpan.FromSeconds(60), EntraWriteGate.UsageLocationWaits.Aggregate(TimeSpan.Zero, (sum, wait) => sum + wait));
    }

    [Fact]
    public void A_licence_is_asked_for_again_only_after_this_command_set_the_usage_location()
    {
        var executor = Source("src/Conduit.Web/Services/EntraAgentWriteExecutor.cs");
        Assert.Contains("catch (Exception notYet) when (plan.UsageLocationToSet is not null && attempt < EntraWriteGate.UsageLocationWaits.Count\n                                                           && EntraWriteGate.IsUsageLocationNotRegisteredYet(notYet))", executor);
        Assert.Contains("await Task.Delay(EntraWriteGate.UsageLocationWaits[attempt], ct);", executor);
        // One ask per turn of the loop, and a refusal that is still there after the waits is said as before: half was done.
        Assert.Equal(1, executor.Split("await writer.AssignLicenceAsync(target, skuId, ct);").Length - 1);
        Assert.True(executor.IndexOf("await Task.Delay(EntraWriteGate.UsageLocationWaits[attempt], ct);", StringComparison.Ordinal)
            < executor.IndexOf("return (false, EntraWriteGate.LicenceNotAssignedAfterUsageLocation(plan));", StringComparison.Ordinal));
    }

    // ── ENTRA-LEAVER-STEPS-01: ending a leaver's sessions and taking their own licences away ──

    private static string LeaverPayload(string operation, string cls = "user") =>
        "{\"schemaVersion\":1,\"sourceConnectionName\":\"Example Entra\",\"connectionId\":\"c1\",\"operation\":\"" + operation + "\",\"objectClass\":\"" + cls + "\",\"objectGuid\":\"" + UserId + "\"}";

    [Theory]
    [InlineData("RevokeSignInSessions")]
    [InlineData("RemoveLicenses")]
    public void A_leaver_step_parses_for_a_user_account_only_and_is_refused_for_an_administrators(string operation)
    {
        Assert.Equal(operation, EntraWriteGate.Parse(LeaverPayload(operation)).Payload!.Operation);
        Assert.Contains("applies to a user account", Refusal(LeaverPayload(operation, "group")));
        Assert.False(EntraWriteGate.IsPrivileged(operation));
        Assert.False(EntraWriteGate.IsAccountRemoval(operation));

        Assert.Null(EntraWriteGate.CheckLeaverStep(new EntraDirectoryWriter.AccountFacts("John Smith", false, false), operation));
        // A synced account's sessions and licences are Microsoft Entra's own, so it is not refused for being synced.
        Assert.Null(EntraWriteGate.CheckLeaverStep(new EntraDirectoryWriter.AccountFacts("John Smith", false, false, SyncedFromOnPremises: true), operation));
        Assert.Equal("ApplyEntraWrite: refused: the account was not found in Entra.", EntraWriteGate.CheckLeaverStep(null, operation));
        var what = operation == "RevokeSignInSessions" ? "End its sign-in sessions" : "Remove its licences";
        Assert.Equal($"ApplyEntraWrite: refused: this account holds an admin role. {what} in Microsoft Entra.", EntraWriteGate.CheckLeaverStep(new EntraDirectoryWriter.AccountFacts("A", true, false), operation));
        Assert.Equal($"ApplyEntraWrite: refused: this account is in a group that can be given admin roles. {what} in Microsoft Entra.", EntraWriteGate.CheckLeaverStep(new EntraDirectoryWriter.AccountFacts("A", false, true), operation));
    }

    [Fact]
    public void What_was_removed_is_said_with_what_a_group_still_gives()
    {
        Assert.Equal("Removed 2 licences from the Entra account [John Smith].", EntraWriteGate.LicencesRemovedMessage("John Smith", 2, 0));
        Assert.Equal("Removed 1 licence from the Entra account [John Smith]. It still holds 1 through a group; taking it out of the group takes that away.", EntraWriteGate.LicencesRemovedMessage("John Smith", 1, 1));
        Assert.Equal("The Entra account [John Smith] held no licence of its own, so none was removed. It still holds 2 through a group; taking it out of the group takes those away.", EntraWriteGate.LicencesRemovedMessage("John Smith", 0, 2));
        using var result = JsonDocument.Parse(EntraWriteGate.LicencesRemovedResult(new[] { SkuGuid }, 1));
        Assert.Equal(Sku, result.RootElement.GetProperty("removedSkuIds")[0].GetString());
        Assert.Equal(1, result.RootElement.GetProperty("throughGroups").GetInt32());
    }

    [Fact]
    public void The_leaver_steps_have_no_switch_of_their_own_and_read_the_account_before_anything_is_sent()
    {
        var executor = Source("src/Conduit.Web/Services/EntraAgentWriteExecutor.cs");
        // Licences away: the licences switch. Sessions: the first switch alone, which every command is under.
        Assert.Contains("if (op == EntraWriteGate.OpRemoveLicences && !await _switch.IsOnAsync(EntraWriteSwitch.Licences))\n            return (false, EntraWriteGate.LicencesSwitchedOff);", executor);
        Assert.DoesNotContain("OpRevokeSessions && !await _switch", executor);
        Assert.Equal(5, EntraWriteSwitch.Dependents.Count);
        var body = executor[executor.IndexOf("case EntraWriteGate.OpRevokeSessions:", StringComparison.Ordinal)..executor.IndexOf("case EntraWriteGate.OpAddMember:", StringComparison.Ordinal)];
        var read = body.IndexOf("EntraWriteGate.CheckLeaverStep(leaver, op)", StringComparison.Ordinal);
        Assert.True(read > 0 && read < body.IndexOf("await writer.RevokeSignInSessionsAsync(target, ct)", StringComparison.Ordinal));
        Assert.True(read < body.IndexOf("await writer.RemoveLicencesAsync(target, taking, ct);", StringComparison.Ordinal));
        // Only what the account holds of its own is named in the removal, and nothing is sent when it holds none.
        Assert.Contains("if (taking.Count > 0)", body);
        var writer = Source("src/Conduit.Connectors.EntraID/EntraDirectoryWriter.cs");
        Assert.Contains("if (string.IsNullOrWhiteSpace(state.AssignedByGroup)) direct.Add(sku); else grouped.Add(sku);", writer);
        Assert.Contains("AddLicenses = new List<AssignedLicense>(),\n            RemoveLicenses = skuIds.Select(s => (Guid?)s).ToList(),", writer);
    }

    // ── ENTRA-POLICY-LICENCES-01: one named licence, as a deprovisioning policy takes them ──

    [Fact]
    public void A_removal_may_name_one_product_and_then_takes_only_that_one()
    {
        string With(string extra) => LeaverPayload("RemoveLicenses").TrimEnd('}') + "," + extra + "}";
        Assert.Null(EntraWriteGate.Parse(LeaverPayload("RemoveLicenses")).Payload!.SkuId);
        Assert.Null(EntraWriteGate.Parse(With("\"skuId\":\"  \"")).Payload!.SkuId);   // blank is none
        Assert.Equal(Sku, EntraWriteGate.Parse(With("\"skuId\":\"" + Sku.ToUpperInvariant() + "\"")).Payload!.SkuId);
        Assert.Equal("ApplyEntraWrite: skuId is not a valid id.", Refusal(With("\"skuId\":\"business-basic\"")));

        var executor = Source("src/Conduit.Web/Services/EntraAgentWriteExecutor.cs");
        var body = executor[executor.IndexOf("case EntraWriteGate.OpRevokeSessions:", StringComparison.Ordinal)..executor.IndexOf("case EntraWriteGate.OpAddMember:", StringComparison.Ordinal)];
        // Named or not, only what the account holds of its own is ever sent.
        Assert.Contains("taking = own.Direct.Where(s => s == one).ToList();", body);
        Assert.Contains("await writer.RemoveLicencesAsync(target, taking, ct);", body);
        Assert.DoesNotContain("RemoveLicencesAsync(target, own.Direct", body);
    }
}
