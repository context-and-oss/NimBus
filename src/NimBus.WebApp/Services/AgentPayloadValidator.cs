using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using NJsonSchema;
using NJsonSchema.Validation;

namespace NimBus.WebApp.Services;

/// <summary>
/// Validates an agent's payload against its registered JSON Schema, with a limit on the time
/// the schema's regular expressions may take.
/// </summary>
/// <remarks>
/// <para>A schema's <c>pattern</c> and <c>patternProperties</c> keys are regular expressions the
/// agent that defined the event type chose, and NJsonSchema evaluates them with
/// <see cref="Regex.IsMatch(string, string)"/>, which has no time limit. A pattern such as
/// <c>^(a+)+$</c> on a 40-character value backtracks for longer than the process lives, on a
/// request thread that ignores the client going away.</para>
/// <para>NJsonSchema offers no hook for the match itself, but every schema it validates a token
/// against passes through the one virtual method overridden here. Before the base class runs a
/// pattern, this class runs the same pattern on the same input with a timeout. If that returns in
/// time, the base class's own evaluation of it, which follows at once, takes about as long; if it
/// does not, <see cref="RegexMatchTimeoutException"/> ends the validation. The timeout is what
/// remains of one budget for the whole payload, so a long array of individually quick matches
/// cannot multiply the limit.</para>
/// </remarks>
internal sealed class AgentPayloadValidator : JsonSchemaValidator
{
    /// <summary>
    /// The time one validation may spend checking patterns ahead of the base class. With the
    /// base class repeating each match, pattern work per publish stays near twice this.
    /// </summary>
    public static readonly TimeSpan DefaultPatternBudget = TimeSpan.FromSeconds(1);

    private readonly TimeSpan _budget;
    private readonly Stopwatch _spent = new();

    private AgentPayloadValidator(TimeSpan budget)
        : base((JsonSchemaValidatorSettings?)null)
    {
        _budget = budget;
    }

    /// <summary>
    /// Validates <paramref name="payload"/> as <see cref="JsonSchema.Validate(string, JsonSchemaValidatorSettings?)"/>
    /// does, and returns the same errors.
    /// </summary>
    /// <param name="schema">The registered schema.</param>
    /// <param name="payload">The payload JSON.</param>
    /// <param name="patternBudget">The time allowed for patterns; <see cref="DefaultPatternBudget"/> when null.</param>
    /// <returns>The validation errors; empty when the payload conforms.</returns>
    /// <exception cref="RegexMatchTimeoutException">The schema's patterns used up the budget on this payload.</exception>
    public static ICollection<ValidationError> Validate(JsonSchema schema, string payload, TimeSpan? patternBudget = null)
    {
        ArgumentNullException.ThrowIfNull(schema);
        return new AgentPayloadValidator(patternBudget ?? DefaultPatternBudget).Validate(payload, schema.ActualSchema);
    }

    /// <inheritdoc />
    protected override ICollection<ValidationError> Validate(JToken token, JsonSchema schema, SchemaType schemaType, string? propertyName, string propertyPath)
    {
        CheckPatternsInTime(token, schema);
        return base.Validate(token, schema, schemaType, propertyName, propertyPath);
    }

    // The two places the base class matches a regular expression from the schema: the pattern of a
    // string value, and each patternProperties key against each property name of an object.
    private void CheckPatternsInTime(JToken token, JsonSchema schema)
    {
        if (!string.IsNullOrEmpty(schema.Pattern) && StringValue(token) is { } value)
            MatchInTime(value, schema.Pattern);

        if (token is JObject @object && schema.PatternProperties.Count > 0)
        {
            foreach (var property in @object.Properties())
            {
                foreach (var pattern in schema.PatternProperties.Keys)
                    MatchInTime(property.Name, pattern);
            }
        }
    }

    private void MatchInTime(string input, string pattern)
    {
        var remaining = _budget - _spent.Elapsed;
        if (remaining <= TimeSpan.Zero)
            throw new RegexMatchTimeoutException(input, pattern, _budget);

        _spent.Start();
        try
        {
            // Same pattern, input and options as the base class's Regex.IsMatch(input, pattern).
            Regex.IsMatch(input, pattern, RegexOptions.None, remaining);
        }
        finally
        {
            _spent.Stop();
        }
    }

    // The text the base class matches a pattern against, for the token types it treats as strings.
    private static string? StringValue(JToken token) => token.Type switch
    {
        JTokenType.String or JTokenType.Guid or JTokenType.TimeSpan => token.Value<string>(),
        JTokenType.Date => (token as JValue)?.ToString("yyyy-MM-ddTHH:mm:ssK", CultureInfo.InvariantCulture),
        JTokenType.Uri => (token as JValue)?.ToString(CultureInfo.InvariantCulture),
        _ => null,
    };
}
