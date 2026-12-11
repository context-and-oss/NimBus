namespace NimBus.CommandLine;

/// <summary>
/// Parses the <c>--cost-visibility</c> option for <c>nb infra apply</c> and <c>nb setup</c>
/// (Spec 055). Tri-state: <c>null</c> keeps existing settings (new deployments stay off),
/// <c>true</c> (<c>on</c>) enables cost visibility and grants Cost Management Reader on the
/// resource group, and <c>false</c> (<c>off</c>) disables it and deletes the role assignment.
/// </summary>
internal static class CostVisibilitySelection
{
    internal const string Option = "--cost-visibility";
    internal const string CostManagementReaderRoleId = "72fafb9e-0641-4937-9268-a91bfd8191a3";

    public static bool? Parse(string? value)
    {
        var trimmed = string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToLowerInvariant();
        return trimmed switch
        {
            null => null,
            "on" => true,
            "off" => false,
            _ => throw new CommandException($"Unknown {Option} value '{value}'. Expected 'on' or 'off'."),
        };
    }

    public static string ToParameterValue(bool enabled) => enabled ? "on" : "off";
}
