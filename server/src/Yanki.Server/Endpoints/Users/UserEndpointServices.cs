using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;

namespace Yanki.Server.Endpoints.Users;

/// <summary>
/// Everything the directory handler bodies depend on (one parameter, so a new dependency never changes a frozen
/// signature). m3-users owns this file and adds what its bodies need (<c>IUserDirectory</c>, its bucket). Singleton.
/// </summary>
public sealed class UserEndpointServices(IOptions<UserDirectoryOptions> options, TimeProvider time, ILogger<UserEndpointServices> logger)
{
    /// <summary>The directory limits.</summary>
    public UserDirectoryOptions Options { get; } = (options ?? throw new ArgumentNullException(nameof(options))).Value;

    /// <summary>The server clock.</summary>
    public TimeProvider Time { get; } = time ?? throw new ArgumentNullException(nameof(time));

    /// <summary>The log of the directory endpoints.</summary>
    public ILogger Logger { get; } = logger ?? throw new ArgumentNullException(nameof(logger));
}

/// <summary>Services of the directory endpoints; called once from <c>Modules.AddModules</c>. m3-users owns the body.</summary>
public static class UserEndpointsRegistration
{
    /// <summary>Registers <see cref="UserEndpointServices"/>.</summary>
    public static IServiceCollection AddYankiUserEndpoints(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(static sp => ActivatorUtilities.CreateInstance<UserEndpointServices>(sp));
        return services;
    }
}
