namespace Statevia.Core.Engine.Definition.Validation;

/// <summary>Fork 領域スナップショットをコンテキストへ載せる（指摘は出さない）。</summary>
internal sealed class ForkRegionSnapshotRule : IValidationRule
{
    /// <inheritdoc />
    public string RuleId => "ForkRegion.Snapshot";

    /// <inheritdoc />
    public ValidationPhase Phase => ValidationPhase.ForkRegion;

    /// <inheritdoc />
    public int Weight => 0;

    /// <inheritdoc />
    public void Validate(
        WorkflowDefinition definition,
        DefinitionValidationContext context,
        ICollection<ValidationIssue> issues)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(context);
        context.ForkRegion = ForkRegionSnapshotBuilder.Build(definition);
        _ = issues;
    }
}

/// <summary>1 つの Fork の枝の数が上限（<see cref="DefinitionValidator.MaxForkBranches"/>）を超えている。</summary>
/// <remarks>
/// <para>Fork を書いた遷移ごとに数える。条件つき遷移の <c>cases</c> / <c>default</c> に書いた Fork と、入れ子の Fork も、それぞれ別に数える。</para>
/// <para>ほかの Fork 領域の指摘が件数の上限に達しても省かれないように、フェーズの先頭で調べる。</para>
/// </remarks>
internal sealed class ForkRegionBranchLimitRule : IValidationRule
{
    /// <inheritdoc />
    public string RuleId => "ForkRegion.TooManyBranches";

    /// <inheritdoc />
    public ValidationPhase Phase => ValidationPhase.ForkRegion;

    /// <inheritdoc />
    public int Weight => 5;

    /// <inheritdoc />
    public void Validate(
        WorkflowDefinition definition,
        DefinitionValidationContext context,
        ICollection<ValidationIssue> issues)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ForkRegionRuleSupport.AddAll(
            issues,
            definition.States.SelectMany(state => (state.Value.On?.Values ?? [])
                .SelectMany(ForkBranchCounts)
                .Where(static count => count > DefinitionValidator.MaxForkBranches)
                .Select(count => new ValidationIssue(
                    RuleId,
                    $"Fork '{state.Key}' has {count} branches. The maximum is {DefinitionValidator.MaxForkBranches}.",
                    state.Key))));
    }

    /// <summary>遷移と、その <c>cases</c> / <c>default</c> に書かれた Fork の枝の数を、Fork ごとに返す。</summary>
    private static IEnumerable<int> ForkBranchCounts(TransitionDefinition transition)
    {
        IEnumerable<int> own = transition.Fork is { Count: > 0 } branches ? [branches.Count] : [];
        IEnumerable<int> cases = transition.Cases?.SelectMany(static c => ForkBranchCounts(c.Transition)) ?? [];
        IEnumerable<int> fallback = transition.Default is { } next ? ForkBranchCounts(next) : [];
        return own.Concat(cases).Concat(fallback);
    }
}

/// <summary>領域外から枝 Body への侵入。</summary>
internal sealed class ForkRegionIngressRule : IValidationRule
{
    /// <inheritdoc />
    public string RuleId => "ForkRegion.IngressFromOutside";

    /// <inheritdoc />
    public ValidationPhase Phase => ValidationPhase.ForkRegion;

    /// <inheritdoc />
    public int Weight => 10;

    /// <inheritdoc />
    public void Validate(
        WorkflowDefinition definition,
        DefinitionValidationContext context,
        ICollection<ValidationIssue> issues)
    {
        if (context.ForkRegion is not { } snap)
        {
            return;
        }

        ForkRegionRuleSupport.AddAll(
            issues,
            snap.Edges
                .Where(e => !ForkRegionRuleSupport.IsLegalForkEntry(snap, e))
                .Where(e => ForkRegionRuleSupport.LocateBody(snap, e.To) is not null
                    && ForkRegionRuleSupport.LocateBody(snap, e.From) is null)
                .Select(e => new ValidationIssue(
                    RuleId,
                    $"Fork region ingress from '{e.From}' into '{e.To}'.",
                    e.To)));
    }
}

/// <summary>Join 経由なしの領域外脱出（Failed 辺を含む。Failed は Join 供給に数えない）。</summary>
internal sealed class ForkRegionEgressRule : IValidationRule
{
    /// <inheritdoc />
    public string RuleId => "ForkRegion.EgressWithoutJoin";

