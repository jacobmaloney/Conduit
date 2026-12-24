using Conduit.Connectors.EntraID;
using Conduit.Web.Services;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>
/// INTUNE-ACTIONS-01: every refusal of an Intune device action that needs neither a database nor Graph, each with its
/// reason, and the cases that pass. Retire and wipe cannot be undone, so they need the privileged marker, the serial
/// number of the approved device, a live serial that matches it, and (wipe) a device the company owns.
/// </summary>
public class IntuneActionGateTests
{
    private const string DeviceId = "0f8fad5b-d9cb-469f-a165-70867728950e";
    private const string AutopilotId = "7c9e6679-7425-40de-944b-e07fc1f90ae7";

    private static string Payload(string operation, bool? privileged = null, string? serial = null,
        string? deviceId = DeviceId, string? groupTag = null, string? autopilotId = null, int schema = 1, string? connection = "Contoso Entra")
    {
        var parts = new List<string>
        {
            $"\"schemaVersion\":{schema}",
            $"\"operation\":\"{operation}\""
        };
        if (connection != null) parts.Add($"\"sourceConnectionName\":\"{connection}\"");
        if (deviceId != null) parts.Add($"\"managedDeviceId\":\"{deviceId}\"");
        if (autopilotId != null) parts.Add($"\"autopilotDeviceId\":\"{autopilotId}\"");
        if (groupTag != null) parts.Add($"\"groupTag\":\"{groupTag}\"");
        if (serial != null) parts.Add($"\"expectedSerialNumber\":\"{serial}\"");
        if (privileged != null) parts.Add($"\"privileged\":{(privileged.Value ? "true" : "false")}");
        return "{" + string.Join(",", parts) + "}";
    }

    private static string Refusal(string? json)
    {
        var (p, refusal) = IntuneActionGate.Parse(json);
        Assert.Null(p);
        return refusal!;
    }

    [Theory]
    [InlineData(null, "empty payload")]
    [InlineData("", "empty payload")]
    [InlineData("{not json", "malformed payload JSON")]
    [InlineData("{\"schemaVersion\":1,\"operation\":\"SyncDevice\",}", "malformed payload JSON")]
    public void Malformed_payloads_are_refused(string? json, string reason)
    {
        Assert.Contains(reason, Refusal(json));
    }

    [Fact]
    public void An_oversized_payload_is_refused()
    {
        Assert.Contains("exceeds 16 KB", Refusal("{\"pad\":\"" + new string('x', 17 * 1024) + "\"}"));
    }

    [Fact]
    public void Only_schema_version_1_is_accepted()
    {
        Assert.Contains("unsupported schemaVersion 2", Refusal(Payload(IntuneActionGate.OpSync, schema: 2)));
    }

    [Theory]
    [InlineData("DeleteDevice")]
    [InlineData("ResetPasscode")]
    [InlineData("syncdevice")]      // the operation list is exact
    [InlineData("")]
    public void Operations_outside_the_closed_list_are_refused(string op)
    {
        Assert.Contains("is not allowed", Refusal(Payload(op)));
    }

    [Fact]
    public void A_missing_connection_is_refused()
    {
        Assert.Contains("sourceConnectionName is missing", Refusal(Payload(IntuneActionGate.OpSync, connection: null)));
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("0f8fad5b-d9cb-469f-a165-70867728950e/wipe")]
    [InlineData("../managedDevices")]
    public void A_device_id_that_is_not_an_id_is_refused(string id)
    {
        Assert.Contains("managedDeviceId is not a valid id", Refusal(Payload(IntuneActionGate.OpSync, deviceId: id)));
    }

    [Theory]
    [InlineData("RetireDevice")]
    [InlineData("WipeDevice")]
    public void Retire_and_wipe_need_the_privileged_marker(string op)
    {
        Assert.Contains("cannot be undone and requires an approved, privileged", Refusal(Payload(op, serial: "5CD1234XYZ")));
        Assert.Contains("cannot be undone and requires an approved, privileged", Refusal(Payload(op, privileged: false, serial: "5CD1234XYZ")));
    }

