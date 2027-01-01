using Statevia.Core.Engine.Abstractions;

namespace Statevia.Core.Engine.Engine;

/// <summary>
/// Checkpoint の検証と、書き出しに使う値の導出を 1 か所にまとめる。
/// </summary>
/// <remarks>
/// <para>
/// 検証は、Restore の入口（渡された Checkpoint を信頼しない）と、Checkpoint の作成の直前の両方で使う。
/// 失敗は 2 種類で区別する。再試行しても直らないもの（<see cref="CheckpointInvalidException"/>）と、
/// 形式の版が新しくこの Engine では読めないもの（<see cref="CheckpointVersionNewerException"/>）。
/// 古い版は専用の経路を作らず、ほかの恒久的な失敗と同じ扱いにする。
/// </para>
/// <para>
/// 例外の本文には、Checkpoint の入力・出力を含めない。
/// </para>
/// </remarks>
internal static class CheckpointFactory
{
    /// <summary>
    /// Restore の入口で行う検証。形式の版・実行 ID・定義の名前と要約・不変条件を確かめる。
    /// </summary>
    /// <param name="executionId">復元しようとしている実行の ID。別の実行の Checkpoint を取り違えて載せないため、中の ID と照合する。</param>
    /// <param name="checkpoint">渡された Checkpoint。</param>
    /// <param name="definition">実行が固定した定義の版をコンパイルした結果。</param>
    /// <param name="expectedGraphHash"><paramref name="definition"/> の GraphHash。</param>
    /// <param name="requireClosedSteps">
    /// ステップの境目の断面だけを許すとき true（完了したノードは出辺・Join への到着・終端のどれかを持つ、終端に発行済みと待機が残らない）。
    /// Restore の入口では true にする。false は、Checkpoint を作る直前の確かめ（<see cref="ValidateInvariants"/>）で使う。
    /// </param>
    /// <exception cref="CheckpointVersionNewerException">形式の版がこの Engine より新しいとき。</exception>
    /// <exception cref="CheckpointInvalidException">古い版・実行か定義の取り違え・不変条件の違反のとき。</exception>
    public static void ValidateForRestore(
        string executionId,
        ExecutionRuntimeCheckpoint checkpoint,
        CompiledWorkflowDefinition definition,
        string expectedGraphHash,
        bool requireClosedSteps)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        ArgumentNullException.ThrowIfNull(checkpoint);
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentException.ThrowIfNullOrEmpty(expectedGraphHash);

        if (checkpoint.SchemaVersion > ExecutionRuntimeCheckpoint.CurrentSchemaVersion)
        {
            throw new CheckpointVersionNewerException(
                $"Checkpoint schema version {checkpoint.SchemaVersion} is newer than supported version {ExecutionRuntimeCheckpoint.CurrentSchemaVersion}.");
        }

        if (checkpoint.SchemaVersion != ExecutionRuntimeCheckpoint.CurrentSchemaVersion)
        {
            throw new CheckpointInvalidException(
                $"Unsupported checkpoint schema version {checkpoint.SchemaVersion}.");
        }

        if (!string.Equals(checkpoint.ExecutionId, executionId, StringComparison.Ordinal))
        {
            throw new CheckpointInvalidException(
                $"Execution id mismatch: checkpoint='{checkpoint.ExecutionId}', requested='{executionId}'.");
        }

        if (!string.Equals(definition.Name, checkpoint.DefinitionName, StringComparison.OrdinalIgnoreCase))
        {
            throw new CheckpointInvalidException(
                $"Definition name mismatch: checkpoint='{checkpoint.DefinitionName}', provided='{definition.Name}'.");
        }

        if (!string.Equals(checkpoint.GraphHash, expectedGraphHash, StringComparison.Ordinal))
        {
            throw new CheckpointInvalidException(
                $"Graph hash mismatch for execution '{checkpoint.ExecutionId}': the definition differs from the one the checkpoint was created with.");
        }

        ValidateInvariants(checkpoint, requireClosedSteps, definition.ForkTable.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 不変条件（<c>engine-checkpoint-lifecycle</c> §2.4 の 1〜5）を確かめる。6（定義との結び付き）は <see cref="ValidateForRestore"/> が確かめる。
    /// </summary>
    /// <param name="checkpoint">検証する Checkpoint。</param>
    /// <param name="requireClosedSteps"><see cref="ValidateForRestore"/> と同じ。</param>
    /// <param name="forkStates">
    /// 定義の Fork の State 名。物理 Fork の親は、Fork の State のノードが出辺を持たずに完了する（枝は別の実行になる）ので、閉じたノードとして扱う。
    /// 省略時は、Fork の State を特別に扱わない。
    /// </param>
    /// <exception cref="CheckpointInvalidException">不変条件を満たさないとき。</exception>
    public static void ValidateInvariants(ExecutionRuntimeCheckpoint checkpoint, bool requireClosedSteps, IReadOnlySet<string>? forkStates = null)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);

