using System.Collections.Generic;
using Newtonsoft.Json;

namespace NimBus.MessageStore.States;

/// <summary>
/// Platform-wide Azure Cost Management resource filter settings shared across all Site Owners.
/// A single record: one row on SQL Server, one document with a fixed id on Cosmos. A store
/// that has never been written returns these defaults — every resource in the resource group
/// is included.
/// </summary>
public class AzureCostSettings
{
    /// <summary>Fixed id of the singleton record.</summary>
    public const string SingletonId = "AzureCostSettings";

    /// <summary>Record id. Always <see cref="SingletonId"/>.</summary>
    [JsonProperty(PropertyName = "id")]
    public string Id { get; set; } = SingletonId;

    /// <summary>
    /// Azure Resource Manager resource IDs excluded from the Manage → Cost view
    /// (matched case-insensitively). Empty means every resource in the resource group
    /// is included.
    /// </summary>
    public List<string> ExcludedResourceIds { get; set; } = new();
}
