using System.Text.Json;
using System.Text.Json.Serialization;

namespace Statevia.Core.Engine.Abstractions;

/// <summary>
/// 再開可能な実行ランタイム状態のチェックポイント（観測用 <see cref="ExecutionSnapshot"/> とは別）。
/// </summary>
/// <remarks>
/// <para>Engine は永続化を知らない。ホストが JSON 等で保存し、<see cref="IExecutionEngine.Restore"/> に渡して復元する。</para>
/// <para>
/// 形式の版は 4。<see cref="CheckpointSeq"/>（実行ごとに単調増加する Engine の連番）、<see cref="GraphHash"/>（定義の要約）、
/// <see cref="Phase"/> と、ノードごとの状態（<see cref="CheckpointGraphNode.State"/>）を持つ。版 3 以前は読まない。
/// </para>
/// <para>
/// State の出力は、グラフのノード（<see cref="CheckpointGraphNode.Output"/>）だけに持つ。Context からはノードの ID で指す
/// （<see cref="CheckpointContextData.StateNodeIds"/>）。同じ出力を何度も書くと、ステップごとの保存の量が増えるため。
/// </para>
/// <para>所有の世代・Worker ID・Unload の有無のような Host の都合は入れない（所有は Checkpoint と同じテーブルの列に置く）。</para>
/// </remarks>
public sealed class ExecutionRuntimeCheckpoint
{
    /// <summary>チェックポイント JSON スキーマ版（現行は 4）。</summary>
    public const int CurrentSchemaVersion = 4;

    /// <summary>スキーマ版。</summary>
    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    /// <summary>実行インスタンス ID。</summary>
    public required string ExecutionId { get; init; }

    /// <summary>定義名（Restore で渡された <see cref="CompiledWorkflowDefinition.Name"/> と照合）。</summary>
    public required string DefinitionName { get; init; }

    /// <summary>
    /// コンパイル済みの定義の要約（<c>GraphHasher</c> の値）。Restore のとき、実行が固定した定義の版を再コンパイルした結果と照合する。
    /// </summary>
    /// <remarks>空は未設定で、Restore は拒否する。</remarks>
    public string GraphHash { get; init; } = string.Empty;

    /// <summary>この Checkpoint の連番。実行ごとに単調に増え、古い断面で新しい保存を上書きしない判定に使う（Engine が採番する）。</summary>
    public long CheckpointSeq { get; init; }

    /// <summary>実行のフェーズ。</summary>
    public ExecutionPhase Phase { get; init; } = ExecutionPhase.Running;

    /// <summary>終端フラグ。</summary>
    public bool IsCompleted { get; init; }

    /// <summary>キャンセル済みフラグ。</summary>
    public bool IsCancelled { get; init; }

    /// <summary>失敗フラグ。</summary>
    public bool IsFailed { get; init; }

    /// <summary>完了・キャンセル・失敗のいずれかで終端したか。</summary>
    public bool IsTerminal => IsCompleted || IsCancelled || IsFailed;

    /// <summary>アクティブ状態名。</summary>
    public required IReadOnlyList<string> ActiveStates { get; init; }

    /// <summary>State ごとに、何回到達したか（State 名 → 最後に割り当てた Occurrence）。</summary>
    public required IReadOnlyDictionary<string, int> StateOccurrences { get; init; }

    /// <summary>Publish 冪等に使った clientEventId。</summary>
    public required IReadOnlyList<Guid> AppliedPublishClientEventIds { get; init; }

    /// <summary>Cancel 冪等に使った clientEventId。</summary>
    public required IReadOnlyList<Guid> AppliedCancelClientEventIds { get; init; }

    /// <summary>Execution Context 断面。</summary>
    public required CheckpointContextData Context { get; init; }

    /// <summary>実行グラフ断面。</summary>
    public required CheckpointGraphData Graph { get; init; }

    /// <summary>JoinTracker 可変状態。</summary>
    public required CheckpointJoinData Join { get; init; }

    /// <summary>未完了 Wait（nodeId + 許可イベント）。</summary>
    public required IReadOnlyList<CheckpointPendingWait> PendingWaits { get; init; }

