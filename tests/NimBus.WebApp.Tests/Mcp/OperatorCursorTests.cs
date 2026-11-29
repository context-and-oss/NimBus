#pragma warning disable CA1707, CA2007
using System.Buffers.Text;
using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol;
using NimBus.WebApp.Mcp.Operations;

namespace NimBus.WebApp.Tests.Mcp;

/// <summary>
/// Direct tests for <see cref="OperatorCursor"/>: the cursor wraps a store continuation token and
/// is bound to the query and caller (the scope) that issued it. It carries no expiry, so none is
/// tested here.
/// </summary>
[TestClass]
public class OperatorCursorTests
{
    private const string Scope = "worklist|endpoint=crm|caller=alice";

    [TestMethod]
    public void Decode_of_an_encoded_cursor_returns_the_token()
    {
        var cursor = OperatorCursor.Encode("continuation-42", Scope);

        Assert.IsNotNull(cursor);
        Assert.AreEqual("continuation-42", OperatorCursor.Decode(cursor, Scope));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    public void Encode_without_a_token_returns_null(string? token)
    {
        Assert.IsNull(OperatorCursor.Encode(token, Scope));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    public void Decode_without_a_cursor_returns_null_for_a_first_page(string? cursor)
    {
        Assert.IsNull(OperatorCursor.Decode(cursor, Scope));
    }

    [TestMethod]
    public void Decode_under_a_different_scope_throws_InvalidCursor()
    {
        var cursor = OperatorCursor.Encode("token", Scope);

        AssertInvalidCursor(() => OperatorCursor.Decode(cursor, Scope + "|caller=mallory"));
    }

    [TestMethod]
    public void Decode_of_text_that_is_not_Base64Url_throws_InvalidCursor()
    {
        AssertInvalidCursor(() => OperatorCursor.Decode("not*base64url!", Scope));
    }

    [TestMethod]
    public void Decode_of_Base64Url_that_is_not_json_throws_InvalidCursor()
    {
        var cursor = Base64Url.EncodeToString(Encoding.UTF8.GetBytes("plain text, not json"));

        AssertInvalidCursor(() => OperatorCursor.Decode(cursor, Scope));
    }

    [TestMethod]
    public void Decode_of_the_json_literal_null_throws_InvalidCursor()
    {
        var cursor = Base64Url.EncodeToString(Encoding.UTF8.GetBytes("null"));

        AssertInvalidCursor(() => OperatorCursor.Decode(cursor, Scope));
    }

    [TestMethod]
    public void Decode_of_a_cursor_with_an_altered_scope_hash_throws_InvalidCursor()
    {
        var cursor = OperatorCursor.Encode("token", Scope)!;
        using var document = JsonDocument.Parse(Base64Url.DecodeFromChars(cursor));
        var hash = document.RootElement.GetProperty("Scope").GetString()!;
        var altered = (hash[0] == '0' ? "1" : "0") + hash[1..];
        var tampered = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new { Scope = altered, Token = "token" }));

        AssertInvalidCursor(() => OperatorCursor.Decode(tampered, Scope));
    }

    private static void AssertInvalidCursor(Func<string?> decode)
    {
        var exception = Assert.ThrowsExactly<McpException>(() => decode());
        Assert.StartsWith("[InvalidCursor]", exception.Message);
    }
}
