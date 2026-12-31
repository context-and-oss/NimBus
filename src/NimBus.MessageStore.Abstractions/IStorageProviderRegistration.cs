namespace NimBus.MessageStore.Abstractions;

/// <summary>
/// Marker interface registered by the active storage provider. Provider packages
/// register a singleton implementation as part of their
/// <c>Add{Provider}MessageStore()</c> extension method so hosts such as the
/// management WebApp can report the active provider name in status and diagnostics.
/// </summary>
public interface IStorageProviderRegistration
{
    /// <summary>
    /// Human-readable provider name, used in error messages and diagnostics.
    /// Examples: "Cosmos DB", "SQL Server", "InMemory".
    /// </summary>
    string ProviderName { get; }
}
