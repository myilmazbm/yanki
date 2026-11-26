using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yanki.IntegrationTests.Host;

namespace Yanki.IntegrationTests.Identity.Admin;

/// <summary>
/// The committed OpenAPI document (<c>api/openapi/yanki.v1.json</c>) is what a Development node
/// serves at <c>/openapi/v1.json</c>. There is no build-time generation: this test is the drift check.
/// </summary>
/// <remarks>
/// To regenerate after an intended API change, run this test with <c>YANKI_UPDATE_OPENAPI=1</c>
/// (docs/admin-api.md "OpenAPI"), review the diff and commit it, then run <c>pnpm gen</c> in
/// <c>clients/</c> if the TypeScript types are generated from it.
/// </remarks>
public sealed class OpenApiDocumentTests(YankiApplicationFactory factory) : IClassFixture<YankiApplicationFactory>
{
    /// <summary>Set to <c>1</c> to write the served document to the committed file instead of comparing.</summary>
    public const string UpdateVariable = "YANKI_UPDATE_OPENAPI";

    [Fact]
    public async Task The_committed_document_matches_what_the_server_serves()
    {
        using HttpClient client = factory.CreateClient();
        string served = Normalize(await client.GetStringAsync(new Uri("/openapi/v1.json", UriKind.Relative), CancellationToken.None));
        string path = CommittedPath();

        if (string.Equals(Environment.GetEnvironmentVariable(UpdateVariable), "1", StringComparison.Ordinal))
        {
            await File.WriteAllTextAsync(path, served, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return;
        }

        Assert.True(File.Exists(path), $"{path} is missing; run this test with {UpdateVariable}=1 to create it.");
        string committed = (await File.ReadAllTextAsync(path)).ReplaceLineEndings("\n");
        Assert.True(
            string.Equals(committed, served, StringComparison.Ordinal),
            $"api/openapi/yanki.v1.json is out of date. Run this test with {UpdateVariable}=1, review the diff and commit it.");
    }

    /// <summary>
    /// Stable form: indented, LF line endings, trailing newline, and without <c>servers</c>, which
    /// only echoes the address the document was fetched from.
    /// </summary>
    private static string Normalize(string json)
    {
        JsonObject document = JsonNode.Parse(json)!.AsObject();
        document.Remove("servers");
        NormalizeLineEndings(document);
        string text = document.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
        return text.ReplaceLineEndings("\n") + "\n";
    }

    /// <summary>
    /// Descriptions come from XML doc comments, which carry the source files' line endings; a
    /// checkout with CRLF and one with LF must produce the same document.
    /// </summary>
    private static void NormalizeLineEndings(JsonNode node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (string key in obj.Select(pair => pair.Key).ToList())
                {
                    if (obj[key] is JsonValue value && value.TryGetValue(out string? text))
                    {
                        obj[key] = text.ReplaceLineEndings("\n");
                    }
                    else if (obj[key] is { } child)
                    {
                        NormalizeLineEndings(child);
                    }
                }

                break;
            case JsonArray array:
                for (int i = 0; i < array.Count; i++)
                {
                    if (array[i] is JsonValue value && value.TryGetValue(out string? text))
                    {
                        array[i] = text.ReplaceLineEndings("\n");
                    }
                    else if (array[i] is { } child)
                    {
                        NormalizeLineEndings(child);
                    }
                }

                break;
        }
    }

    /// <summary><c>api/openapi/yanki.v1.json</c> in the repository this test was built from.</summary>
    private static string CommittedPath()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (System.IO.Directory.Exists(Path.Combine(directory.FullName, "api", "proto"))
                && System.IO.Directory.Exists(Path.Combine(directory.FullName, "server")))
            {
                return Path.Combine(directory.FullName, "api", "openapi", "yanki.v1.json");
            }
        }

        throw new InvalidOperationException("The repository root (with api/proto and server) was not found above the test binaries.");
    }
}
