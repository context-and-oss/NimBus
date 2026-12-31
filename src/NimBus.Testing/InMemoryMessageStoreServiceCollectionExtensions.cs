using Microsoft.Extensions.DependencyInjection;
using NimBus.Core.Extensions;
using NimBus.MessageStore.Abstractions;

namespace NimBus.Testing;

/// <summary>
/// Test-only registration that registers <see cref="IStorageProviderRegistration"/>
/// and <see cref="IStorageProviderCapabilities"/> without provisioning a backing
/// store. The conformance suite (NimBus.Testing.Conformance) provides full in-memory
/// implementations of the storage contracts for tests that need them.
/// </summary>
public static class InMemoryMessageStoreServiceCollectionExtensions
{
    public static INimBusBuilder AddInMemoryMessageStore(this INimBusBuilder builder)
    {
        builder.Services.AddSingleton<IStorageProviderRegistration>(_ => new InMemoryStorageProviderRegistration());
        builder.Services.AddSingleton<IStorageProviderCapabilities>(_ => new InMemoryStorageProviderCapabilities());
        return builder;
    }

    private sealed class InMemoryStorageProviderRegistration : IStorageProviderRegistration
    {
        public string ProviderName => "InMemory";
    }

    private sealed class InMemoryStorageProviderCapabilities : IStorageProviderCapabilities
    {
        public bool SupportsCrossAccountCopy => false;
    }
}
