using Conduit.Web.Services;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>RENAME-01: the one rule for a name an object may be given, applied before any directory call.</summary>
public class ObjectNameRefusalTests
{
    [Theory]
    [InlineData("Pat Smith")]
    [InlineData("Smith, Pat")]
    [InlineData("  Pat  ")]
    public void A_usable_name_is_not_refused(string name) => Assert.Null(AdAgentWriteExecutor.ObjectNameRefusal(name));

    [Theory]
    [InlineData(null, "a new name is required.")]
    [InlineData("   ", "a new name is required.")]
    public void An_empty_name_is_refused(string? name, string reason) => Assert.Equal(reason, AdAgentWriteExecutor.ObjectNameRefusal(name));

    [Fact]
    public void A_name_longer_than_the_directory_allows_or_with_a_control_character_is_refused()
    {
        Assert.Null(AdAgentWriteExecutor.ObjectNameRefusal(new string('a', AdAgentWriteExecutor.MaxObjectNameLength)));
        Assert.Equal("the name is longer than 64 characters.", AdAgentWriteExecutor.ObjectNameRefusal(new string('a', AdAgentWriteExecutor.MaxObjectNameLength + 1)));
        Assert.Equal("the name holds a control character.", AdAgentWriteExecutor.ObjectNameRefusal("Pat" + (char)9 + "Smith"));
    }
}