    /// <inheritdoc />
    public ValidationPhase Phase => ValidationPhase.ForkRegion;

    /// <inheritdoc />
    public int Weight => 20;

    /// <inheritdoc />
    public void Validate(
        WorkflowDefinition definition,
        DefinitionValidationContext context,
        ICollection<ValidationIssue> issues)
    {
        if (context.ForkRegion is not { } snap)
        {
            return;
        }

        ForkRegionRuleSupport.AddAll(
            issues,
            snap.Edges
                .Where(e => !ForkRegionRuleSupport.IsLegalForkEntry(snap, e))
                .Select(e => (Edge: e, From: ForkRegionRuleSupport.LocateBody(snap, e.From)))
                .Where(x => x.From is { } from
                    && !ForkRegionRuleSupport.IsLegalExit(snap, from.Pair, from.BranchHead, x.Edge.To))
                .Select(x => new ValidationIssue(
                    RuleId,
                    $"Fork region egress from '{x.Edge.From}' to '{x.Edge.To}' without join '{x.From!.Value.Pair.JoinState}'.",
                    x.Edge.From)));
    }
}

/// <summary>他枝 Body 横断（同一 Fork 兄弟を含む）。</summary>
internal sealed class ForkRegionCrossBranchRule : IValidationRule
{
    /// <inheritdoc />
    public string RuleId => "ForkRegion.CrossBranch";

    /// <inheritdoc />
    public ValidationPhase Phase => ValidationPhase.ForkRegion;

    /// <inheritdoc />
    public int Weight => 30;

    /// <inheritdoc />
    public void Validate(
        WorkflowDefinition definition,
        DefinitionValidationContext context,
        ICollection<ValidationIssue> issues)
    {
        if (context.ForkRegion is not { } snap)
        {
            return;
        }

        ForkRegionRuleSupport.AddAll(
            issues,
            snap.Pairs.SelectMany(pair => pair.SharedBodyStates
                .Select(state => new ValidationIssue(
                    RuleId,
                    $"Fork '{pair.ForkState}' branch bodies share node '{state}'.",
                    state))));

        ForkRegionRuleSupport.AddAll(
            issues,
            snap.Edges
                .Select(e => (
                    Edge: e,
                    From: ForkRegionRuleSupport.LocateBody(snap, e.From),
                    To: ForkRegionRuleSupport.LocateBody(snap, e.To)))
                .Where(x => x.From is { } from && x.To is { } to
                    && string.Equals(from.Pair.ForkState, to.Pair.ForkState, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(from.BranchHead, to.BranchHead, StringComparison.OrdinalIgnoreCase))
                .Select(x => new ValidationIssue(
                    RuleId,
                    $"Cross-branch edge '{x.Edge.From}' → '{x.Edge.To}' in fork '{x.From!.Value.Pair.ForkState}'.",
                    x.Edge.From)));
    }
}

/// <summary>内側 Body と外側の別枝との横断。</summary>
internal sealed class ForkRegionNestedCrossRule : IValidationRule
{
    /// <inheritdoc />
    public string RuleId => "ForkRegion.NestedCrossBranch";

    /// <inheritdoc />
    public ValidationPhase Phase => ValidationPhase.ForkRegion;

    /// <inheritdoc />
    public int Weight => 40;

    /// <inheritdoc />
    public void Validate(
        WorkflowDefinition definition,
        DefinitionValidationContext context,
        ICollection<ValidationIssue> issues)
    {
        if (context.ForkRegion is not { } snap)
        {
            return;
        }

        ForkRegionRuleSupport.AddAll(issues, snap.Edges.SelectMany(e => IssuesFor(snap, e)));
    }

