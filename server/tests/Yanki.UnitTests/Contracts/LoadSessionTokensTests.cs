using System.Text;
using Yanki.Identity.Sessions;
using Yanki.Tools.Shared;

namespace Yanki.UnitTests.Contracts;

/// <summary>
/// The load tools sign in with tokens they derive themselves and the seed stores their hashes (plan T12).
/// If the derivation drifted from the shape or the hashing of the server's own tokens, every seeded
/// session would be refused and the load run would measure nothing.
/// </summary>
public sealed class LoadSessionTokensTests
{
    private static readonly byte[] Secret = Encoding.UTF8.GetBytes(new string('s', LoadSessionTokens.MinimumSecretLength));

    [Theory]
    [InlineData(0L)]
    [InlineData(1L)]
    [InlineData(14_999L)]
    [InlineData(long.MaxValue)]
    public void A_derived_token_has_the_server_token_shape_and_the_server_storage_hash(long ordinal)
    {
        string token = LoadSessionTokens.DeriveToken(Secret, ordinal);

        Assert.True(SessionToken.TryHash(token, out TokenHash hash));
        Assert.Equal(hash.ToStoredForm(), LoadSessionTokens.StorageHash(token));
    }

    [Fact]
    public void Derivation_is_deterministic_per_secret_and_ordinal()
    {
        Assert.Equal(LoadSessionTokens.DeriveToken(Secret, 7), LoadSessionTokens.DeriveToken(Secret, 7));
        Assert.NotEqual(LoadSessionTokens.DeriveToken(Secret, 7), LoadSessionTokens.DeriveToken(Secret, 8));

        byte[] other = Encoding.UTF8.GetBytes(new string('t', LoadSessionTokens.MinimumSecretLength));
        Assert.NotEqual(LoadSessionTokens.DeriveToken(Secret, 7), LoadSessionTokens.DeriveToken(other, 7));
    }

    [Fact]
    public void The_secret_variable_is_outside_the_server_configuration_prefix() =>
        Assert.Null(Yanki.Core.Configuration.YankiConfiguration.TryMapEnvironmentVariable(LoadSessionTokens.SecretVariable));
}
