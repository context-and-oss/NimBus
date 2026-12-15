using NimBus.Core.Extensions;

namespace NimBus.Resolver;

/// <summary>
/// Extension methods to register Resolver services via the NimBus builder.
/// Storage provider registration is the consumer's responsibility — call
/// AddCosmosDbMessageStore() or AddSqlServerMessageStore() in the host
/// composition root before AddResolver().
/// </summary>
public static class ResolverBuilderExtensions
{
    /// <summary>
    /// Adds the Resolver services (Service Bus listener + message handling) to the
    /// NimBus builder. The active storage provider must already be registered.
    /// The registrations are those of <see cref="ServiceExtensions.AddResolver(Microsoft.Extensions.DependencyInjection.IServiceCollection)"/>.
    /// </summary>
    public static INimBusBuilder AddResolver(this INimBusBuilder builder)
    {
        ServiceExtensions.AddResolver(builder.Services);
        return builder;
    }
}
