namespace Axis.Core.Contracts.Plugins;

/// <summary>
/// User-selected OS resource envelope for one plugin process. These grants are not declared by
/// the plugin and are separate from the risk assigned to each MCP tool.
/// </summary>
public enum PluginResourceKind
{
    DirectoryRead,
    DirectoryWrite,
    InternetClient
}

public sealed record PluginResourceGrant(PluginResourceKind Kind, string? Target = null);

public static class PluginResourceGrantEvaluator
{
    public static bool IsValid(PluginResourceGrant grant)
    {
        ArgumentNullException.ThrowIfNull(grant);
        return grant.Kind switch
        {
            PluginResourceKind.DirectoryRead or PluginResourceKind.DirectoryWrite =>
                !string.IsNullOrWhiteSpace(grant.Target),
            PluginResourceKind.InternetClient => grant.Target is null,
            _ => false
        };
    }

    public static void Validate(IReadOnlyCollection<PluginResourceGrant> grants)
    {
        ArgumentNullException.ThrowIfNull(grants);
        if (grants.Any(grant => grant is null || !IsValid(grant)))
            throw new ArgumentException("Plugin resource grants must have a supported kind and valid target.", nameof(grants));
    }
}

public sealed record PluginPermission(
    string Scope,
    ToolRisk Risk,
    string? Target = null,
    string? Justification = null);

public sealed record PluginPermissionGrant(
    string Scope,
    ToolRisk Risk,
    string? Target = null)
{
    public bool Covers(PluginPermission required)
    {
        ArgumentNullException.ThrowIfNull(required);

        if (!PluginPermissionEvaluator.IsRiskCompatible(Risk, required.Risk))
            return false;
        if (!string.Equals(Scope, required.Scope, StringComparison.OrdinalIgnoreCase))
            return false;
        if (Target is null)
            return true;
        return required.Target is not null &&
               string.Equals(Target, required.Target, StringComparison.OrdinalIgnoreCase);
    }
}

public sealed record PluginInstallDecision(
    bool RequiresUserApproval,
    bool IsProhibited,
    IReadOnlyList<PluginPermission> UncoveredPermissions,
    string Reason);

/// <summary>
/// Evaluates a plugin's declared permissions against existing grants.
/// Installation without new permissions is autonomous; new permissions require confirmation;
/// any risk class outside the grantable allowlist (permission-system changes, self-escalation,
/// unknown or undefined values) fails closed.
/// </summary>
public static class PluginPermissionEvaluator
{
    /// <summary>
    /// Explicit allowlist of risk classes a plugin may be granted. A <see cref="ToolRisk"/> value
    /// added later is prohibited for plugins until a person classifies it here.
    /// </summary>
    private static bool IsGrantableRisk(ToolRisk risk) => risk is
        ToolRisk.ReadOnly or
        ToolRisk.RoutineCommand or
        ToolRisk.ReversibleWrite or
        ToolRisk.PermanentDeletion or
        ToolRisk.FinancialTransaction or
        ToolRisk.SensitiveCommunication or
        ToolRisk.SignificantSystemChange or
        ToolRisk.ExternalSensitiveDisclosure;

    public static bool IsProhibitedRisk(ToolRisk risk) => !IsGrantableRisk(risk);

    /// <summary>
    /// Compares risk categories explicitly rather than by enum ordinal.
    /// Distinct risk categories never implicitly cover one another.
    /// </summary>
    public static bool IsRiskCompatible(ToolRisk granted, ToolRisk required)
    {
        if (IsProhibitedRisk(granted) || IsProhibitedRisk(required))
            return false;
        return granted == required;
    }

    public static PluginInstallDecision EvaluateInstallation(
        string pluginId,
        IReadOnlyCollection<PluginPermission> requiredPermissions,
        IReadOnlyCollection<PluginPermissionGrant> grantedPermissions)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        ArgumentNullException.ThrowIfNull(requiredPermissions);
        ArgumentNullException.ThrowIfNull(grantedPermissions);
        if (requiredPermissions.Any(permission => permission is null))
            throw new ArgumentException("Required permissions must not contain null entries.", nameof(requiredPermissions));
        if (grantedPermissions.Any(grant => grant is null))
            throw new ArgumentException("Granted permissions must not contain null entries.", nameof(grantedPermissions));

        var prohibited = requiredPermissions
            .Where(permission => IsProhibitedRisk(permission.Risk))
            .ToArray();
        if (prohibited.Length > 0)
        {
            return new PluginInstallDecision(
                RequiresUserApproval: false,
                IsProhibited: true,
                UncoveredPermissions: prohibited,
                Reason: "Plugins cannot request self-permission escalation, permission-system changes, or unknown risk classes.");
        }

        var uncovered = requiredPermissions
            .Where(required => !grantedPermissions.Any(grant => grant.Covers(required)))
            .ToArray();

        if (uncovered.Length == 0)
        {
            return new PluginInstallDecision(
                RequiresUserApproval: false,
                IsProhibited: false,
                UncoveredPermissions: Array.Empty<PluginPermission>(),
                Reason: "All declared permissions are already granted.");
        }

        return new PluginInstallDecision(
            RequiresUserApproval: true,
            IsProhibited: false,
            UncoveredPermissions: uncovered,
            Reason: $"Plugin '{pluginId}' requires {uncovered.Length} new permission(s) and must be approved before installation.");
    }
}
