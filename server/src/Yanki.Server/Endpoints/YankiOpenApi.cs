using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.OpenApi;

namespace Yanki.Server.Endpoints;

/// <summary>
/// Shapes the served OpenAPI document (<c>api/openapi/yanki.v1.json</c>) for its readers: the
/// client types are generated from it, so it must describe the wire, not the server's types or
/// its storage.
/// </summary>
/// <remarks>
/// Two things leak from the server otherwise: the .NET type <see cref="JsonElement"/> becomes a
/// named component schema (<c>JsonElement</c>), and the Core domain enums carry the XML comment
/// remark "Stored as <c>tinyint</c>", which is about SQL columns. The first is inlined as the
/// empty (any JSON value) schema it is; the second remark is removed from every schema
/// description. Nothing else changes: endpoints, operations and the order of the pipeline are
/// untouched.
/// </remarks>
internal static partial class YankiOpenApi
{
    /// <summary>The name of the default document, served at <c>/openapi/v1.json</c>.</summary>
    public const string DocumentName = "v1";

    /// <summary>Registers the document with Yanki's schema naming and transformers.</summary>
    /// <param name="options">The OpenAPI options of the default document.</param>
    public static void Configure(OpenApiOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.CreateSchemaReferenceId = CreateSchemaReferenceId;
        options.AddSchemaTransformer((schema, _, _) =>
        {
            if (schema.Description is { } description)
            {
                schema.Description = WithoutStorageRemarks(description);
            }

            return Task.CompletedTask;
        });
    }

    /// <summary>
    /// Component name for a type, or <see langword="null"/> to inline it: an arbitrary JSON value
    /// (<see cref="JsonElement"/>) is the empty schema, not a named type.
    /// </summary>
    /// <param name="type">The serializer's view of the type.</param>
    /// <returns>The reference id.</returns>
    internal static string? CreateSchemaReferenceId(JsonTypeInfo type)
    {
        ArgumentNullException.ThrowIfNull(type);
        Type clr = Nullable.GetUnderlyingType(type.Type) ?? type.Type;
        return clr == typeof(JsonElement) ? null : OpenApiOptions.CreateDefaultSchemaReferenceId(type);
    }

    /// <summary>
    /// Removes the storage remark of the Core domain comments: "Stored as `tinyint`." disappears,
    /// "Stored as `tinyint`; values are …" becomes "Values are …".
    /// </summary>
    /// <param name="description">A schema description.</param>
    /// <returns>The description without the remark; unchanged when it has none.</returns>
    internal static string WithoutStorageRemarks(string description)
    {
        ArgumentNullException.ThrowIfNull(description);
        string result = StorageRemark().Replace(description, match =>
        {
            string rest = match.Groups["rest"].Value;
            return rest.Length == 0 ? string.Empty : " " + char.ToUpperInvariant(rest[0]) + rest[1..];
        });
        return result.Trim();
    }

    [GeneratedRegex(@"\s*Stored as `[^`]+`(?:\.|;\s*(?<rest>\S?))", RegexOptions.CultureInvariant)]
    private static partial Regex StorageRemark();
}
