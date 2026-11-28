namespace Yanki.Server.Endpoints.Chat;

/// <summary>
/// Everything the chat handler bodies depend on, injected as one parameter so that adding a dependency
/// never changes a frozen handler signature. m2-chat owns this file: it adds constructor parameters
/// (data interfaces, <c>IAuthz</c>, <c>IChatEventSink</c>, options, <c>TimeProvider</c>, buckets) as the
/// bodies need them. Singleton, registered by <see cref="ChatEndpointsRegistration.AddYankiChatEndpoints"/>.
/// </summary>
public sealed class ChatEndpointServices
{
}
