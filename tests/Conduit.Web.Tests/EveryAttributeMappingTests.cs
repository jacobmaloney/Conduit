using System.Runtime.CompilerServices;
using Conduit.Core.SyncModels;
using Conduit.Sync.Connectors;
using Conduit.Web.Services;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>
/// MAP-EVERY-ATTRIBUTE-01 (Jacob 2026-12-22: "use the automap, maybe a check mark to get extended attributes as
/// well"): with the box ticked, Auto-Fill follows the template's rows with one row per attribute the source has for
/// the class. No second button.
/// </summary>
public class EveryAttributeMappingTests
{
    private static AttributeMapping Row(string source, string sink) => new() { SourceAttribute = source, SinkAttribute = sink };

    [Fact]
    public void Every_text_attribute_of_the_class_is_carried_through_under_its_own_name_once()
    {
        var schema = new[]
        {
            new DirectorySchemaAttribute("pager", "String", true, false),
            new DirectorySchemaAttribute("extensionAttribute1", "String", true, false),
            new DirectorySchemaAttribute("givenName", "String", true, false),           // the template maps it already
            new DirectorySchemaAttribute("mail", "String", true, false),                // mapped as a target already
            new DirectorySchemaAttribute("accountExpires", "LargeInteger", true, false),
            new DirectorySchemaAttribute("otherTelephone", "String", false, false),
        };
        var already = new[] { Row("givenName", "FirstName"), Row("userPrincipalName", "mail") };

        var rows = EveryAttributeMapping.FromSchema(schema, already);

        Assert.Equal(new[] { "accountExpires", "extensionAttribute1", "otherTelephone", "pager" }, rows.Select(r => r.SourceAttribute));
        Assert.All(rows, r => Assert.Equal(r.SourceAttribute, r.SinkAttribute));
        Assert.Equal(new[] { 1, 2, 3, 4 }, rows.Select(r => r.SortOrder));   // after the rows that are there
    }

    [Fact]
    public void A_secret_bytes_or_a_value_the_directory_only_works_out_is_never_added()
    {
        var schema = new[]
        {
            new DirectorySchemaAttribute("unicodePwd", "String", true, false),
            new DirectorySchemaAttribute("ms-Mcs-AdmPwd", "String", true, false),
            new DirectorySchemaAttribute("msDS-ManagedPassword", "Binary", true, true),
            new DirectorySchemaAttribute("thumbnailPhoto", "Binary", true, false),
            new DirectorySchemaAttribute("userCertificate", "Binary", false, false),
            new DirectorySchemaAttribute("objectGUID", "Binary", true, false),
            new DirectorySchemaAttribute("canonicalName", "String", false, true),
            new DirectorySchemaAttribute("tokenGroups", "Sid", false, true),
            new DirectorySchemaAttribute("proxiedObjectName", "Other", true, false),
            new DirectorySchemaAttribute("department", "String", true, false),
        };
        Assert.Equal(new[] { "department" }, EveryAttributeMapping.FromSchema(schema, Array.Empty<AttributeMapping>()).Select(r => r.SourceAttribute));
    }

    [Fact]
    public void A_source_without_a_schema_answers_with_the_fields_of_the_records_it_reads()
    {
        var rows = EveryAttributeMapping.FromNames(new[] { "displayName", "usageLocation", "USAGELOCATION", "_source", "_sourceConnection", " ", null, "passwordProfile", "employeeHireDate" },
            new[] { Row("displayName", "DisplayName") });
        Assert.Equal(new[] { "employeeHireDate", "usageLocation" }, rows.Select(r => r.SourceAttribute));
    }

    [Fact]
    public void The_operator_is_told_what_the_box_added_or_why_it_added_nothing()
    {
        Assert.Contains("could not be read", EveryAttributeMapping.Note(0, sourceAnswered: false));
        Assert.Contains("already mapped", EveryAttributeMapping.Note(0, sourceAnswered: true));
        Assert.StartsWith("1 more attribute ", EveryAttributeMapping.Note(1, sourceAnswered: true));
        Assert.StartsWith("412 more attributes ", EveryAttributeMapping.Note(412, sourceAnswered: true));
    }