    /// <summary>1 辺について NestedCross 指摘を返す。</summary>
    private IEnumerable<ValidationIssue> IssuesFor(ForkRegionSnapshot snap, ControlEdge edge)
    {
        if (ForkRegionRuleSupport.LocateBody(snap, edge.From) is not { } from
            || ForkRegionRuleSupport.LocateBody(snap, edge.To) is not { } to)
        {
            return [];
        }

        if (string.Equals(from.Pair.ForkState, to.Pair.ForkState, StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        return IssuesForDistinctPairs(snap, edge, from, to);
    }

    /// <summary>異なる Fork ペア間の横断指摘。</summary>
    private IEnumerable<ValidationIssue> IssuesForDistinctPairs(
        ForkRegionSnapshot snap,
        ControlEdge edge,
        BodyLocation from,
        BodyLocation to)
    {
        var fromIsInner = to.Pair.JoinSuppliers.Contains(from.Pair.JoinState);
        var toIsInner = from.Pair.JoinSuppliers.Contains(to.Pair.JoinState);
        if (!fromIsInner && !toIsInner)
        {
            return
            [
                new ValidationIssue(
                    RuleId,
                    $"Nested or parallel region cross '{edge.From}' → '{edge.To}'.",
                    edge.From)
            ];
        }

        return InnerOuterIssues(snap, edge, from, to, fromIsInner, toIsInner);
    }

    /// <summary>入れ子の内外横断。</summary>
    private IEnumerable<ValidationIssue> InnerOuterIssues(
        ForkRegionSnapshot snap,
        ControlEdge edge,
        BodyLocation from,
        BodyLocation to,
        bool fromIsInner,
        bool toIsInner)
    {
        if (fromIsInner && !string.Equals(edge.To, from.Pair.ForkState, StringComparison.OrdinalIgnoreCase))
        {
            yield return new ValidationIssue(
                RuleId,
                $"Inner region '{from.Pair.ForkState}' crosses to outer node '{edge.To}'.",
                edge.From);
        }

        if (toIsInner && !ForkRegionRuleSupport.IsLegalForkEntry(snap, edge)
            && !string.Equals(edge.From, to.Pair.ForkState, StringComparison.OrdinalIgnoreCase))
        {
            yield return new ValidationIssue(
                RuleId,
                $"Outer node '{edge.From}' enters inner region '{to.Pair.ForkState}' at '{edge.To}'.",
                edge.From);
        }
    }
}

/// <summary>Join-all が供給経路を持たない。</summary>
internal sealed class ForkRegionJoinNotFedRule : IValidationRule
{
    /// <inheritdoc />
    public string RuleId => "ForkRegion.JoinNotFed";

    /// <inheritdoc />
    public ValidationPhase Phase => ValidationPhase.ForkRegion;

    /// <inheritdoc />
    public int Weight => 50;

    /// <inheritdoc />
    public void Validate(
        WorkflowDefinition definition,
        DefinitionValidationContext context,
        ICollection<ValidationIssue> issues)
    {
        if (context.ForkRegion is not { } snap)
        {
            return;
        }

        ForkRegionRuleSupport.AddAll(
            issues,
            snap.UnpairedJoins.Select(joinState => new ValidationIssue(
                RuleId,
                $"Join '{joinState}' is not paired with a fork branch set.",
                joinState)));

        ForkRegionRuleSupport.AddAll(
            issues,
            snap.Pairs.SelectMany(pair => pair.Branches
                .Where(head => !pair.JoinSuppliers.Contains(head))
                .Select(head => new ValidationIssue(
                    RuleId,
                    $"Branch '{head}' does not supply join '{pair.JoinState}'.",
                    head))));
    }
}

/// <summary>非入れ子の複数 Fork が同一 Join を供給する。</summary>
internal sealed class ForkRegionAmbiguousJoinRule : IValidationRule
{
    /// <inheritdoc />
    public string RuleId => "ForkRegion.AmbiguousJoin";

    /// <inheritdoc />
    public ValidationPhase Phase => ValidationPhase.ForkRegion;

    /// <inheritdoc />
    public int Weight => 60;

    /// <inheritdoc />
    public void Validate(
        WorkflowDefinition definition,
        DefinitionValidationContext context,
        ICollection<ValidationIssue> issues)
    {
        if (context.ForkRegion is not { } snap)
        {
            return;
        }

        ForkRegionRuleSupport.AddAll(
            issues,
            snap.AmbiguousJoins.Select(item => new ValidationIssue(
                RuleId,
                $"Join '{item.JoinState}' is supplied by multiple forks: {string.Join(", ", item.ForkStates)}.",
                item.JoinState)));
    }
}

/// <summary>枝先頭への Fork 以外の入口。</summary>
internal sealed class ForkRegionBranchEntryRule : IValidationRule
{
    /// <inheritdoc />
    public string RuleId => "ForkRegion.BranchHeadExtraEntry";

    /// <inheritdoc />
    public ValidationPhase Phase => ValidationPhase.ForkRegion;

    /// <inheritdoc />
    public int Weight => 70;

    /// <inheritdoc />
    public void Validate(
        WorkflowDefinition definition,
        DefinitionValidationContext context,
        ICollection<ValidationIssue> issues)
    {
        if (context.ForkRegion is not { } snap)
        {
            return;
        }

        var extraEntries = snap.Edges
            .Where(e => !ForkRegionRuleSupport.IsLegalForkEntry(snap, e))
            .ToLookup(static e => e.To, StringComparer.OrdinalIgnoreCase);
        ForkRegionRuleSupport.AddAll(
            issues,
            snap.Pairs.SelectMany(pair => pair.Branches.SelectMany(head =>
                extraEntries[head]
                    .Select(e => new ValidationIssue(
                        RuleId,
                        $"Branch head '{head}' has extra entry from '{e.From}'.",
                        head)))));
    }
}

/// <summary>対応 Join が無い Fork。</summary>
internal sealed class ForkRegionMissingJoinRule : IValidationRule
{
    /// <inheritdoc />
    public string RuleId => "ForkRegion.MissingJoin";

    /// <inheritdoc />
    public ValidationPhase Phase => ValidationPhase.ForkRegion;

    /// <inheritdoc />
    public int Weight => 80;

    /// <inheritdoc />
    public void Validate(
        WorkflowDefinition definition,
        DefinitionValidationContext context,
        ICollection<ValidationIssue> issues)
    {
        if (context.ForkRegion is not { } snap)
        {
            return;
        }

        ForkRegionRuleSupport.AddAll(
            issues,
            snap.UnpairedForks.Select(forkState => new ValidationIssue(
                RuleId,
                $"Fork '{forkState}' has no matching join (branch set as join.all).",
                forkState)));
    }
}

/// <summary>Join 前の他枝 <c>$.states</c> リテラル。</summary>
internal sealed class ForkRegionSiblingStateRefRule : IValidationRule
{
    /// <inheritdoc />
    public string RuleId => "ForkRegion.SiblingStateRef";

    /// <inheritdoc />
    public ValidationPhase Phase => ValidationPhase.ForkRegion;

    /// <inheritdoc />
    public int Weight => 90;

    /// <inheritdoc />
    public void Validate(
        WorkflowDefinition definition,
        DefinitionValidationContext context,
        ICollection<ValidationIssue> issues)
    {
        if (context.ForkRegion is not { } snap)
        {
            return;
        }

        ForkRegionRuleSupport.AddAll(
            issues,
            definition.States
                .Select(kv => (Name: kv.Key, Def: kv.Value, Loc: ForkRegionRuleSupport.LocateBody(snap, kv.Key)))
                .Where(x => x.Loc is not null)
                .SelectMany(x => ForkRegionRuleSupport.EnumerateStatesPathRefs(x.Def)
                    .Select(referenced => (x.Name, Loc: x.Loc!.Value, Referenced: referenced))
                    .Where(y => ForkRegionRuleSupport.LocateBody(snap, y.Referenced) is { } other
                        && string.Equals(y.Loc.Pair.ForkState, other.Pair.ForkState, StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(y.Loc.BranchHead, other.BranchHead, StringComparison.OrdinalIgnoreCase))
                    .Select(y => new ValidationIssue(
                        RuleId,
                        $"State '{y.Name}' references sibling '{y.Referenced}' before join.",
                        y.Name))));
    }
}

/// <summary>枝内 Wait の遷移先が領域外または他枝。</summary>
internal sealed class ForkRegionWaitTargetRule : IValidationRule
{
    /// <inheritdoc />
    public string RuleId => "ForkRegion.WaitTargetOutside";

    /// <inheritdoc />
    public ValidationPhase Phase => ValidationPhase.ForkRegion;

    /// <inheritdoc />
    public int Weight => 100;

    /// <inheritdoc />
    public void Validate(
        WorkflowDefinition definition,
        DefinitionValidationContext context,
        ICollection<ValidationIssue> issues)
    {
        if (context.ForkRegion is not { } snap)
        {
            return;
        }

        ForkRegionRuleSupport.AddAll(
            issues,
            snap.Edges
                .Where(static e => e.Kind is ControlEdgeKind.WaitEvent or ControlEdgeKind.Subscribe)
                .Select(e => (Edge: e, From: ForkRegionRuleSupport.LocateBody(snap, e.From)))
                .Where(x => x.From is { } from
                    && !ForkRegionRuleSupport.IsLegalExit(snap, from.Pair, from.BranchHead, x.Edge.To))
                .Select(x => new ValidationIssue(
                    RuleId,
                    $"Wait target '{x.Edge.To}' from '{x.Edge.From}' leaves fork region of '{x.From!.Value.Pair.ForkState}'.",
                    x.Edge.From)));
    }
}

/// <summary>Fork 領域ルールの共有判定。</summary>
internal static class ForkRegionRuleSupport
{
    /// <summary>Fork の branches 辺かどうか。</summary>
    /// <param name="snap">Fork 領域の解析結果。</param>
    /// <param name="edge">調べる制御辺。</param>
    /// <returns><paramref name="edge"/> が Fork から枝の先頭へ入る辺なら <see langword="true"/>。</returns>
    public static bool IsLegalForkEntry(ForkRegionSnapshot snap, ControlEdge edge) =>
        snap.PairsByFork.TryGetValue(edge.From, out var pair) && pair.BranchBodies.ContainsKey(edge.To);

    /// <summary>ノードが属するペアと枝先頭。領域外なら null。</summary>
    /// <param name="snap">Fork 領域の解析結果。</param>
    /// <param name="node">調べる状態名。</param>
    /// <returns>ノードが属する Fork と Join の組と枝の先頭。どの枝の Body にも無ければ <see langword="null"/>。</returns>
    public static BodyLocation? LocateBody(ForkRegionSnapshot snap, string node) =>
        snap.BodyLocations.TryGetValue(node, out var location) ? location : null;

    /// <summary>指摘を蓄積する。件数の上限を超えたら、残りは調べずに止める。</summary>
    /// <param name="issues">指摘を足す先のコレクション。</param>
    /// <param name="found">足す指摘。</param>
    public static void AddAll(ICollection<ValidationIssue> issues, IEnumerable<ValidationIssue> found)
    {
        // 1 つのルールが続けて呼ぶことがあるので、列挙を始める前にも上限を見る。
        var bounded = issues as BoundedErrorCollection<ValidationIssue>;
        if (bounded is { IsTruncated: true })
        {
            return;
        }

        foreach (var issue in found)
        {
            issues.Add(issue);
            if (bounded is { IsTruncated: true })
            {
                return;
            }
        }
    }

    /// <summary>同一 Body・当該 Join・入れ子 Fork 開始なら合法出口。</summary>
    /// <param name="snap">Fork 領域の解析結果。</param>
    /// <param name="pair">出口を調べる Fork と Join の組。</param>
    /// <param name="fromHead">出口の始点が属する枝の先頭の状態名。</param>
    /// <param name="to">行き先の状態名。</param>
    /// <returns>行き先が対応する Join、同じ枝の Body、または対応する Join へ供給が届く入れ子の Fork なら <see langword="true"/>。</returns>
    public static bool IsLegalExit(ForkRegionSnapshot snap, ForkJoinPair pair, string fromHead, string to)
    {
        if (string.Equals(to, pair.JoinState, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (pair.BranchBodies.TryGetValue(fromHead, out var body) && body.Contains(to))
        {
            return true;
        }

        return snap.PairsByFork.TryGetValue(to, out var nested) && pair.JoinSuppliers.Contains(nested.JoinState);
    }

    /// <summary><c>input</c> 上の <c>$.states…</c> リテラルが指す状態名。</summary>
    /// <param name="stateDef">状態の定義。</param>
    /// <returns>input の path と values の path のうち、<c>$.states</c> で始まるものが指す状態名。</returns>
    public static IEnumerable<string> EnumerateStatesPathRefs(StateDefinition stateDef)
    {
        var fromPath = stateDef.Input?.Path is { } path
            ? ExtractStatesNames(path)
            : [];
        var fromValues = stateDef.Input?.Values?.Values
            .Select(static v => v.Path)
            .OfType<string>()
            .SelectMany(ExtractStatesNames) ?? [];
        return fromPath.Concat(fromValues);
    }

    private static IEnumerable<string> ExtractStatesNames(string path)
    {
        const string prefix = "$.states";
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            yield break;
        }

        var rest = path[prefix.Length..];
        if (rest.StartsWith("['", StringComparison.Ordinal) || rest.StartsWith("[\"", StringComparison.Ordinal))
        {
            var quote = rest[1];
            var end = rest.IndexOf(quote, 2);
            if (end > 2)
            {
                yield return rest[2..end];
            }

            yield break;
        }

        if (rest.Length > 1 && rest[0] == '.')
        {
            var name = rest[1..].Split('.')[0];
            if (name.Length > 0)
            {
                yield return name;
            }
        }
    }
}
