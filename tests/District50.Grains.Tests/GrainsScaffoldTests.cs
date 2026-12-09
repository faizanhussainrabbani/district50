using District50.Grains;
using Xunit;

namespace District50.Grains.Tests;

public sealed class GrainsScaffoldTests
{
    [Fact]
    public void GrainsAssembly_IsLoadableInPhase0()
    {
        Assert.NotNull(typeof(GrainsAssemblyMarker).Assembly);
    }
}
