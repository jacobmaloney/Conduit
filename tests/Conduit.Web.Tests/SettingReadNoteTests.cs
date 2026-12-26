using System.Runtime.CompilerServices;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>
/// SETTING-READ-NOTE-01 (walk 2026-12-26): on the Configuration page an ON switch was drawn off and disabled for the
/// first seconds, and a setting that could not be read looked exactly like one that is off, though the comments said
/// the page explains it. Every switch that waits for its setting now says which of the two it is.
/// </summary>
public class SettingReadNoteTests
{
    private static string Source(string relative, [CallerFilePath] string thisFile = "") =>
        File.ReadAllText(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relative.Replace('/', Path.DirectorySeparatorChar)))).Replace("\r\n", "\n");

    [Fact]
    public void Every_setting_the_page_waits_for_says_reading_or_could_not_be_read()
    {
        var page = Source("src/Conduit.Web/Pages/Configuration.razor");
        foreach (var read in new[] { "entraWritesRead", "intuneActionsRead", "removalLimitsRead", "exchangeWritesRead", "scriptsRead" })
            Assert.Contains(string.Concat("@SettingReadNote(", read, ")"), page);

        Assert.Contains("Reading the current setting...", page);
        Assert.Contains("The current setting could not be read, so it cannot be changed here now. Until it can be read, the job server treats it as off.", page);
        // Loaded is set even when a read throws, so a failure never stays "Reading..." for ever.
        Assert.Contains("finally\n        {\n            settingsLoaded = true;\n        }", page);
    }
}
