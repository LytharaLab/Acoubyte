using Acoubyte.Protocol;
using Xunit;

namespace Acoubyte.Tests;

public sealed class LinkStatusTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData(0.0, 0.0)]
    [InlineData(0.25, 50.0)]
    [InlineData(0.45, 90.0)]
    [InlineData(0.50, 100.0)]
    [InlineData(0.75, 100.0)]
    public void InterferenceDisplayUsesTheCalibratedScale(double? estimate, double? expectedPercent)
    {
        var status = new LinkStatus(LinkStatus.Phase.Online, "", 0, 0, estimate, 0, 0, 0, 0, 0, null, false, null);

        Assert.Equal(expectedPercent, status.InterferencePercent);
    }
}