    [Fact]
    public void The_lists_offer_every_attribute_the_source_has_and_Refresh_reads_it_again_without_changing_a_row()
    {
        // MAP-EDITOR-LISTS-01 (Jacob 2026-12-22: "I can't refresh attributes, the drop down does not show all attributes").
        var schema = new[]
        {
            new DirectorySchemaAttribute("pager", "String", true, false),
            new DirectorySchemaAttribute("unicodePwd", "String", true, false),
            new DirectorySchemaAttribute("thumbnailPhoto", "Binary", true, false),
            new DirectorySchemaAttribute("canonicalName", "String", false, true),
            new DirectorySchemaAttribute("department", "String", true, false),
        };
        Assert.Equal(new[] { "department", "pager" }, EveryAttributeMapping.Carried(schema));
        Assert.Equal(new[] { "displayName", "usageLocation" }, EveryAttributeMapping.Carried(new[] { "usageLocation", "displayName", "USAGELOCATION", "_source", null }));
        Assert.Contains("No row was changed.", EveryAttributeMapping.RefreshNote(872, sourceAnswered: true));
        Assert.Contains("could not be read", EveryAttributeMapping.RefreshNote(0, sourceAnswered: false));

        var page = Read("src/Conduit.Web/Pages/Sync/SyncProjects.razor");
        var refresh = page[page.IndexOf("private async Task RefreshMappingModal(Guid stepId)", StringComparison.Ordinal)..];
        refresh = refresh[..refresh.IndexOf("private readonly Dictionary<Guid, IReadOnlyList<string>> sourceAttributeNames", StringComparison.Ordinal)];
        Assert.Contains("await LoadSourceAttributeNamesAsync(stepId, refresh: true)", refresh);
        Assert.DoesNotContain("AutoMapStepForClass", refresh);   // it used to run Auto-Fill a second time
        Assert.DoesNotContain("stepMappings[", refresh);
        // Both lists and the builder offer the source's names.
        Assert.Contains("Select(m => m.SinkAttribute).Concat(SourceAttributeNamesOf(stepId))", page);
        Assert.Contains("Select(m => m.SourceAttribute).Concat(SourceAttributeNamesOf(stepId)))", page);
        Assert.Contains("Fields(GetStepMappings(stepId).Select(m => m.SourceAttribute).Concat(SourceAttributeNamesOf(stepId)), samples)", page);
    }

    [Fact]
    public void The_box_is_part_of_Auto_Fill_and_adds_no_button()
    {
        var page = Read("src/Conduit.Web/Pages/Sync/SyncProjects.razor");
        Assert.Contains("<input type=\"checkbox\" id=\"autoFillEveryAttribute\" checked=\"@autoFillEveryAttribute\"", page);
        Assert.Contains("<label class=\"icb-form-check-label\" for=\"autoFillEveryAttribute\">Every attribute of the class</label>", page);
        var fill = page[page.IndexOf("private async Task AutoMapStepForClass(Guid stepId)", StringComparison.Ordinal)..];
        fill = fill[..fill.IndexOf("private bool autoFillEveryAttribute;", StringComparison.Ordinal)];
        Assert.Contains("if (autoFillEveryAttribute && fromTemplate)", fill);
        Assert.Contains("await EveryAttributeRowsAsync(src!, stepId, stepClass, suggested)", fill);
        // The added rows are not marked as the template's.
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(fill, @"Where\(m => !everyAttributeIds\.Contains\(m\.Id\)\)").Count);
        // Active Directory answers from its schema, on the job server's own bind.
        Assert.Contains("GetRequiredService<Conduit.Web.Services.IDirectorySchemaWork>()", page);
    }

    private static string Read(string relative, [CallerFilePath] string thisFile = "") =>
        File.ReadAllText(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relative.Replace('/', Path.DirectorySeparatorChar)))).Replace(string.Concat((char)13, (char)10), ((char)10).ToString());
}
