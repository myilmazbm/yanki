using Microsoft.Extensions.Options;
using Yanki.Core.Chat;
using Yanki.Core.Configuration;
using Yanki.Core.Data;

namespace Yanki.Server.Endpoints.Chat;

/// <summary>
/// Everything the chat handler bodies depend on, injected as one parameter so that adding a dependency
/// never changes a frozen handler signature. m2-chat owns this file: it adds constructor parameters
/// (data interfaces, <c>IAuthz</c>, <c>IChatEventSink</c>, options, <c>TimeProvider</c>, buckets) as the
/// bodies need them. Singleton, registered by <see cref="ChatEndpointsRegistration.AddYankiChatEndpoints"/>.
/// </summary>
/// <remarks>
/// The reads go to <see cref="IConversationReader"/> directly: membership and the visibility frontier are
/// applied by the same statement that reads (plan T4), so a cached authorization check in front of them would
/// only add a way to answer wrongly. The writes go through the business rules (<see cref="ConversationCommands"/>).
/// </remarks>
public sealed class ChatEndpointServices(
    IConversationReader reader,
    ConversationCommands commands,
    IOptions<ChatOptions> options,
    TimeProvider time)
{
    /// <summary>The member-scoped reads.</summary>
    public IConversationReader Reader { get; } = reader ?? throw new ArgumentNullException(nameof(reader));

    /// <summary>The conversation use cases.</summary>
    public ConversationCommands Commands { get; } = commands ?? throw new ArgumentNullException(nameof(commands));

    /// <summary>The chat limits.</summary>
    public ChatOptions Options { get; } = (options ?? throw new ArgumentNullException(nameof(options))).Value;

    /// <summary>The server clock (<c>serverTime</c> of <c>/sync</c>).</summary>
    public TimeProvider Time { get; } = time ?? throw new ArgumentNullException(nameof(time));
}