        // 5. checkpointSeq は 0 以上。
        if (checkpoint.CheckpointSeq < 0)
        {
            throw Invalid(checkpoint, "checkpointSeq must not be negative.");
        }

        var nodes = checkpoint.Graph.Nodes;
        var nodeIds = nodes.Select(node => node.NodeId).ToList();
        if (nodeIds.Distinct(StringComparer.Ordinal).Count() != nodeIds.Count)
        {
            throw Invalid(checkpoint, "node ids must be unique.");
        }

        // 2. Action を呼ぶノードは Occurrence と配送回数を持ち、Occurrence は State の通算以下。
        foreach (var node in nodes)
        {
            ValidateNodeCounts(checkpoint, node);
        }

        // 1 と 3. 完了したノードは Fact を持つ。
        var withoutFact = nodes.FirstOrDefault(node => node.State is NodeState.Completed && string.IsNullOrWhiteSpace(node.Fact));
        if (withoutFact is not null)
        {
            throw Invalid(checkpoint, $"completed node '{withoutFact.NodeId}' must have a fact.");
        }

        // フェーズとノードの状態の対応。
        var dispatched = nodes.Count(node => node.State is NodeState.Dispatched);
        var waiting = nodes.Count(node => node.State is NodeState.Waiting);
        switch (checkpoint.Phase)
        {
            case ExecutionPhase.Created when nodes.Count > 0:
                throw Invalid(checkpoint, "a created execution must not have nodes.");
            case ExecutionPhase.Created when checkpoint.Start is null:
                throw Invalid(checkpoint, "a created execution must have the start state and input.");
            case ExecutionPhase.Parked when dispatched > 0:
                throw Invalid(checkpoint, "a parked execution must not have dispatched nodes.");
            case ExecutionPhase.Terminal when !checkpoint.IsTerminal:
                throw Invalid(checkpoint, "a terminal phase requires a terminal flag.");
            case not ExecutionPhase.Terminal when checkpoint.IsTerminal:
                throw Invalid(checkpoint, "a terminal flag requires the terminal phase.");
            case ExecutionPhase.Terminal when requireClosedSteps && (dispatched > 0 || waiting > 0):
                throw Invalid(checkpoint, "a terminal execution must not have dispatched or waiting nodes.");
        }

        // 4. 枝の範囲が閉じている。
        ValidateBranchScopes(checkpoint, nodes.Where(node => node.State is not NodeState.Completed).Select(node => node.NodeId).ToHashSet(StringComparer.Ordinal));

        ValidateNodeReferences(checkpoint);

