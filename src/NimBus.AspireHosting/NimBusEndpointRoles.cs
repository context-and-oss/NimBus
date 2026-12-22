#pragma warning disable ASPIREPIPELINES001

using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Aspire.Hosting.Pipelines;
using Azure.Core;
using Azure.Provisioning;
using Azure.Provisioning.Authorization;
using Azure.Provisioning.Expressions;
using Azure.Provisioning.Primitives;
using Azure.Provisioning.ServiceBus;

namespace NimBus.AspireHosting;

/// <summary>
/// Writes an endpoint app's Service Bus role assignments in publish/deploy mode: Data Sender on each
/// of its endpoints' own topics, and Data Receiver on that topic's four subscriptions an endpoint
/// reads. Aspire itself can only assign a role on the whole namespace, which would let one app
/// receive other endpoints' messages and send on their topics.
/// </summary>
internal static class NimBusEndpointRoles
{
    /// <summary>The Resolver's topic, which belongs to the platform and is never an endpoint.</summary>
    internal const string ResolverTopic = "Resolver";

    private const string ReplySuffix = "-reply";
    private const string DeferredSubscription = "Deferred";
    private const string DeferredProcessorSubscription = "DeferredProcessor";

    // A subscription name is at most 50 characters, and {endpoint}-reply is one.
    private static readonly int MaximumEndpointIdLength = 50 - ReplySuffix.Length;

    /// <summary>The subscriptions on an endpoint's topic that its app receives from.</summary>
    internal static IReadOnlyList<string> ReceivedSubscriptions(string endpointId) =>
        [endpointId, endpointId + ReplySuffix, DeferredSubscription, DeferredProcessorSubscription];

    /// <summary>Throws when <paramref name="endpointId"/> cannot be the id of a NimBus endpoint.</summary>
    internal static void ValidateEndpointId(string endpointId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(endpointId);

        string[] reserved = [ResolverTopic, DeferredSubscription, DeferredProcessorSubscription];
        if (reserved.Contains(endpointId, StringComparer.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"'{endpointId}' is a name the NimBus topology uses itself, not an endpoint.", nameof(endpointId));
        }

        if (endpointId.Length > MaximumEndpointIdLength
            || !char.IsAsciiLetterOrDigit(endpointId[0])
            || !char.IsAsciiLetterOrDigit(endpointId[^1])
            || !endpointId.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
        {
            throw new ArgumentException(
                $"'{endpointId}' is not a valid endpoint id: use at most {MaximumEndpointIdLength} letters, digits, " +
                "'.', '-' or '_', starting and ending with a letter or digit.",
                nameof(endpointId));
        }
    }

    /// <summary>
    /// Fills in the role assignments once Aspire has created each app's identity and its role
    /// assignment resource, which <see cref="NimBusResource.WirePublishEndpointServiceBus"/> leaves
    /// without any role. An app this does not reach has no access, rather than access to everything.
    /// </summary>
    internal static void Attach(NimBusResource resource) =>
        resource.Builder.Pipeline.WithFinalAction(
            AzureEnvironmentResource.PrepareResourcesStepName,
            context =>
            {
                Configure(resource, context.Model);
                return Task.CompletedTask;
            });

    private static void Configure(NimBusResource resource, DistributedApplicationModel model)
    {
        // WithServiceBus checked this too, but a connection resource can start to refer to an Azure
        // Service Bus afterwards. Aspire has just assigned the roles from what it refers to now.
        resource.EnsureNotIndirectAzureServiceBus(resource.ServiceBus.Resource);

        if (resource.AzureServiceBus?.Resource is not { } serviceBus)
            return;

        // Aspire creates one role assignment resource per app and Service Bus, also when several
        // stacks share both. The first of those stacks writes the roles for all of them.
        var stacks = model.Resources.OfType<NimBusResource>()
            .Where(stack => ReferenceEquals(stack.AzureServiceBus?.Resource, serviceBus))
            .ToList();

        foreach (var assignment in model.Resources.OfType<AzureRoleAssignmentResource>().ToList())
        {
            if (!ReferenceEquals(assignment.TargetAzureResource, serviceBus)
                || assignment is not { OwnerResource: { } owner, IdentityResource: { } identity })
            {
                continue;
            }

            var hosting = stacks.Where(stack => stack.EndpointIds.ContainsKey(owner)).ToList();
            if (hosting.Count == 0 || !ReferenceEquals(hosting[0], resource))
                continue;

            var endpointIds = hosting.SelectMany(stack => stack.EndpointIds[owner])
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            resource.Builder.CreateResourceBuilder(assignment)
                .ConfigureInfrastructure(infra => AddAssignments(infra, serviceBus, identity, endpointIds));
        }
    }

    private static void AddAssignments(
        AzureResourceInfrastructure infra,
        AzureServiceBusResource serviceBus,
        AzureUserAssignedIdentityResource identity,
        List<string> endpointIds)
    {
        var serviceBusNamespace = (ServiceBusNamespace)serviceBus.AddAsExistingResource(infra);
        var principalId = identity.PrincipalId.AsProvisioningParameter(infra, AzureBicepResource.KnownParameters.PrincipalId);

        // The developer chose the names of the Service Bus and of the parameters it uses, so make sure
        // no identifier below equals one of them.
        var taken = infra.GetProvisionableResources().OfType<NamedProvisionableConstruct>().Select(c => c.BicepIdentifier).ToList();
        var prefix = $"{serviceBusNamespace.BicepIdentifier}_endpoint";
        while (taken.Any(identifier => identifier.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            prefix += "_";

        for (var i = 0; i < endpointIds.Count; i++)
        {
            // Numbered, because two endpoint ids can normalize to the same Bicep identifier.
            var topic = ServiceBusTopic.FromExisting($"{prefix}{i}");
            topic.Name = endpointIds[i];
            topic.Parent = serviceBusNamespace;
            infra.Add(topic);
            infra.Add(Assign(topic, topic.Id, ServiceBusBuiltInRole.AzureServiceBusDataSender, principalId));

            var subscriptions = ReceivedSubscriptions(endpointIds[i]);
            for (var j = 0; j < subscriptions.Count; j++)
            {
                var subscription = ServiceBusSubscription.FromExisting($"{topic.BicepIdentifier}_subscription{j}");
                subscription.Name = subscriptions[j];
                subscription.Parent = topic;
                infra.Add(subscription);
                infra.Add(Assign(subscription, subscription.Id, ServiceBusBuiltInRole.AzureServiceBusDataReceiver, principalId));
            }
        }
    }

    private static RoleAssignment Assign(
        ProvisionableResource entity,
        BicepValue<ResourceIdentifier> entityId,
        ServiceBusBuiltInRole role,
        ProvisioningParameter principalId)
    {
        var roleDefinitionId = BicepFunction.GetSubscriptionResourceId(
            "Microsoft.Authorization/roleDefinitions", role.ToString());

        return new RoleAssignment($"{entity.BicepIdentifier}_{ServiceBusBuiltInRole.GetBuiltInRoleName(role)}")
        {
            Name = BicepFunction.CreateGuid(entityId, principalId, roleDefinitionId),
            Scope = new IdentifierExpression(entity.BicepIdentifier),
            PrincipalType = RoleManagementPrincipalType.ServicePrincipal,
            PrincipalId = principalId,
            RoleDefinitionId = roleDefinitionId,
        };
    }
}
