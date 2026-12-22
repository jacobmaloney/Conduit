using Conduit.Core.SyncModels;
using Conduit.Web.Services;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>
/// "Add new rows only": a mapping that already has rows keeps every one as it is and gains the template rows it does
/// not have, after them. A target the mapping already writes is never mapped a second time.
/// </summary>
public class MappingAutoFillTests
{
    private static AttributeMapping Row(string source, string sink, int order = 0, string? transform = null) =>
        new() { Id = Guid.NewGuid(), SourceAttribute = source, SinkAttribute = sink, SortOrder = order, TransformExpr = transform };

    [Fact]
    public void Only_the_rows_the_mapping_does_not_have_are_added_after_the_ones_it_has()
    {
        var existing = new List<AttributeMapping> { Row("objectGUID", "SourceUniqueId", 0), Row("cn", "CN", 1), Row("mail", "Email", 2) };
        var suggested = new[] { Row("objectGUID", "SourceUniqueId"), Row("cn", "CN"), Row("mail", "Email"), Row("description", "Description"), Row("mobile", "MobilePhone") };

        var added = MappingAutoFill.MissingFrom(existing, suggested);

        Assert.Equal(new[] { "Description", "MobilePhone" }, added.Select(m => m.SinkAttribute).ToArray());
        Assert.Equal(new[] { 3, 4 }, added.Select(m => m.SortOrder).ToArray());
        Assert.Equal(new[] { 0, 1, 2 }, existing.Select(m => m.SortOrder).ToArray());
    }

    [Fact]
    public void A_target_the_operator_already_maps_is_left_to_the_operator_whatever_its_source_or_case()
    {
        var existing = new List<AttributeMapping> { Row("extensionAttribute3", "description", 5, transform: "Trim()") };
        var added = MappingAutoFill.MissingFrom(existing, new[] { Row("description", "Description"), Row("l", "City") });

        Assert.Equal(new[] { "City" }, added.Select(m => m.SinkAttribute).ToArray());
        Assert.Equal(6, added[0].SortOrder);
        Assert.Equal("extensionAttribute3", existing[0].SourceAttribute);
        Assert.Equal("Trim()", existing[0].TransformExpr);
    }

    [Fact]
    public void A_mapping_that_has_everything_gains_nothing_and_an_empty_one_gains_all_in_order()
    {
        var template = new[] { Row("cn", "CN"), Row("mail", "Email") };
        Assert.Empty(MappingAutoFill.MissingFrom(new List<AttributeMapping> { Row("cn", "CN"), Row("mail", "Email") }, template));

        var all = MappingAutoFill.MissingFrom(new List<AttributeMapping>(), new[] { Row("cn", "CN"), Row("mail", "Email") });
        Assert.Equal(new[] { 0, 1 }, all.Select(m => m.SortOrder).ToArray());
    }

    [Fact]
    public void The_template_naming_one_target_twice_adds_it_once_and_a_row_with_no_target_is_not_added()
    {
        var added = MappingAutoFill.MissingFrom(new List<AttributeMapping>(), new[] { Row("name", "CN"), Row("cn", "CN"), Row("x", "") });
        Assert.Equal(new[] { "name" }, added.Select(m => m.SourceAttribute).ToArray());
    }

