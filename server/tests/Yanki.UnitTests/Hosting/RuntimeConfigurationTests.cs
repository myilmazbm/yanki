using System.Text.Json;

namespace Yanki.UnitTests.Hosting;

/// <summary>
/// The garbage collector the binary runs with (m3-gc, docs/operations.md): the built yanki.runtimeconfig.json, which
/// every role and every way of starting the binary reads (the single-file publish and the MSI carry the same file),
/// asks for server GC with background collections and DATAS off. A later edit of the project file must not lose it.
/// </summary>
public sealed class RuntimeConfigurationTests
{
    [Fact]
    public void The_built_runtime_configuration_asks_for_server_GC_without_DATAS()
    {
        // The test project references Yanki.Server, so the build copies its runtime configuration next to the tests.
        string path = Path.Combine(AppContext.BaseDirectory, "yanki.runtimeconfig.json");
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        JsonElement properties = document.RootElement.GetProperty("runtimeOptions").GetProperty("configProperties");

        Assert.True(properties.GetProperty("System.GC.Server").GetBoolean());
        Assert.Equal(0, properties.GetProperty("System.GC.DynamicAdaptationMode").GetInt32());
        // Nothing else of the collector is set: background collections and the rest stay the runtime's default.
        Assert.Equal(
            ["System.GC.DynamicAdaptationMode", "System.GC.Server"],
            properties.EnumerateObject().Select(static p => p.Name).Where(static n => n.StartsWith("System.GC.", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
    }
}
