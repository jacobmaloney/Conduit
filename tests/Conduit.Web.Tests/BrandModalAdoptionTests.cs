using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>
/// BRAND-MODAL-01 (Jacob, 2026-11-06: "conduit should be using brand like a mofo too"). Conduit's dialogs are Brand's
/// BrandModal; sixteen hand-built Bootstrap shells were replaced. A page that writes its own modal shell or backdrop again
/// fails here, naming the file, so the next dialog extends the shared one instead.
/// </summary>
public class BrandModalAdoptionTests
{
    private static string WebRoot([CallerFilePath] string file = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "..", "..", "src", "Conduit.Web"));

    [Fact]
    public void No_Conduit_page_hand_builds_a_modal_shell()
    {
        var shell = new Regex(@"class=""modal(\s|"")|modal-backdrop|class=""modal-dialog");
        var razor = Directory.EnumerateFiles(WebRoot(), "*.razor", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .ToList();
        Assert.True(razor.Count > 20, "the scan must see Conduit's pages");   // an empty scope is not a pass
        var offenders = razor.Where(f => shell.IsMatch(File.ReadAllText(f))).Select(f => Path.GetRelativePath(WebRoot(), f)).ToList();
        Assert.True(offenders.Count == 0, "Use <BrandModal> (IdentityCenter.Brand.Components.Modals): " + string.Join(", ", offenders));
    }

    /// <summary>
    /// BRAND-NOTICE-01: notices are BrandNotice, badges BrandBadge, and no page carries an inline style. The Bootstrap
    /// alerts, badges and the one toast (with its inline z-index) were the last hand-built presentation on the Sync pages.
    /// </summary>
    [Theory]
    [InlineData(@"class=""alert[\s""]", "<BrandNotice>")]
    [InlineData(@"class=""badge[\s""]", "<BrandBadge>")]
    [InlineData(@"class=""toast[\s""]", "<BrandNotice Docked=\"true\">")]
    [InlineData(@"\sstyle=""", "a class in the shared Brand stylesheet")]
    public void No_Conduit_page_hand_builds_shared_presentation(string pattern, string use)
    {
        var rx = new Regex(pattern);
        var razor = Directory.EnumerateFiles(WebRoot(), "*.razor", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .ToList();
        Assert.True(razor.Count > 20, "the scan must see Conduit's pages");
        var offenders = razor.Where(f => rx.IsMatch(File.ReadAllText(f))).Select(f => Path.GetRelativePath(WebRoot(), f)).ToList();
        Assert.True(offenders.Count == 0, $"Use {use}: " + string.Join(", ", offenders));
    }

    /// <summary>
    /// LOADING-01 / BUSY-BUTTON-01 (2027-01-01): a button that is working is BrandBusyButton and a view that is being read
    /// is BrandLoading, as in the portal. A page writes no turning mark of its own. The status icon of a running sync
    /// (a badge's Icon, the history's status icon) is a status, not a wait, and stays. The database-offline page keeps its
    /// own mark: it is drawn only while the database is down, so a change to it cannot be looked at on a working host.
    /// </summary>
    [Fact]
    public void No_Conduit_page_hand_writes_a_spinner()
    {
        var mark = new Regex(@"spinner-border|spinner-grow|<i class=""[^""]*fa-spin\b");
        var razor = Directory.EnumerateFiles(WebRoot(), "*.razor", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .ToList();
        Assert.True(razor.Count > 20, "the scan must see Conduit's pages");
        Assert.Contains(razor, f => File.ReadAllText(f).Contains("<BrandBusyButton"));   // the shared button is in use, so the scan is not of the wrong tree
        var offenders = razor.Where(f => Path.GetFileName(f) != "DatabaseOffline.razor" && mark.IsMatch(File.ReadAllText(f)))
            .Select(f => Path.GetRelativePath(WebRoot(), f)).ToList();
        Assert.True(offenders.Count == 0, "Use <BrandBusyButton> or <BrandLoading> (IdentityCenter.Brand.Components.Layout): " + string.Join(", ", offenders));
    }

    [Fact]
    public void The_sync_pages_render_their_dialogs_through_BrandModal()
    {
        var sync = Path.Combine(WebRoot(), "Pages", "Sync");
        Assert.Equal(14, Regex.Matches(File.ReadAllText(Path.Combine(sync, "SyncProjects.razor")), @"<BrandModal\b").Count);
        Assert.Equal(2, Regex.Matches(File.ReadAllText(Path.Combine(sync, "ScheduleManager.razor")), @"<BrandModal\b").Count);
    }
}
