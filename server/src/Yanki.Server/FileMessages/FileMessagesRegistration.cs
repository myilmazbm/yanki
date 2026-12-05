using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Files;
using Yanki.Core.Hosting;
using Yanki.Data.Chat;
using Yanki.Realtime.Hub.Inbound;

namespace Yanki.Server.FileMessages;

/// <summary>
/// M4 (m4-files-message): the one registration of the file message's services that the shared registrations do not
/// already make. The send, edit, delete and read paths are the message writer's and readers' (<c>AddYankiData</c>); this
/// adds the two verdict seams of <c>Yanki.Core.Files</c> (docs/data-model.md "Dalga 1'in dikişleri"), the handler of
/// the verdict's publication job on <c>api</c> nodes, and the file policy the hub announces in <c>Welcome</c>.
/// </summary>
public static class FileMessagesRegistration
{
    /// <summary>
    /// Registers <see cref="IAttachmentVerdictWriter"/> (SQL, every node: a <c>worker</c> node writes verdicts),
    /// <see cref="IAttachmentVerdictPublisher"/> (resolved only on a node that takes part in the bus: its event sink is
    /// the hub's), the <c>file-verdict-publish</c> job handler (started on <c>api</c> nodes only) and
    /// <see cref="IWelcomeFileLimits"/>. Idempotent. Expects <c>AddYankiData</c>, <c>AddYankiFiles</c> (the policy
    /// reader) and <c>AddYankiRealtime</c> (the event sink) and the host's <see cref="TimeProvider"/> and
    /// <see cref="INodeInfo"/>.
    /// </summary>
    public static IServiceCollection AddYankiFileMessages(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<SqlAttachmentVerdictWriter>();
        services.TryAddSingleton<IAttachmentVerdictWriter>(static sp => sp.GetRequiredService<SqlAttachmentVerdictWriter>());
        services.TryAddSingleton<IAttachmentVerdictPublisher, AttachmentVerdictPublisher>();
        services.TryAddSingleton<IWelcomeFileLimits, PolicyWelcomeFileLimits>();
        services.AddHostedServiceForRole<VerdictPublishWorker>(NodeRole.Api);
        return services;
    }
}