    /// <summary>
    /// Engine 単体の Fork で、Join がまだ成立していない枝の範囲（Join に到着済みの枝を含む）。
    /// </summary>
    /// <remarks>
    /// null または空は、走っている枝が無い（Hosted、または Fork の外）。枝の範囲を保存する前の checkpoint も null になる。
    /// 外側の範囲（<see cref="CheckpointBranchScope.ParentScopeId"/>）は同じ一覧に含まれる。
    /// </remarks>
    public IReadOnlyList<CheckpointBranchScope>? BranchScopes { get; init; }

    /// <summary>
    /// ノード ID → 属する枝の範囲の ID（<see cref="BranchScopes"/> に残る範囲のノードだけ）。
    /// </summary>
    /// <remarks>
    /// 復元した Wait と、完了済みで次の遷移をやり直すノードを、正しい枝の Context で続けるために使う。含まれないノードは実行の Context で続ける。
    /// </remarks>
    public IReadOnlyDictionary<string, string>? NodeBranchScopeIds { get; init; }

    /// <summary>
    /// 受け付け済み（<see cref="ExecutionPhase.Created"/>）の実行の、先頭の State と入力。ノードを作る前は、ここから Run が始める。
    /// </summary>
    /// <remarks>最初のステップを始めた後の Checkpoint では null。受け付け済みの Checkpoint では必須。</remarks>
    public CheckpointStart? Start { get; init; }

    /// <summary>
    /// 合流していない Hosted の Fork。Host へ展開を通知した（またはこれから通知する）が、合流のステップがまだ無いもの。
    /// </summary>
    /// <remarks>
    /// Restore の後の Run は、これを基に展開をもう一度通知する。保存してから子を作るまでの間に止まっても、枝を失わないため。
    /// 遷移も枝の input も評価し直さない。子を作った後にも通知が出るので、Host の展開は何度呼ばれても子を増やさないこと。
    /// </remarks>
    public IReadOnlyList<CheckpointPendingFork>? PendingForks { get; init; }
}

/// <summary>合流していない Hosted の Fork の 1 件。</summary>
/// <remarks>枝へ引き継ぐ親の Context は、同じ Checkpoint の <see cref="ExecutionRuntimeCheckpoint.Context"/> から作る（親は合流まで進まないので、Fork に着いたときと同じ）。</remarks>
public sealed class CheckpointPendingFork
{
    /// <summary>Fork に到達したノードの ID。</summary>
    public required string NodeId { get; init; }

    /// <summary>枝の一覧（定義の順）。</summary>
    public required IReadOnlyList<CheckpointPendingForkBranch> Branches { get; init; }
}

/// <summary>合流していない Hosted の Fork の枝。</summary>
public sealed class CheckpointPendingForkBranch
{
    /// <summary>枝の先頭の State 名。</summary>
    public required string BranchState { get; init; }

    /// <summary>評価済みの枝の input。</summary>
    public JsonElement? Input { get; init; }
}

/// <summary>受け付け済みの実行が、Run で最初に置く State と入力。</summary>
public sealed class CheckpointStart
{
    /// <summary>先頭の State 名。</summary>
    public required string StartState { get; init; }

    /// <summary>先頭の State に渡す元の入力（実行の開始 input、または Fork の枝の評価済みの input）。</summary>
    public JsonElement? Input { get; init; }

    /// <summary>入力が評価済みか。true なら、先頭の State の <c>input</c> 写像を適用しない（Fork の枝の input は親の Context で評価済み）。</summary>
    public bool InputEvaluated { get; init; }
}

/// <summary>
/// Engine 単体の Fork の枝の範囲の断面。
/// </summary>
public sealed class CheckpointBranchScope
{
    /// <summary>範囲の ID（<c>forkNodeId:branchHead</c>）。</summary>
    public required string Id { get; init; }

    /// <summary>Fork に到達したノードの ID（同じ Fork の枝で共通）。</summary>
    public required string ForkNodeId { get; init; }

    /// <summary>枝の先頭の状態名（<c>join.all</c> のキー）。</summary>
    public required string BranchHead { get; init; }

    /// <summary>対になる Join の状態名。</summary>
    public required string JoinState { get; init; }

    /// <summary>外側の枝の範囲の ID。最外の Fork では null。</summary>
    public string? ParentScopeId { get; init; }

    /// <summary>この枝の Context（書いたパスの記録を含む）。</summary>
    public required CheckpointContextData Context { get; init; }

