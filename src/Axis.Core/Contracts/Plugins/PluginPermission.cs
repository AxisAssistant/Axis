namespace Axis.Core.Contracts.Plugins;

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
/// prohibited permission-system or self-escalation risks fail closed.
/// </summary>
public static class PluginPermissionEvaluator
{
    public static bool IsProhibitedRisk(ToolRisk risk) =>
        risk is ToolRisk.SelfPermissionEscalation or ToolRisk.PermissionSystemChange or ToolRisk.Unknown ||
        !Enum.IsDefined(risk);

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
        PluginManifest manifest,
        IReadOnlyCollection<PluginPermissionGrant> grantedPermissions)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(grantedPermissions);

        var prohibited = manifest.RequiredPermissions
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

        var uncovered = manifest.RequiredPermissions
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
            Reason: $"Plugin '{manifest.Id}' requires {uncovered.Length} new permission(s) and must be approved before installation.");
    }
}
