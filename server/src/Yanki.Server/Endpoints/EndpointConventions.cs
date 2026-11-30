using Yanki.Server.Endpoints.Chat;

namespace Yanki.Server.Endpoints;

/// <summary>
/// Conventions the M3 endpoint groups share (m3-contracts-seams; frozen with the OpenAPI document): problem metadata in
/// the chat body's shape.
/// </summary>
internal static class EndpointConventions
{
    private const string ProblemContentType = "application/problem+json";

    /// <summary>
    /// Documents 401 and 503 (every client endpoint) and <paramref name="statusCodes"/> as chat problem responses
    /// (<see cref="ChatProblem"/>, with its <c>code</c>), the same metadata the M2 chat endpoints carry.
    /// </summary>
    public static RouteHandlerBuilder ChatProblemResponses(this RouteHandlerBuilder builder, params int[] statusCodes)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Produces<ChatProblem>(StatusCodes.Status401Unauthorized, ProblemContentType);
        foreach (int statusCode in statusCodes)
        {
            builder.Produces<ChatProblem>(statusCode, ProblemContentType);
        }

        return builder.Produces<ChatProblem>(StatusCodes.Status503ServiceUnavailable, ProblemContentType);
    }
}
