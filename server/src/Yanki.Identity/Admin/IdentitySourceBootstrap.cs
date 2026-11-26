using System.Text.Json;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;

namespace Yanki.Identity.Admin;

/// <summary>How <see cref="IdentitySourceBootstrap.AddAsync"/> ended.</summary>
public enum IdentitySourceAddOutcome
{
    /// <summary>The source was stored and audited.</summary>
    Created = 0,

    /// <summary>The document was refused; nothing was written.</summary>
    Invalid = 1,

    /// <summary>A rule across sources refused it (a duplicate name); nothing was written.</summary>
    Conflict = 2,
}

/// <summary>Result of <see cref="IdentitySourceBootstrap.AddAsync"/>. Never carries any part of the document.</summary>
/// <param name="Outcome">What happened.</param>
/// <param name="SourceId">The new source's id when it was created.</param>
/// <param name="Errors">What is wrong, as <c>field: message</c> lines, the same messages the admin API returns.</param>
public sealed record IdentitySourceAddResult(IdentitySourceAddOutcome Outcome, Guid? SourceId, IReadOnlyList<string> Errors);

/// <summary>
/// <c>yanki identity-source add</c>: creates the first identity source on a new installation, where no
/// org_admin can use the admin API yet. The document is the body of
/// <c>POST /api/v1/admin/identity-sources</c>, read with the HTTP API's own JSON options, and goes
/// through <see cref="IdentitySourceAdmin.CreateAsync"/>: the same validation, the same secret
/// protection, the same audit action (with <c>via = "cli"</c> and the operator's SID). The caller (the
/// CLI) enforces that only an elevated local administrator runs it.
/// </summary>
public sealed class IdentitySourceBootstrap
{
    private readonly IdentitySourceAdmin _sources;
    private readonly JsonSerializerOptions _json;

    internal IdentitySourceBootstrap(IdentitySourceAdmin sources, IOptions<JsonOptions> json)
    {
        _sources = sources;
        _json = json.Value.SerializerOptions;
    }

    /// <summary>Validates and stores one identity source.</summary>
    /// <param name="document">The JSON document, as the admin API's request body.</param>
    /// <param name="operatorSid">Windows SID of the account running the CLI, for the audit row; never a name.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public async Task<IdentitySourceAddResult> AddAsync(string document, string? operatorSid, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);

        CreateIdentitySourceRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<CreateIdentitySourceRequest>(document, _json);
        }
        catch (JsonException ex)
        {
            // The exception's message can quote the document; only its position is reported.
            return Invalid($"The document is not a valid identity source request (at {ex.Path ?? "$"}, line {(ex.LineNumber ?? 0) + 1}, byte {(ex.BytePositionInLine ?? 0) + 1}).");
        }

        if (request is null)
        {
            return Invalid("The document must be a JSON object.");
        }

        AdminResult<IdentitySourceResponse> result = await _sources.CreateAsync(AdminActor.CommandLine(operatorSid), request, cancellationToken);
        return result.Outcome switch
        {
            AdminOutcome.Ok => new IdentitySourceAddResult(IdentitySourceAddOutcome.Created, result.Value!.Id, []),
            AdminOutcome.Conflict => new IdentitySourceAddResult(IdentitySourceAddOutcome.Conflict, null, [result.Detail ?? "Conflict."]),
            _ => new IdentitySourceAddResult(
                IdentitySourceAddOutcome.Invalid,
                null,
                [.. (result.Errors ?? new Dictionary<string, string[]>()).SelectMany(pair => pair.Value.Select(error => $"{pair.Key}: {error}"))]),
        };
    }

    private static IdentitySourceAddResult Invalid(string error) => new(IdentitySourceAddOutcome.Invalid, null, [error]);
}
