namespace NimBus.MessageStore.SqlServer;

/// <summary>
/// The single rule for the message store's schema name, which is placed into T-SQL as
/// <c>[{Schema}]</c>. A valid name is an ASCII letter or underscore followed by up to 127 ASCII
/// letters, digits or underscores (the <c>sysname</c> limit of 128 characters). Nothing may
/// follow, not even a trailing newline, so no character can break out of the <c>[ ... ]</c> quoting.
/// </summary>
internal static class SqlIdentifier
{
    /// <summary>The maximum length of a SQL Server identifier (<c>sysname</c>).</summary>
    public const int MaxLength = 128;

    /// <summary>Error text for a null, empty or whitespace schema.</summary>
    public const string SchemaRequiredMessage = "SqlServerMessageStoreOptions.Schema is required.";

    /// <summary>Error text for a non-blank schema that is not a valid identifier.</summary>
    public const string SchemaInvalidMessage =
        "SqlServerMessageStoreOptions.Schema is not a valid SQL identifier. Schema names must start with a letter or underscore, " +
        "contain only letters, digits or underscores (ASCII), and be at most 128 characters long.";

    /// <summary>Returns whether <paramref name="value"/> is a valid schema name.</summary>
    public static bool IsValid(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxLength)
            return false;

        if (!char.IsAsciiLetter(value[0]) && value[0] != '_')
            return false;

        for (var i = 1; i < value.Length; i++)
        {
            var c = value[i];
            if (!char.IsAsciiLetter(c) && !char.IsAsciiDigit(c) && c != '_')
                return false;
        }

        return true;
    }

    /// <summary>
    /// Returns the error message for <paramref name="value"/>, or <see langword="null"/> when it is valid.
    /// </summary>
    public static string? GetSchemaError(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return SchemaRequiredMessage;
        return IsValid(value) ? null : SchemaInvalidMessage;
    }
}
