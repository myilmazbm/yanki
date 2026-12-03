using System.Text.Json;

namespace Yanki.LoadTools.Tests;

/// <summary>
/// The generator's collector (m3-wave3, docs/load-tools.md): server GC with DATAS off, set by two different means (the
/// project's ServerGarbageCollection and runtimeconfig.template.json). With DATAS on, the collections of the reconnect
/// wave's first seconds delayed the sends by 19-70 ms each, which a run counts as the server's latency; losing either
/// setting shows in no short run.
/// </summary>
public sealed class WsLoadRuntimeConfigurationTests
{
    [Fact]
    public void The_built_generator_asks_for_server_GC_without_DATAS()
    {
        // The test project references Yanki.WsLoad, so the build copies its runtime configuration next to the tests.
        string path = Path.Combine(AppContext.BaseDirectory, "yanki-wsload.runtimeconfig.json");
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        JsonElement properties = document.RootElement.GetProperty("runtimeOptions").GetProperty("configProperties");

        Assert.True(properties.GetProperty("System.GC.Server").GetBoolean());
        Assert.Equal(0, properties.GetProperty("System.GC.DynamicAdaptationMode").GetInt32());
    }
}
