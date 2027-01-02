namespace Statevia.Core.Engine.Definition.Validation;

/// <summary>
/// <see cref="IValidationRule"/> 列をフェーズ順・Weight 順に実行する。
/// Structural / Reachability 失敗時は後続フェーズをスキップする。フェーズ内は <see cref="DefinitionValidator.MaxIssues"/> 件まで集める。
/// </summary>
internal static class ValidationPipeline
{
    /// <summary>実行する検証ルールの一覧。</summary>
    internal static readonly IReadOnlyList<IValidationRule> Rules = CreateRules();

    /// <summary>
    /// 指定フェーズだけ、または全フェーズを実行する。
    /// </summary>
    /// <param name="definition">検証対象。</param>
    /// <param name="onlyPhase">指定時はそのフェーズのみ（Level1/Level2 互換）。null なら全フェーズ。</param>
    /// <returns>検証結果。</returns>
    public static ValidationResult Run(WorkflowDefinition definition, ValidationPhase? onlyPhase)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var context = new DefinitionValidationContext(definition);
        var issues = new BoundedErrorCollection<ValidationIssue>(DefinitionValidator.MaxIssues);
        var phases = onlyPhase is { } single
            ? [single]
            : new[] { ValidationPhase.Structural, ValidationPhase.Reachability, ValidationPhase.ForkRegion };

        foreach (var phase in phases)
        {
            foreach (var rule in RulesFor(phase).TakeWhile(_ => !issues.IsTruncated))
            {
                rule.Validate(definition, context, issues);
            }

            // 前のフェーズに指摘があればここへ来ないので、溜まっている指摘はこのフェーズのもの。
            if (onlyPhase is null && issues.Count > 0)
            {
                break;
            }
        }

        return new ValidationResult(issues.IsTruncated
            ? [.. issues, DefinitionValidator.TruncationNotice]
            : issues.ToArray());
    }

    private static IEnumerable<IValidationRule> RulesFor(ValidationPhase phase) =>
        Rules
            .Where(r => r.Phase == phase)
            .OrderBy(static r => r.Weight)
            .ThenBy(static r => r.RuleId, StringComparer.Ordinal);

    private static IReadOnlyList<IValidationRule> CreateRules() =>
    [
        new RequiredStatesRule(),
        new StateGraphRule(),
        new UnreachableStatesRule(),
        new CircularJoinRule(),
        new ForkRegionSnapshotRule(),
        new ForkRegionBranchLimitRule(),
        new ForkRegionIngressRule(),
        new ForkRegionEgressRule(),
        new ForkRegionCrossBranchRule(),
        new ForkRegionNestedCrossRule(),
        new ForkRegionJoinNotFedRule(),
        new ForkRegionAmbiguousJoinRule(),
        new ForkRegionBranchEntryRule(),
        new ForkRegionMissingJoinRule(),
        new ForkRegionSiblingStateRefRule(),
        new ForkRegionWaitTargetRule()
    ];
}