    /// <summary>Join への到着順（0 始まり）。未到着なら null。</summary>
    public int? ArrivalOrder { get; init; }
}

/// <summary>チェックポイント内の Execution Context。</summary>
public sealed class CheckpointContextData
{
    /// <summary>開始 input。</summary>
    public JsonElement? Input { get; init; }

    /// <summary>ワークフロー output。</summary>
    public JsonElement? WorkflowOutput { get; init; }

    /// <summary>vars。</summary>
    public JsonElement? Vars { get; init; }

    /// <summary>states（stateName → { output }）のうち、この実行のグラフにノードが無いもの。</summary>
    /// <remarks>Fork のときに親から引き継いだ値と、Hosted の合流で子から取り込んだ値。それ以外は <see cref="StateNodeIds"/> にある。</remarks>
    public required IReadOnlyDictionary<string, JsonElement?> States { get; init; }

    /// <summary>states のうち、この実行のノードの出力であるもの（stateName → ノード ID）。</summary>
    /// <remarks>
    /// 値は、指したノードの出力（Join のノードでは input。Join の出力は、集めた枝の出力そのもの）。
    /// 同じ State を何度も通ったときは、Context に最後に書いたノードを指す。
    /// </remarks>
    public IReadOnlyDictionary<string, string>? StateNodeIds { get; init; }

    /// <summary>
    /// <c>$.sys.execution.id</c> に見せる論理実行 ID。null のときは実行インスタンス ID。
    /// </summary>
    /// <remarks>Hosted Fork の枝（子 execution）では親の論理実行 ID になる。</remarks>
    public string? SysExecutionId { get; init; }

    /// <summary>
    /// この実行で書いた <c>vars</c> のパス（<c>$.vars</c> 以下のプロパティ名の並び）。祖先のパスがあれば子孫は持たない。
    /// </summary>
    /// <remarks>Hosted Fork の Join で親へ戻す範囲に使う。null は記録の無い checkpoint で、<c>vars</c> の全トップレベルキーを書いたものとして扱う。</remarks>
    public IReadOnlyList<IReadOnlyList<string>>? WrittenVarPaths { get; init; }

    /// <summary>この実行で完了した状態名。</summary>
    /// <remarks>Hosted Fork の Join で親へ戻す範囲に使う。null は記録の無い checkpoint で、全状態を書いたものとして扱う。</remarks>
    public IReadOnlyList<string>? WrittenStates { get; init; }
}

/// <summary>チェックポイント内の実行グラフ。</summary>
public sealed class CheckpointGraphData
{
    /// <summary>ノード一覧。</summary>
    public required IReadOnlyList<CheckpointGraphNode> Nodes { get; init; }

    /// <summary>辺一覧。</summary>
    public required IReadOnlyList<CheckpointGraphEdge> Edges { get; init; }
}

/// <summary>グラフノード断面。</summary>
public sealed class CheckpointGraphNode
{
    /// <summary>ノード ID（復元時に維持）。</summary>
    public required string NodeId { get; init; }

    /// <summary>ノード名。定義上の StateName と同値。</summary>
    public required string NodeName { get; init; }

    /// <summary>ノード種別。</summary>
    public required string NodeType { get; init; }

    /// <summary>開始時刻 UTC。</summary>
    public required DateTime StartedAt { get; init; }

    /// <summary>完了時刻 UTC。</summary>
    public DateTime? CompletedAt { get; init; }

    /// <summary>完了事実。</summary>
    public string? Fact { get; init; }

    /// <summary>出力 JSON。</summary>
    public JsonElement? Output { get; init; }

    /// <summary>入力 JSON。</summary>
    public JsonElement? Input { get; init; }

    /// <summary>
    /// <c>Failed</c> のときの失敗理由。理由の無い Node と、本項目より前の checkpoint では null。
    /// </summary>
    public CheckpointNodeFailure? Failure { get; init; }

    /// <summary>Occurrence（同じ実行の中で、この State に何回目に到達したか。1 始まり）。</summary>
    public int Occurrence { get; init; }

    /// <summary>
    /// 同じ論理的な呼び出しを Action に届けた回数。Action を呼ぶノードは 1 以上で、再発行のたびに 1 増える。完了したノードは最後の値を保つ。Wait のノードは 0。
    /// </summary>
    public int DeliveryCount { get; init; }