    [Fact]
    public void A_steps_Auto_Fill_and_the_project_forms_both_offer_it_through_the_one_helper()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !Directory.Exists(Path.Combine(dir, "src", "Conduit.Web"))) dir = Path.GetDirectoryName(dir);
        var page = File.ReadAllText(Path.Combine(dir!, "src", "Conduit.Web", "Pages", "Sync", "SyncProjects.razor"));
        Assert.Contains("MappingAutoFill.MissingFrom(current, suggested)", page);
        Assert.Contains("MappingAutoFill.MissingFrom(mappingForm, suggested)", page);
        Assert.DoesNotContain("Cancel keeps what is there.\", BrandConfirmationModal.ConfirmIntent.Caution, \"Replace mappings\"", page);
    }

    // STEP-AUTOFILL-NOTE-01 (UC040-F78)
    [Theory]
    [InlineData(0, "This step already maps every attribute of the template; nothing was added.")]
    [InlineData(1, "Added 1 mapping the step did not have. Save changes to keep it.")]
    [InlineData(7, "Added 7 mappings the step did not have. Save changes to keep them.")]
    public void Add_new_rows_only_says_what_it_did(int added, string expected)
        => Assert.Equal(expected, MappingAutoFill.AddedNote(added));

    [Fact]
    public void The_result_is_shown_in_the_steps_own_dialog_not_on_the_form_behind_it()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !Directory.Exists(Path.Combine(dir, "src", "Conduit.Web"))) dir = Path.GetDirectoryName(dir);
        var page = File.ReadAllText(Path.Combine(dir!, "src", "Conduit.Web", "Pages", "Sync", "SyncProjects.razor"));
        Assert.Contains("stepAutoFillNote = (stepId, everyAttributeNote is null ? Conduit.Web.Services.MappingAutoFill.AddedNote(missing.Count)", page);   // MAP-EVERY-ATTRIBUTE-01 adds its own sentence when the box is ticked
        Assert.Contains("@if (stepAutoFillNote is { } autoFillNote && autoFillNote.StepId == smStepId)", page);
        // Both dialogs that carry an Auto-Fill button for a step show it: the mappings dialog and the step settings.
        Assert.Contains("@if (stepAutoFillNote is { } mmAutoFillNote && mmAutoFillNote.StepId == mmStepId)", page);
        Assert.DoesNotContain("formError = \"This step already maps every attribute", page);
    }

    [Fact]
    public void Closing_the_replace_or_add_question_without_choosing_changes_nothing()
    {
        // CONFIRM-CHOICE-01 (IdentityCenter UC040-F78): the close button used to answer the same as "Add new rows only".
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !Directory.Exists(Path.Combine(dir, "src", "Conduit.Web"))) dir = Path.GetDirectoryName(dir);
        var page = File.ReadAllText(Path.Combine(dir!, "src", "Conduit.Web", "Pages", "Sync", "SyncProjects.razor"));
        Assert.DoesNotContain("replaceOrAddModal!.ShowAsync(", page);
        Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(page, "replaceOrAddModal![.]ShowChoiceAsync[(]").Count);
        Assert.Contains("if (stepChoice is null) return;", page);
        Assert.Contains("if (choice is null) return;", page);
        Assert.True(page.IndexOf("if (stepChoice is null) return;", StringComparison.Ordinal) < page.IndexOf("var missing = Conduit.Web.Services.MappingAutoFill.MissingFrom(current, suggested);", StringComparison.Ordinal));
    }

    [Fact]
    public void A_step_is_told_what_the_template_holds_that_it_does_not_map()
    {
        // STEP-TEMPLATE-GAINED-01 (IdentityCenter UC040-F70).
        Assert.Null(MappingAutoFill.GainedNote(Array.Empty<string>(), "contact"));
        Assert.Equal("The template for contact has 1 attribute this step does not map: pager. Auto-Fill Mappings, then Add new rows only, adds them.",
            MappingAutoFill.GainedNote(new[] { "pager" }, "contact"));
        Assert.Equal("The template for contact has 3 attributes this step does not map: pager, ipPhone, info. Auto-Fill Mappings, then Add new rows only, adds them.",
            MappingAutoFill.GainedNote(new[] { "pager", "ipPhone", "info" }, "contact"));
        Assert.Equal("The template for user has 7 attributes this step does not map: a, b, c, d, e and 2 more. Auto-Fill Mappings, then Add new rows only, adds them.",
            MappingAutoFill.GainedNote(new[] { "a", "b", "c", "d", "e", "f", "g" }, "user"));

        var dir = AppContext.BaseDirectory;
        while (dir is not null && !Directory.Exists(Path.Combine(dir, "src", "Conduit.Web"))) dir = Path.GetDirectoryName(dir);
        var page = File.ReadAllText(Path.Combine(dir!, "src", "Conduit.Web", "Pages", "Sync", "SyncProjects.razor"));
        // Only a step that owns its mappings, has rows, and takes them from a template.
        Assert.Contains("@if (!mmInherit && TemplateGainedNote(mmStepId, mmRows) is { } mmGained)", page);
        Assert.Contains("if (rows.Count == 0 || StepById(stepId) is not { } step) return null;", page);
        Assert.Contains("if (Conduit.Web.Services.FileToPeopleMapping.Applies(src, snk, form.SinkTable)) return null;", page);
    }

    // MAP-ALL-STEPS-ADD-01
    [Fact]
    public void All_steps_note_says_what_was_added_kept_and_left_alone()
    {
        Assert.Equal("Added 40 mapping(s) across 3 step(s); the mappings that were there are kept. Save changes to keep the new ones.",
            MappingAutoFill.AllStepsNote(3, 40, 0, 0, addedOnly: true));
        Assert.Equal("Every step already has these mappings; nothing was added.", MappingAutoFill.AllStepsNote(0, 0, 0, 0, addedOnly: true));
        var note = MappingAutoFill.AllStepsNote(2, 10, 4, 1, addedOnly: false);
        Assert.StartsWith("Mapped 2 step(s) with 10 mapping(s).", note);
        Assert.Contains("4 step(s) have no template", note);
        Assert.Contains("For 1 step(s) the source gave no attribute names for the class: it holds no records of it, or it refused the read.", note);
    }

    [Fact]
    public void Auto_map_all_steps_loads_saved_rows_first_asks_replace_or_add_and_honours_every_attribute()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Conduit.sln"))) root = Path.GetDirectoryName(root)!;
        var page = File.ReadAllText(Path.Combine(root, "src", "Conduit.Web", "Pages", "Sync", "SyncProjects.razor")).Replace("\r\n", "\n");
        var body = page[page.IndexOf("private async Task AutoMapAllSteps()", StringComparison.Ordinal)..];
        body = body[..body.IndexOf("private void SelectWorkflow(", StringComparison.Ordinal)];

        var load = body.IndexOf("await EnsureStepMappingsLoadedAsync(step.Id);", StringComparison.Ordinal);
        var judge = body.IndexOf("var anyEdits", StringComparison.Ordinal);
        Assert.True(load > 0 && load < judge, "saved rows are loaded before a step is judged empty");
        Assert.Contains("replaceOrAddModal!.ShowChoiceAsync(\"Replace every step's mappings?\"", body);
        Assert.Contains("if (choice is null) return;", body);
        Assert.Contains("if (autoFillEveryAttribute && source is not null)", body);
        Assert.Contains("MappingAutoFill.MissingFrom(current, suggested)", body);
        Assert.Contains("id=\"autoMapEveryAttribute\"", page);
    }
}