    [Theory]
    [InlineData("RetireDevice")]
    [InlineData("WipeDevice")]
    public void Retire_and_wipe_need_the_approved_serial_number(string op)
    {
        Assert.Contains("requires expectedSerialNumber", Refusal(Payload(op, privileged: true)));
    }

    [Theory]
    [InlineData("SyncDevice")]
    [InlineData("RestartDevice")]
    public void Sync_and_restart_need_no_marker(string op)
    {
        var (p, refusal) = IntuneActionGate.Parse(Payload(op));
        Assert.Null(refusal);
        Assert.Equal(op, p!.Operation);
    }

    [Fact]
    public void A_group_tag_needs_the_privileged_marker()
    {
        Assert.Contains("changes which policies reach the device and requires an approved, privileged",
            Refusal(Payload(IntuneActionGate.OpSetGroupTag, deviceId: null, groupTag: "Sales", autopilotId: AutopilotId)));
    }

    [Theory]
    [InlineData("Sales EMEA")]
    [InlineData("kiosk-01_v2.1")]
    public void A_plain_group_tag_passes(string tag)
    {
        var (p, refusal) = IntuneActionGate.Parse(Payload(IntuneActionGate.OpSetGroupTag, privileged: true, deviceId: null, groupTag: tag, autopilotId: AutopilotId));
        Assert.Null(refusal);
        Assert.Equal(tag, p!.GroupTag);
    }

    [Theory]
    [InlineData("Sales\\\" -or (device.devicePhysicalIds -any _ -contains \\\"x")]   // rule syntax
    [InlineData("tag;drop")]
    public void A_group_tag_with_rule_syntax_is_refused(string tag)
    {
        Assert.Contains("groupTag must be", Refusal(Payload(IntuneActionGate.OpSetGroupTag, privileged: true, deviceId: null, groupTag: tag, autopilotId: AutopilotId)));
    }

    [Fact]
    public void A_group_tag_over_64_characters_is_refused()
    {
        Assert.Contains("groupTag must be", Refusal(Payload(IntuneActionGate.OpSetGroupTag, privileged: true, deviceId: null, groupTag: new string('a', 65), autopilotId: AutopilotId)));
    }

    // ── the live target check ────────────────────────────────────────────────

    private static IntuneDeviceWriter.DeviceFacts Device(string? serial, string? owner = "company") =>
        new("LAPTOP-4471", serial, owner);

    [Theory]
    [InlineData("RetireDevice")]
    [InlineData("WipeDevice")]
    public void The_approved_device_passes_the_target_check(string op)
    {
        Assert.Null(IntuneActionGate.CheckTarget(op, "5CD1234XYZ", Device("5CD1234XYZ")));
        Assert.Null(IntuneActionGate.CheckTarget(op, " 5cd1234xyz ", Device("5CD1234XYZ")));   // case and spacing
    }

    [Theory]
    [InlineData("RetireDevice")]
    [InlineData("WipeDevice")]
    public void Another_device_is_refused(string op)
    {
        Assert.Contains("does not match the approved device", IntuneActionGate.CheckTarget(op, "5CD1234XYZ", Device("PF3ABCDE")));
    }

    [Fact]
    public void A_device_Intune_no_longer_has_is_refused()
    {
        Assert.Contains("not found in Intune", IntuneActionGate.CheckTarget(IntuneActionGate.OpWipe, "5CD1234XYZ", null));
    }

    [Fact]
    public void A_device_without_a_serial_number_cannot_be_confirmed()
    {
        Assert.Contains("no serial number", IntuneActionGate.CheckTarget(IntuneActionGate.OpRetire, "5CD1234XYZ", Device(null)));
    }

    [Fact]
    public void A_personal_device_is_never_wiped_but_can_be_retired()
    {
        var personal = Device("5CD1234XYZ", owner: "personal");
        Assert.Contains("personally owned. Retire it instead", IntuneActionGate.CheckTarget(IntuneActionGate.OpWipe, "5CD1234XYZ", personal));
        Assert.Null(IntuneActionGate.CheckTarget(IntuneActionGate.OpRetire, "5CD1234XYZ", personal));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData(null)]
    public void A_device_whose_ownership_Intune_does_not_know_is_never_wiped(string? owner)
    {
        var device = Device("5CD1234XYZ", owner: owner);
        Assert.Contains("does not record the device as company owned", IntuneActionGate.CheckTarget(IntuneActionGate.OpWipe, "5CD1234XYZ", device));
        Assert.Null(IntuneActionGate.CheckTarget(IntuneActionGate.OpRetire, "5CD1234XYZ", device));
    }

