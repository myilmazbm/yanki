#pragma warning disable CS0436 // LoadSessionTokens is compiled into this project and into both tools on purpose.
using Yanki.Tools.Shared;

namespace Yanki.LoadTools.Tests;

/// <summary>The derivation both tools share; a change would make seeded sessions unusable by the generator.</summary>
public sealed class SharedTokenTests
{
    [Fact]
    public void Both_tools_derive_from_the_same_variable() =>
        Assert.Equal("YANKILOAD_RUN_SECRET", LoadSessionTokens.SecretVariable);
}
