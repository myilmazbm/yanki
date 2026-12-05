using Yanki.IntegrationTests.Data;

namespace Yanki.IntegrationTests.Files.Scanning;

/// <summary>A measurement of the file check job: runs only with <see cref="Variable"/> set (and SQL Server available).</summary>
public sealed class RequiresScanMeasurementFactAttribute : FactAttribute
{
    /// <summary>The folder for the measurement's large files.</summary>
    public const string Variable = "YANKI_SCAN_MEASURE_DIR";

    public RequiresScanMeasurementFactAttribute()
    {
        if (YankiDatabaseFixture.SkipDatabaseTests)
        {
            Skip = $"{YankiDatabaseFixture.SkipVariable}=1";
        }
        else if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)))
        {
            Skip = $"{Variable} is not set (a measurement with 100 MiB files and the real AMSI provider).";
        }
    }
}
