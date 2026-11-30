using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit.Abstractions;
using Yanki.Core.Chat;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Data;
using Yanki.IntegrationTests.Data;
using Yanki.Realtime;

namespace Yanki.IntegrationTests.Integration;

/// <summary>
/// The send use case over the real data layer and the real member cache (decision S1: the per-conversation budget
/// reads the cache without loading, so a send never goes to SQL for the member list before its write). Runs only
/// with <c>YANKI_BENCH=1</c> and prints its numbers. Warm: one large group, its member list cached. Cold: every
/// send goes to a large group whose cache entry is absent (the first send after the entry's lifetime ran out).
/// </summary>
public sealed class SendPathMeasurement(YankiDatabaseFixture fixture, ITestOutputHelper output) : IClassFixture<YankiDatabaseFixture>
{
    private const int Members = 200;
    private const int ColdGroups = 400;
    private const int WarmWarmup = 500;
    private const int WarmMeasured = 3_000;

    private static bool Enabled => string.Equals(Environment.GetEnvironmentVariable("YANKI_BENCH"), "1", StringComparison.Ordinal);

    [RequiresSqlServerFact]
    public async Task Send_use_case_latency_with_a_warm_and_a_cold_member_cache()
    {
        if (!Enabled)
        {
            return;
        }

        CancellationToken ct = CancellationToken.None;
        Guid[] users = await fixture.CreateUsersAsync(Members, "send-", ct);
        var groups = fixture.Resolve<IConversationWriter>();
        var conversations = new Guid[ColdGroups + 1];
        for (int i = 0; i < conversations.Length; i++)
        {
            GroupCreateResult group = await groups.CreateGroupAsync(new GroupCreateRequest(users[0], Guid.NewGuid(), users[1..], "bench"), ct);
            conversations[i] = group.Conversation!.Id;
        }

        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using ServiceProvider services = Build(clock);
        var commands = services.GetRequiredService<IChatCommands>();
        var membership = services.GetRequiredService<IConversationMembership>();

        // Warm: the cache holds the hot group (delivery loaded it for the fan-out of an earlier message).
        Guid hot = conversations[0];
        _ = await membership.GetAsync(hot, ct);
        var warm = new double[WarmMeasured];
        for (int i = 0; i < WarmWarmup + WarmMeasured; i++)
        {
            double ms = await SendAsync(commands, users[i % users.Length], hot);
            if (i >= WarmWarmup)
            {
                warm[i - WarmWarmup] = ms;
            }
        }

        // Cold: one send to each other group, none of them cached.
        var cold = new double[ColdGroups];
        for (int i = 0; i < ColdGroups; i++)
        {
            cold[i] = await SendAsync(commands, users[i % users.Length], conversations[i + 1]);
        }

        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"{Members} members | warm p50 {Percentile(warm, 0.50):F2} ms p99 {Percentile(warm, 0.99):F2} ms | " +
            $"cold p50 {Percentile(cold, 0.50):F2} ms p99 {Percentile(cold, 0.99):F2} ms"));
    }

    private static async Task<double> SendAsync(IChatCommands commands, Guid sender, Guid conversationId)
    {
        long start = Stopwatch.GetTimestamp();
        SendOutcome outcome = await commands.SendAsync(
            new SendCommand(sender, conversationId, Guid.NewGuid(), "Merhaba, toplantı saat üçte.", null), CancellationToken.None);
        double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (outcome.Status != ChatCommandStatus.Ok)
        {
            throw new InvalidOperationException($"Unexpected {outcome.Status}.");
        }

        return ms;
    }

    private ServiceProvider Build(TimeProvider clock)
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Yanki:Database:ConnectionString"] = fixture.ConnectionString,
                ["Yanki:Database:CommandTimeoutSeconds"] = "60",

                // The budget applies (200 members >= 100) and never runs out during the measurement.
                ["Yanki:Chat:LargeConversationDeliveriesPerSecond"] = "100000000",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Warning));
        services.AddSingleton(clock);
        services.AddYankiData(configuration);
        services.AddYankiChat(configuration);
        services.AddYankiRealtime(configuration);

        // M3: the chat use cases read the rule table (T5) from IAuthz; the identity module is not composed here.
        services.AddSingleton<Yanki.Core.Identity.IAuthz>(static sp =>
            new Yanki.Identity.Authorization.Authz(new NoOrgAdmins(), sp.GetRequiredService<Yanki.Core.Conversations.IConversationMembership>()));

        // Delivery is not measured here: events go nowhere.
        services.AddSingleton<IChatEventSink, NullSink>();
        return services.BuildServiceProvider();
    }

    private static double Percentile(double[] values, double p)
    {
        double[] sorted = values.Order().ToArray();
        int rank = (int)Math.Ceiling(p * sorted.Length) - 1;
        return sorted[Math.Clamp(rank, 0, sorted.Length - 1)];
    }

    private sealed class NoOrgAdmins : Yanki.Identity.Authorization.IOrgAdminLookup
    {
        public ValueTask<bool> IsEffectiveOrgAdminAsync(Guid userId, CancellationToken cancellationToken) => ValueTask.FromResult(false);
    }

    private sealed class NullSink : IChatEventSink
    {
        public ValueTask PublishAsync(ChatEvent chatEvent, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }
}
