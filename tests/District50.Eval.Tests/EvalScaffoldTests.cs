using District50.AI;
using Xunit;

namespace District50.Eval.Tests;

public sealed class EvalScaffoldTests
{
    [Fact]
    public void AiAssembly_IsLoadableInPhase0()
    {
        Assert.NotNull(typeof(AiAssemblyMarker).Assembly);
    }
}
