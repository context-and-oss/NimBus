namespace CrmErpDemo.LoadTest.Targets;

/// <summary>
/// Refuses to load an environment with a production name: the names nimbus-ops'
/// <c>SimulationEnvironmentPolicy</c> blocks, matched the same way (trimmed, any case).
/// </summary>
internal static class ProductionGuard
{
    /// <summary>The blocked names. No option overrides them.</summary>
    public static readonly IReadOnlySet<string> ProductionNames =
        new HashSet<string>(["prod", "production", "prd", "live"], StringComparer.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="environment"/> is a production name.</summary>
    public static bool IsProductionName(string? environment) =>
        !string.IsNullOrWhiteSpace(environment) && ProductionNames.Contains(environment.Trim());

    /// <summary>Throws when the Monitor feed reports a production environment.</summary>
    public static void EnsureNotProduction(string? environment)
    {
        if (IsProductionName(environment))
        {
            throw new LoadTestException(
                $"nimbus-ops reports the environment '{environment!.Trim()}', a production name. The load-test tool never runs against production.");
        }
    }
}