    [Fact]
    public void Sync_and_restart_skip_the_target_check()
    {
        Assert.Null(IntuneActionGate.CheckTarget(IntuneActionGate.OpSync, null, null));
        Assert.Null(IntuneActionGate.CheckTarget(IntuneActionGate.OpRestart, null, null));
    }
    // INTUNE-ACTION-SWITCH-01: this job server's own switches. Before them, a credential stored for reading a tenant
    // started acting on that tenant's devices the moment IdentityCenter could send a command: nothing here chose it.
    [Theory]
    [InlineData(IntuneActionGate.OpSync)]
    [InlineData(IntuneActionGate.OpRestart)]
    [InlineData(IntuneActionGate.OpRetire)]
    [InlineData(IntuneActionGate.OpWipe)]
    [InlineData(IntuneActionGate.OpSetGroupTag)]
    public void With_device_actions_switched_off_every_operation_is_refused_whatever_the_second_switch_says(string operation)
    {
        Assert.Equal(IntuneActionGate.ActionsOffRefusal, IntuneActionGate.SwitchRefusal(operation, actionsOn: false, irreversibleOn: false));
        Assert.Equal(IntuneActionGate.ActionsOffRefusal, IntuneActionGate.SwitchRefusal(operation, actionsOn: false, irreversibleOn: true));
    }

    [Theory]
    [InlineData(IntuneActionGate.OpRetire)]
    [InlineData(IntuneActionGate.OpWipe)]
    [InlineData(IntuneActionGate.OpSetGroupTag)]
    public void Retire_wipe_and_the_group_tag_need_the_second_switch_as_well(string operation)
    {
        Assert.Equal(IntuneActionGate.IrreversibleOffRefusal, IntuneActionGate.SwitchRefusal(operation, actionsOn: true, irreversibleOn: false));
        Assert.Null(IntuneActionGate.SwitchRefusal(operation, actionsOn: true, irreversibleOn: true));
    }

    [Theory]
    [InlineData(IntuneActionGate.OpSync)]
    [InlineData(IntuneActionGate.OpRestart)]
    public void A_check_in_and_a_restart_need_the_first_switch_only(string operation)
    {
        Assert.Null(IntuneActionGate.SwitchRefusal(operation, actionsOn: true, irreversibleOn: false));
    }

    [Fact]
    public void The_executor_asks_the_switches_before_it_reads_a_credential()
    {
        var source = System.IO.File.ReadAllText(System.IO.Path.Combine(RepoRoot(), "src", "Conduit.Web", "Services", "IntuneAgentActionExecutor.cs"));
        var gate = source.IndexOf("IntuneActionGate.SwitchRefusal(op, actionsOn, irreversibleOn)", System.StringComparison.Ordinal);
        var credential = source.IndexOf("_credentialMap.GetTenantIdByNameAsync(connection)", System.StringComparison.Ordinal);
        Assert.True(gate > 0 && credential > gate, "the switch is asked first");
        // Unreadable, absent or open access: off. The second is never on while the first is off.
        var sw = System.IO.File.ReadAllText(System.IO.Path.Combine(RepoRoot(), "src", "Conduit.Web", "Services", "IntuneActionSwitch.cs"));
        Assert.Contains("if (_openAccess.IsEnabled) return (false, false);", sw);
        Assert.Contains("return (actions, actions && ScriptRunSwitch.IsOn(await _configuration.GetAsync(IrreversibleKey)));", sw);
        Assert.Contains("return (false, false);", sw[sw.IndexOf("catch (Exception ex)", System.StringComparison.Ordinal)..]);
    }

    private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        System.IO.Path.GetFullPath(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(here)!, "..", ".."));
}