        // 3. 完了したノードは、出辺を持つか、Join に到着済みか、実行の終端の原因である（ステップの境目の断面だけ）。
        if (requireClosedSteps)
        {
            ValidateCompletedNodesAreClosed(checkpoint, forkStates ?? new HashSet<string>());
        }
    }

    /// <summary>
    /// 書き出すノードの状態から、実行のフェーズを導く。
    /// </summary>
    /// <param name="isTerminal">完了・失敗・取り消しのどれかで終わったか。</param>
    /// <param name="nodes">グラフのノード。</param>
    /// <returns>実行のフェーズ。</returns>
    public static ExecutionPhase DerivePhase(bool isTerminal, IReadOnlyList<CheckpointGraphNode> nodes)
    {
        if (isTerminal)
        {
            return ExecutionPhase.Terminal;
        }

        if (nodes.Count == 0)
        {
            return ExecutionPhase.Created;
        }

        // 発行済みが 0 なら、残りは待機と Join 待ちだけ（Join 待ちは開いているノードを持たない）。
        var hasDispatched = nodes.Any(node => node.State is NodeState.Dispatched);
        return hasDispatched ? ExecutionPhase.Running : ExecutionPhase.Parked;
    }

    private static void ValidateNodeCounts(ExecutionRuntimeCheckpoint checkpoint, CheckpointGraphNode node)
    {
        if (node.Occurrence < 1)
        {
            throw Invalid(checkpoint, $"node '{node.NodeId}' must have an occurrence of at least 1.");
        }

        if (node.State is NodeState.Dispatched && node.DeliveryCount < 1)
        {
            throw Invalid(checkpoint, $"dispatched node '{node.NodeId}' must have a delivery count of at least 1.");
        }

        if (checkpoint.StateOccurrences.TryGetValue(node.NodeName, out var total) && node.Occurrence > total)
        {
            throw Invalid(checkpoint, $"node '{node.NodeId}' has an occurrence above the last occurrence of its state.");
        }
    }

    /// <summary>Context の State と合流していない Fork が、完了したノードを指すことを確かめる。出力はノードにしか無いので、指す先が無いと値を失う。</summary>
    private static void ValidateNodeReferences(ExecutionRuntimeCheckpoint checkpoint)
    {
        var completed = checkpoint.Graph.Nodes
            .Where(node => node.State is NodeState.Completed)
            .Select(node => node.NodeId)
            .ToHashSet(StringComparer.Ordinal);
        var dangling = (checkpoint.BranchScopes ?? [])
            .Select(scope => scope.Context)
            .Append(checkpoint.Context)
            .SelectMany(context => context.StateNodeIds?.Values ?? [])
            .Concat((checkpoint.PendingForks ?? []).Select(fork => fork.NodeId))
            .FirstOrDefault(nodeId => !completed.Contains(nodeId));
        if (dangling is not null)
        {
            throw Invalid(checkpoint, $"a state output or a pending fork refers to node '{dangling}', which is missing or not completed.");
        }
    }

    private static void ValidateBranchScopes(ExecutionRuntimeCheckpoint checkpoint, HashSet<string> openNodeIds)
    {
        var scopes = checkpoint.BranchScopes ?? [];
        var scopeIds = scopes.Select(scope => scope.Id).ToHashSet(StringComparer.Ordinal);
        if (scopeIds.Count != scopes.Count)
        {
            throw Invalid(checkpoint, "branch scope ids must be unique.");
        }

        var orphan = scopes.FirstOrDefault(scope => scope.ParentScopeId is not null && !scopeIds.Contains(scope.ParentScopeId));
        if (orphan is not null)
        {
            throw Invalid(checkpoint, $"branch scope '{orphan.Id}' refers to a missing parent scope.");
        }

        var nodeScopeIds = checkpoint.NodeBranchScopeIds ?? new Dictionary<string, string>();
        var nodeIds = checkpoint.Graph.Nodes.Select(node => node.NodeId).ToHashSet(StringComparer.Ordinal);
        var missingNode = nodeScopeIds.Keys.FirstOrDefault(nodeId => !nodeIds.Contains(nodeId));
        if (missingNode is not null)
        {
            throw Invalid(checkpoint, $"branch scope map refers to a missing node '{missingNode}'.");
        }

        var danglingNode = nodeScopeIds.Where(pair => !scopeIds.Contains(pair.Value)).Select(pair => pair.Key).FirstOrDefault();
        if (danglingNode is not null)
        {
            throw Invalid(checkpoint, $"node '{danglingNode}' refers to a missing branch scope.");
        }

        // どの枝も、発行済みか待機のノードを 1 つ以上持つか、Join に到着済みか、内側の枝（入れ子の Fork）を持つ。
        var parentScopeIds = scopes.Select(scope => scope.ParentScopeId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var emptyScope = scopes.FirstOrDefault(scope =>
            scope.ArrivalOrder is null
            && !parentScopeIds.Contains(scope.Id)
            && !nodeScopeIds.Any(pair => pair.Value == scope.Id && openNodeIds.Contains(pair.Key)));
        if (emptyScope is not null)
        {
            throw Invalid(checkpoint, $"branch scope '{emptyScope.Id}' has neither an open node, an arrival at its join nor an inner branch.");
        }
    }

    private static void ValidateCompletedNodesAreClosed(ExecutionRuntimeCheckpoint checkpoint, IReadOnlySet<string> forkStates)
    {
        var withOutgoing = checkpoint.Graph.Edges.Select(edge => edge.From).ToHashSet(StringComparer.Ordinal);
        var joined = checkpoint.Join.JoinSourceNodeIds.Values
            .SelectMany(sources => sources.Values)
            .ToHashSet(StringComparer.Ordinal);
        var terminalCause = checkpoint.IsTerminal;
        var unclosed = checkpoint.Graph.Nodes.FirstOrDefault(node =>
            node.State is NodeState.Completed
            && !terminalCause
            && !withOutgoing.Contains(node.NodeId)
            && !joined.Contains(node.NodeId)
            && !forkStates.Contains(node.NodeName));
        if (unclosed is not null)
        {
            throw Invalid(checkpoint, $"completed node '{unclosed.NodeId}' has no outgoing edge, join arrival or terminal cause.");
        }
    }

    private static CheckpointInvalidException Invalid(ExecutionRuntimeCheckpoint checkpoint, string reason) =>
        new($"Invalid checkpoint for execution '{checkpoint.ExecutionId}': {reason}");
}
