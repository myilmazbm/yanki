using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Yanki.Realtime.Configuration;
using Yanki.Realtime.Diagnostics;

namespace Yanki.UnitTests.Realtime;

public sealed class InstrumentDumpServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "yanki-tests", "dump-" + Guid.NewGuid().ToString("N"));

    public InstrumentDumpServiceTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public async Task Stop_WhoseTimeRanOut_StillWritesTheDump()
    {
        string path = Path.Combine(_dir, "dump.json");
        var options = Options.Create(new RealtimeOptions { InstrumentDumpPath = path });
        using var service = new InstrumentDumpService(options, NullLogger<InstrumentDumpService>.Instance, TimeProvider.System);
        await service.StartAsync(CancellationToken.None);

        using var expired = new CancellationTokenSource();
        await expired.CancelAsync();
        await service.StopAsync(expired.Token);

        Assert.True(File.Exists(path));
        using JsonDocument dump = JsonDocument.Parse(await File.ReadAllTextAsync(path, CancellationToken.None));
        Assert.Equal(JsonValueKind.Array, dump.RootElement.ValueKind);
    }
}
