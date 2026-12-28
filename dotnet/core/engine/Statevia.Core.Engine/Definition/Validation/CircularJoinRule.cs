namespace Statevia.Core.Engine.Definition.Validation;

/// <summary>Join 同士の循環待機を検出する。</summary>
internal sealed class CircularJoinRule : IValidationRule
{
    /// <inheritdoc />
    public string RuleId => "Reachability.CircularJoin";

    /// <inheritdoc />
    public ValidationPhase Phase => ValidationPhase.Reachability;

    /// <inheritdoc />
    public int Weight => 20;

    /// <inheritdoc />
    public void Validate(
        WorkflowDefinition definition,
        DefinitionValidationContext context,
        ICollection<ValidationIssue> issues)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(issues);
        if (context.InitialState == null)
        {
            return;
        }

        var waitingForever = Level2Validator.FindJoinsWaitingOnCycle(definition);
        foreach (var stateName in definition.States.Keys.Where(waitingForever.Contains))
        {
            issues.Add(new ValidationIssue(
                RuleId,
                $"Circular join detected involving: {stateName}",
                stateName));
        }
    }
}
