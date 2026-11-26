using Yanki.IntegrationTests.Data;

namespace Yanki.IntegrationTests.Identity.Admin;

/// <summary>The <see cref="TheoryAttribute"/> counterpart of <see cref="RequiresSqlServerFactAttribute"/>.</summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class RequiresSqlServerTheoryAttribute : TheoryAttribute
{
    public RequiresSqlServerTheoryAttribute()
    {
        if (YankiDatabaseFixture.SkipDatabaseTests)
        {
            Skip = $"{YankiDatabaseFixture.SkipVariable}=1";
        }
    }
}
