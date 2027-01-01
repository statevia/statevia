using Statevia.Core.Engine.Abstractions;
using System.Text.Json.Serialization;

namespace Statevia.Core.Engine.ExecutionGraphs;

/// <summary>実行グラフ上の Wait 購読スナップショット。</summary>
public sealed class WaitSubscriptionSnapshot
{
    /// <summary>購読トピック。</summary>
    public required string Topic { get; init; }

    /// <summary>相関キー（未指定は空文字）。</summary>
    public required string Key { get; init; }

    /// <summary>Resume 用内部イベント名。</summary>
    public required string ResumeEventName { get; init; }
}

/// <summary>
/// 実行グラフのノード。1 回の状態実行を表します。
/// デバッグ・可視化用であり、実行には影響しません。
/// </summary>
public sealed class ExecutionNode
{
    /// <summary>ノード一意識別子。</summary>
    public required string NodeId { get; init; }
    /// <summary>ノード名。定義上の StateName と同値。</summary>
    public required string NodeName { get; init; }
    /// <summary>ノード種別（Start/Task/Fork/Join/Wait/End）。</summary>
    public string NodeType { get; set; } = "Task";
    /// <summary>開始日時。</summary>
    public required DateTime StartedAt { get; init; }
    /// <summary>完了日時。未完了なら null。</summary>
    public DateTime? CompletedAt { get; set; }
    /// <summary>完了時の事実（Completed / Failed / Cancelled / Joined など）。</summary>
    public string? Fact { get; set; }
    /// <summary>状態の出力。Join で参照可能。</summary>
    public object? Output { get; set; }

    /// <summary>
    /// <see cref="Fact"/> が <c>Failed</c> のときの失敗理由（公開コードと許可引数）。それ以外と、理由の無い過去の Node では null。
    /// </summary>
    /// <remarks>例外の本文は持たない。null のときはグラフ JSON に出さない。</remarks>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NodeFailure? Failure { get; set; }
    /// <summary>状態の入力（状態実行時に渡された値）。</summary>
    public object? Input { get; set; }
    /// <summary>同じ実行の中で、この State に何回目に到達したか（1 始まり）。再発行では増えない。</summary>
    public int Occurrence { get; set; } = 1;

    /// <summary>
    /// 同じ論理的な呼び出しを Action に届けた回数。発行済み（Action を呼ぶ）ノードは 1 から数え、Wait と未発行のノードは 0。
    /// </summary>
    public int DeliveryCount { get; set; }
    /// <summary>ワーカー識別子。現時点では実行ノード ID を格納する。</summary>
    public string? WorkerId { get; set; }
    /// <summary>
    /// 単一イベント Wait の互換キー（<see cref="AllowedEvents"/> が 1 件のときそのイベント名。複数時は null）。
    /// </summary>
    public string? WaitKey { get; set; }

    /// <summary>
    /// Wait ノードが受付可能なイベント名一覧（WaitEventRouteTable のキー）。非 Wait では null。
    /// </summary>
    public IReadOnlyList<string>? AllowedEvents { get; set; }

    /// <summary>Wait.subscribe の投影（Subscribe モード。Signal では null または空）。</summary>
    public IReadOnlyList<WaitSubscriptionSnapshot>? Subscriptions { get; set; }

    /// <summary>実行全体によりキャンセルされたかどうか。</summary>
    public bool CanceledByExecution { get; set; }

    /// <summary>
    /// 事実遷移が output 条件（<c>cases</c> / <c>default</c>）で解決されたときの診断。FSM のみのときは null。
    /// </summary>
    public ConditionRoutingDiagnostics? ConditionRouting { get; set; }
}
