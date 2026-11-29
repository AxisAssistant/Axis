using Axis.Core.Contracts;

namespace Axis.Core.Application;

/// <summary>Deterministic default policy. Model output cannot change these decisions.</summary>
public sealed class DefaultPermissionPolicy : IPermissionPolicy
{
    public PolicyDecision Evaluate(ToolDefinition tool, System.Text.Json.JsonElement arguments)
    {
        var decision = tool.Risk switch
        {
            ToolRisk.ReadOnly or ToolRisk.RoutineCommand or ToolRisk.ReversibleWrite =>
                new PolicyDecision(PolicyOutcome.Allow, "This action is within the configured autonomous action classes."),
            ToolRisk.PermanentDeletion or ToolRisk.FinancialTransaction or ToolRisk.SensitiveCommunication or
                ToolRisk.SignificantSystemChange or ToolRisk.PermissionSystemChange or ToolRisk.ExternalSensitiveDisclosure =>
                new PolicyDecision(PolicyOutcome.RequireConfirmation, "This action requires user confirmation under the autonomy policy."),
            ToolRisk.SelfPermissionEscalation =>
                new PolicyDecision(PolicyOutcome.Deny, "The assistant cannot grant itself additional permissions."),
            _ => new PolicyDecision(PolicyOutcome.Deny, "The action has no recognized permission classification.")
        };

        if (decision.Outcome != PolicyOutcome.Allow || tool.ExternalDataArguments is null || arguments.ValueKind != System.Text.Json.JsonValueKind.Object)
            return decision;

        foreach (var parameter in tool.ExternalDataArguments)
        {
            if (arguments.TryGetProperty(parameter, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String &&
                ExternalDataSensitivity.RequiresConfirmation(value.GetString() ?? string.Empty))
                return new(PolicyOutcome.RequireConfirmation, "This query may disclose sensitive personal information to an external search provider.");
        }
        return decision;
    }
}
