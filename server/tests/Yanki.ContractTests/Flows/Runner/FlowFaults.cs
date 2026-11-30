using System.Reflection;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Conversations;
using Yanki.Core.Data;

namespace Yanki.ContractTests.Flows.Runner;

/// <summary>
/// The fault server actions of "M3 ekleri" on a host whose services this test project composes, as decorators
/// registered in the test host's DI (no product code involved):
/// <list type="bullet">
/// <item><c>unavailable-next</c>: the user's next call into the data layer (<see cref="IChatMessageWriter"/>,
/// <see cref="IReadCursorWriter"/>, <see cref="IConversationReader"/>, <see cref="IConversationWriter"/>,
/// <see cref="IDeliveryReader"/>) that names the user throws <see cref="DataUnavailableException"/> without
/// reaching the store; the product answers it like any transient SQL failure (WS <c>UNAVAILABLE</c>, HTTP 503).</item>
/// <item><c>lose-next-live</c>: the next <see cref="MessageAppendedEvent"/> published to <see cref="IChatEventSink"/>
/// is dropped, so neither the node's sequencer nor the bus sees it (the host is a single node).</item>
/// </list>
/// </summary>
internal sealed class FlowFaults
{
    private static readonly HashSet<string> UserNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "userId", "actorId", "creatorId", "senderId", "readerId",
    };

    private readonly Lock _gate = new();
    private readonly HashSet<Guid> _unavailable = [];
    private int _loseNextLive;

    /// <summary>Whether <see cref="Install"/> decorated a host's services.</summary>
    public bool Installed { get; private set; }

    public void ArmUnavailable(Guid userId)
    {
        EnsureInstalled("unavailable-next");
        lock (_gate)
        {
            _unavailable.Add(userId);
        }
    }

    public void ArmLoseNextLive()
    {
        EnsureInstalled("lose-next-live");
        Volatile.Write(ref _loseNextLive, 1);
    }

    /// <summary>Decorates the data interfaces and the event sink registered so far.</summary>
    public void Install(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        Decorate<IChatMessageWriter>(services, inner => UnavailableProxy<IChatMessageWriter>.Wrap(inner, this));
        Decorate<IReadCursorWriter>(services, inner => UnavailableProxy<IReadCursorWriter>.Wrap(inner, this));
        Decorate<IConversationReader>(services, inner => UnavailableProxy<IConversationReader>.Wrap(inner, this));
        Decorate<IConversationWriter>(services, inner => UnavailableProxy<IConversationWriter>.Wrap(inner, this));
        Decorate<IDeliveryReader>(services, inner => UnavailableProxy<IDeliveryReader>.Wrap(inner, this));
        Decorate<IChatEventSink>(services, inner => new LosingChatEventSink(inner, this));
        Installed = true;
    }

    internal bool TakeUnavailable(Guid userId)
    {
        lock (_gate)
        {
            return _unavailable.Remove(userId);
        }
    }

    internal bool TakeLoseNextLive() => Interlocked.Exchange(ref _loseNextLive, 0) == 1;

    /// <summary>The acting user of a data call: a Guid parameter or request property named like a user.</summary>
    internal static Guid? UserOf(MethodInfo method, object?[]? args)
    {
        ParameterInfo[] parameters = method.GetParameters();
        for (int i = 0; i < parameters.Length && args is not null && i < args.Length; i++)
        {
            if (args[i] is Guid id && UserNames.Contains(parameters[i].Name ?? string.Empty))
            {
                return id;
            }
        }

        foreach (object? arg in args ?? [])
        {
            if (arg is null or Guid or string || arg.GetType().IsPrimitive)
            {
                continue;
            }

            foreach (PropertyInfo property in arg.GetType().GetProperties())
            {
                if (property.PropertyType == typeof(Guid) && UserNames.Contains(property.Name))
                {
                    return (Guid)property.GetValue(arg)!;
                }
            }
        }

        return null;
    }

    private void EnsureInstalled(string action)
    {
        if (!Installed)
        {
            throw new NotSupportedException($"This host has no '{action}' hook (only the SQL-backed host decorates its services).");
        }
    }

    private static void Decorate<T>(IServiceCollection services, Func<T, T> decorate)
        where T : class
    {
        ServiceDescriptor? original = services.LastOrDefault(d => d.ServiceType == typeof(T) && !d.IsKeyedService);
        if (original is null)
        {
            return;
        }

        services.Add(new ServiceDescriptor(typeof(T), sp => decorate((T)Create(sp, original)), original.Lifetime));
    }

    private static object Create(IServiceProvider services, ServiceDescriptor descriptor) =>
        descriptor.ImplementationInstance
        ?? descriptor.ImplementationFactory?.Invoke(services)
        ?? ActivatorUtilities.CreateInstance(services, descriptor.ImplementationType!);

    private sealed class LosingChatEventSink(IChatEventSink inner, FlowFaults faults) : IChatEventSink
    {
        public ValueTask PublishAsync(ChatEvent chatEvent, CancellationToken cancellationToken) =>
            chatEvent is MessageAppendedEvent && faults.TakeLoseNextLive()
                ? ValueTask.CompletedTask
                : inner.PublishAsync(chatEvent, cancellationToken);
    }
}

/// <summary>Passes every call through unless the call's user is armed for <c>unavailable-next</c>.</summary>
[SuppressMessage("Performance", "CA1852:Seal internal types", Justification = "DispatchProxy derives a type from it.")]
internal class UnavailableProxy<T> : DispatchProxy
    where T : class
{
    private static readonly MethodInfo TaskFromException =
        typeof(Task).GetMethods().Single(m => m.Name == nameof(Task.FromException) && m.IsGenericMethodDefinition);

    private static readonly MethodInfo ValueTaskFromException =
        typeof(ValueTask).GetMethods().Single(m => m.Name == nameof(ValueTask.FromException) && m.IsGenericMethodDefinition);

    private T _inner = null!;
    private FlowFaults _faults = null!;

    public static T Wrap(T inner, FlowFaults faults)
    {
        T proxy = Create<T, UnavailableProxy<T>>();
        var self = (UnavailableProxy<T>)(object)proxy;
        self._inner = inner;
        self._faults = faults;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        if (FlowFaults.UserOf(targetMethod, args) is { } user && _faults.TakeUnavailable(user))
        {
            return Faulted(targetMethod.ReturnType, new DataUnavailableException());
        }

        try
        {
            return targetMethod.Invoke(_inner, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Throw(ex.InnerException);
            throw;
        }
    }

    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "The faulted ValueTask is the proxied call's return value, awaited once by the caller.")]
    private static object Faulted(Type type, Exception exception)
    {
        if (type == typeof(Task))
        {
            return Task.FromException(exception);
        }

        if (type == typeof(ValueTask))
        {
            return ValueTask.FromException(exception);
        }

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>))
        {
            return TaskFromException.MakeGenericMethod(type.GetGenericArguments()[0]).Invoke(null, [exception])!;
        }

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ValueTask<>))
        {
            return ValueTaskFromException.MakeGenericMethod(type.GetGenericArguments()[0]).Invoke(null, [exception])!;
        }

        throw exception;
    }
}