    /// <summary>このノードが State の出力として Context に残す値。Join では input（集めた枝の出力）、それ以外では出力。</summary>
    /// <returns>State の出力。</returns>
    internal JsonElement? GetStateOutput() =>
        string.Equals(NodeType, "Join", StringComparison.OrdinalIgnoreCase) ? Input : Output;

    /// <summary>
    /// ノードの状態。完了時刻の有無とノード種別から決まる（保存する値ではない）。
    /// </summary>
    [JsonIgnore]
    public NodeState State
    {
        get
        {
            if (CompletedAt is not null)
            {
                return NodeState.Completed;
            }

            return string.Equals(NodeType, "Wait", StringComparison.OrdinalIgnoreCase)
                ? NodeState.Waiting
                : NodeState.Dispatched;
        }
    }

    /// <summary>ワーカー ID。</summary>
    public string? WorkerId { get; init; }

    /// <summary>単一イベント互換キー。</summary>
    public string? WaitKey { get; init; }

    /// <summary>許可イベント。</summary>
    public IReadOnlyList<string>? AllowedEvents { get; init; }

    /// <summary>Wait.subscribe 購読一覧。</summary>
    public IReadOnlyList<CheckpointWaitSubscription>? Subscriptions { get; init; }

    /// <summary>実行キャンセル由来か。</summary>
    public bool CanceledByExecution { get; init; }

    /// <summary>条件遷移の評価の記録（観測用）。条件遷移の無いノードと、この項目の前に保存した断面では null。</summary>
    /// <remarks>遷移の判断には使わない。Engine から降ろした後や復元の後も、実行グラフに同じ記録を出すために保存する。</remarks>
    public ConditionRoutingDiagnostics? ConditionRouting { get; init; }
}

/// <summary>Node の失敗理由の断面（<see cref="NodeFailure"/> と同じ内容）。</summary>
public sealed class CheckpointNodeFailure
{
    /// <summary>公開コード。</summary>
    public required string Code { get; init; }

    /// <summary>許可した引数。</summary>
    public required IReadOnlyDictionary<string, string> Arguments { get; init; }
}

/// <summary>グラフ辺断面。</summary>
public sealed class CheckpointGraphEdge
{
    /// <summary>始点。</summary>
    public required string From { get; init; }

    /// <summary>終点。</summary>
    public required string To { get; init; }

    /// <summary>辺種別名（<c>Next</c> 等）。</summary>
    public required string Type { get; init; }
}

/// <summary>JoinTracker 断面。</summary>
public sealed class CheckpointJoinData
{
    /// <summary>joinState → sourceState → 観測結果。</summary>
    public required IReadOnlyDictionary<string, IReadOnlyDictionary<string, CheckpointJoinObserved>> JoinStateResults { get; init; }

    /// <summary>joinState → sourceState → nodeId。</summary>
    public required IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> JoinSourceNodeIds { get; init; }

    /// <summary>開始済み Join 状態名。</summary>
    public required IReadOnlyList<string> StartedJoins { get; init; }
}

/// <summary>Join 依存の観測結果。</summary>
public sealed class CheckpointJoinObserved
{
    /// <summary>事実。</summary>
    public required string Fact { get; init; }

    /// <summary>出力 JSON。</summary>
    public JsonElement? Output { get; init; }
}

/// <summary>未完了 Wait の登録情報。</summary>
public sealed class CheckpointPendingWait
{
    /// <summary>Wait ノード ID。</summary>
    public required string NodeId { get; init; }

    /// <summary>ノード名。定義上の StateName と同値。</summary>
    public required string NodeName { get; init; }

    /// <summary>許可イベント。</summary>
    public required IReadOnlyList<string> AllowedEvents { get; init; }

    /// <summary>Wait.subscribe 購読一覧。</summary>
    public IReadOnlyList<CheckpointWaitSubscription>? Subscriptions { get; init; }
}

/// <summary>チェックポイント上の Wait 購読エントリ。</summary>
public sealed class CheckpointWaitSubscription
{
    /// <summary>購読トピック。</summary>
    public required string Topic { get; init; }

    /// <summary>相関キー（未指定は空文字）。</summary>
    public required string Key { get; init; }

    /// <summary>Resume 用内部イベント名。</summary>
    public required string ResumeEventName { get; init; }
}
