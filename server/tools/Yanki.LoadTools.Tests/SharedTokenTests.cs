using Yanki.Tools.Shared;

namespace Yanki.LoadTools.Tests;

/// <summary>Wave-0 placeholder of the load tools' test project (m2-loadtools fills it).</summary>
public sealed class SharedTokenTests
{
    [Fact]
    public void Both_tools_derive_from_the_same_variable() =>
        Assert.Equal("YANKILOAD_RUN_SECRET", LoadSessionTokens.SecretVariable);
}
