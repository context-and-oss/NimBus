using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NJsonSchema;
using NJsonSchema.References;

namespace NimBus.WebApp.Services;

/// <summary>
/// The only place the WebApp parses a caller-supplied JSON Schema. Parsing never performs
/// network or file I/O: an external <c>$ref</c> (anything not starting with <c>#</c>) is
/// refused by the reference resolver instead of being fetched, so a schema cannot make the
/// WebApp request internal URLs (security finding M3).
/// </summary>
internal static class AgentJsonSchemas
{
    /// <summary>
    /// Parses <paramref name="json"/> into a <see cref="JsonSchema"/>, resolving only local
    /// (<c>#…</c>) references. Throws when the schema is malformed or references an external document.
    /// </summary>
    /// <param name="json">The JSON Schema text.</param>
    /// <param name="cancellationToken">Cancels the parse.</param>
    /// <returns>The parsed schema.</returns>
    public static Task<JsonSchema> ParseAsync(string json, CancellationToken cancellationToken = default)
        => JsonSchema.FromJsonAsync(
            json,
            documentPath: null,
            schema => new LocalOnlyReferenceResolver(new JsonSchemaAppender(schema, new DefaultTypeNameGenerator())),
            cancellationToken);

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="json"/> contains, at any depth, a
    /// <c>$ref</c> keyword whose value is a string not starting with <c>#</c>. A <c>$ref</c>
    /// whose value is not a string (such as a property named <c>$ref</c>) is not a reference.
    /// Returns <see langword="false"/> for text that is not well-formed JSON, leaving the
    /// syntax error to <see cref="ParseAsync"/>.
    /// </summary>
    /// <param name="json">The JSON Schema text.</param>
    /// <returns>Whether the schema contains an external reference.</returns>
    public static bool ContainsExternalReference(string json)
    {
        JToken root;
        try
        {
            // DateParseHandling.None keeps a date-shaped $ref value a String token, so the scan sees it.
            using var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None };
            root = JToken.ReadFrom(reader);
            while (reader.Read())
            {
                // Match JToken.Parse: content after the root token is a syntax error.
            }
        }
        catch (JsonException)
        {
            return false;
        }

        return ContainsExternalReference(root);
    }

    private static bool ContainsExternalReference(JToken token)
    {
        foreach (var child in token.Children())
        {
            if (child is JProperty { Name: "$ref", Value: JValue { Type: JTokenType.String } value }
                && !((string)value!).StartsWith('#'))
            {
                return true;
            }

            if (ContainsExternalReference(child))
                return true;
        }

        return false;
    }

    /// <summary>Resolves in-document references only; refuses URL and file references without any I/O.</summary>
    private sealed class LocalOnlyReferenceResolver : JsonReferenceResolver
    {
        public LocalOnlyReferenceResolver(JsonSchemaAppender schemaAppender)
            : base(schemaAppender)
        {
        }

        public override Task<IJsonReference> ResolveUrlReferenceAsync(string url, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("External $ref URLs are not resolved.");

        public override Task<IJsonReference> ResolveFileReferenceAsync(string filePath, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("External $ref files are not resolved.");
    }
}
