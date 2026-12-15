using Statevia.Core.Application.Contracts.Persistence;
using Statevia.Core.Engine.Abstractions;

namespace Statevia.Core.Application.Contracts.Services;

/// <summary>Fork 展開における 1 分岐分の写像済み入力。</summary>
/// <param name="BranchState">分岐先頭状態名。</param>
/// <param name="MappedInput">親 Context で評価済みの子 Start input（未定義時は Fork 元 output）。</param>
public sealed record ForkBranchExpansion(
    string BranchState,
    object? MappedInput);

/// <summary>Fork 物理子展開の要求。</summary>
/// <param name="ParentExecutionId">親 execution。</param>
/// <param name="TenantId">テナント。</param>
/// <param name="DefinitionId">定義 ID。</param>
/// <param name="DefinitionVersionId">定義版 ID。</param>
/// <param name="DefinitionVersion">定義版番号（Start 要求用）。</param>
/// <param name="DefinitionDisplayId">Start の definitionId に渡す表示／UUID 文字列。</param>
/// <param name="SecuritySnapshotJson">親から継承する security snapshot JSON。</param>
/// <param name="CompiledDefinition">親と同じコンパイル済み定義（Join 解決用）。</param>
/// <param name="ForkNodeId">
/// 当該並列エピソードの相関キー。親実行グラフ上の Fork 到達 <c>nodeId</c>（循環再到達ごとに別値）。
/// Join の <c>nodeId</c> や定義の状態名ではない。
/// </param>
/// <param name="Branches">分岐先頭と写像済み input。</param>
/// <param name="WorkflowInput">親のワークフロー開始 input。各子 execution の <c>$.input</c> になる。</param>
/// <param name="ParentContext">Fork 到達時点の親の <c>vars</c> / <c>states</c> の写しと論理実行 ID。各子が引き継ぐ。</param>
public sealed record ForkExpansionRequest(
    Guid ParentExecutionId,
    Guid TenantId,
    Guid DefinitionId,
    Guid DefinitionVersionId,
    int DefinitionVersion,
    string DefinitionDisplayId,
    string SecuritySnapshotJson,
    CompiledWorkflowDefinition CompiledDefinition,
    string ForkNodeId,
    IReadOnlyList<ForkBranchExpansion> Branches,
    object? WorkflowInput,
    ForkParentContext ParentContext);

/// <summary>Fork 物理子展開の結果。</summary>
/// <param name="Succeeded">展開が完了したとき true。上限超過で親 Failed にしたとき false。</param>
/// <param name="ChildExecutionIds">作成または再利用した子 execution ID（分岐順）。</param>
/// <param name="JoinState">解決した Join 状態名。</param>
public sealed record ForkExpansionResult(
    bool Succeeded,
    IReadOnlyList<Guid> ChildExecutionIds,
    string JoinState);

/// <summary>親 Join 再評価の結果種別。</summary>
public enum ForkJoinEvaluationKind
{
    /// <summary>未終端子があり、Join を進めない。</summary>
    Waiting,

    /// <summary>全必須子が Completed。候補 input で Join 充足可能。</summary>
    Satisfied,

    /// <summary>必須子のいずれかが Failed / Cancelled。親へ失敗伝播する。</summary>
    Failed
}

/// <summary>
/// Join 充足時に親 Context へ投影する子 1 件分の Context 断片。
/// </summary>
/// <remarks>
/// <para>リスト順が適用順（枝の完了順）。同一の状態名・同一または重なる <c>vars</c> パスは後勝ち。</para>
/// <para>その枝が書いた値だけを持つ。Fork 到達時に親から引き継いだだけの値は含めない。</para>
/// </remarks>
/// <param name="States">枝で完了した State エントリ（nodeName → `{ output: … }`）。</param>
/// <param name="VarWrites">枝で書いた <c>vars</c> のパスと、子終端時点の値。</param>
public sealed record ForkJoinChildContextMerge(
    IReadOnlyDictionary<string, object?> States,
    IReadOnlyList<ContextVarWrite> VarWrites);

/// <summary>親 Join 再評価の結果。</summary>
/// <param name="Kind">評価結果。</param>
/// <param name="JoinState">対象 Join 状態名。</param>
/// <param name="CandidateInputs">
/// <see cref="ForkJoinEvaluationKind.Satisfied"/> のとき、分岐先頭 → 子終端 output の辞書。
/// </param>
/// <param name="ContextMerges">
/// <see cref="ForkJoinEvaluationKind.Satisfied"/> のとき、UpdatedAt 昇順の Context 断片（後勝ち）。
/// </param>
/// <param name="FailureStatus">
/// <see cref="ForkJoinEvaluationKind.Failed"/> のとき、親へ伝播する終端 status
///（<c>Failed</c> または <c>Cancelled</c>）。
/// </param>
public sealed record ForkJoinEvaluation(
    ForkJoinEvaluationKind Kind,
    string JoinState,
    IReadOnlyDictionary<string, object?>? CandidateInputs = null,
    IReadOnlyList<ForkJoinChildContextMerge>? ContextMerges = null,
    string? FailureStatus = null);

/// <summary>
/// 親 ID で届いた Wait イベントを子 execution へ振り向ける配送先。
/// </summary>
/// <param name="ExecutionId">実際に Resume する execution（子）。</param>
/// <param name="NodeId">子上の Wait ノード ID。</param>
/// <param name="EventName">再開イベント名。</param>
public sealed record ForkWaitDeliveryTarget(
    Guid ExecutionId,
    string NodeId,
    string EventName);

/// <summary>
/// Hosted Runtime 向けに Fork を親＋子 execution へ展開する。
/// </summary>
/// <remarks>
/// <para>子行作成・security snapshot 継承・Start enqueue・展開リトライを担う。</para>
/// <para>子終端は Join 再評価へ振り、充足時の親 Context（states / vars）マージ材料を担う。Join 待ち中の親は Unload する。マージは後勝ち。</para>
/// <para>親 Cancel の未終端子カスケードと、分岐 Wait の子 execution への配送も担う。</para>
/// <para>親 graph 読み取り時の論理 Fork/Join 合成と、イベント合成用の子孫列挙も担う。</para>
/// <para>input 写像は Engine 側で行い、本コーディネータは写像済み input を受け取る。</para>
/// </remarks>
public interface IForkChildExecutionCoordinator
{
    /// <summary>
    /// Fork 到達時に子 execution を作成し Start work item を enqueue する。
    /// </summary>
    /// <param name="request">展開要求。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>展開結果。</returns>
    Task<ForkExpansionResult> ExpandForkAsync(ForkExpansionRequest request, CancellationToken ct);

    /// <summary>
    /// 子 execution 終端を <c>execution_branches</c> へ反映し、親へ予約 Resume を enqueue する。
    /// </summary>
    /// <param name="childExecutionId">終端した子 execution。</param>
    /// <param name="status">子の投影 status（Completed / Failed / Cancelled）。</param>
    /// <param name="outputJson">子終端 output の JSON（任意）。</param>
    /// <param name="statesJson">子が完了した <c>states</c> の JSON（任意）。引き継いだだけの状態は含めない。</param>
    /// <param name="varsJson">子が書いた <c>vars</c> のパスと値の JSON 配列（任意）。引き継いだだけの値は含めない。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>分岐行があり信号を処理したとき true。非子のとき false。</returns>
    Task<bool> NotifyChildTerminalAsync(
        Guid childExecutionId,
        string status,
        string? outputJson,
        string? statesJson,
        string? varsJson,
        CancellationToken ct);

    /// <summary>
    /// 子 execution 終端を、呼び出し側のトランザクションの中で <c>execution_branches</c> へ反映し、親へ予約 Resume を enqueue する。
    /// </summary>
    /// <remarks>
    /// <para>子の状態の書き込みと同じトランザクションで親へ知らせたいときに使う（投影の更新を通らずに終端になる子。開始できなかった子、中断した子、内側の Join や Fork の展開に失敗した子、Cancel した子など）。
    /// 状態の書き込みが巻き戻れば通知も巻き戻るので、子だけが終端で親が待ち続ける状態を作らない。</para>
    /// <para>分岐が Running のときだけ状態を書く。すでに終端なら状態は変えずに Resume だけを積む。子でない execution では何もしない。</para>
    /// </remarks>
    /// <param name="uow">参加中のユニットオブワーク。コミットは呼び出し側が行う。</param>
    /// <param name="childExecutionId">終端した子 execution。</param>
    /// <param name="status">子の投影 status（Completed / Failed / Cancelled）。</param>
    /// <param name="outputJson">子終端 output の JSON（任意）。</param>
    /// <param name="statesJson">子が完了した <c>states</c> の JSON（任意）。</param>
    /// <param name="varsJson">子が書いた <c>vars</c> のパスと値の JSON 配列（任意）。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>分岐行があり信号を処理したとき true。非子のとき false。</returns>
    /// <exception cref="ArgumentException"><paramref name="status"/> が終端でないとき。</exception>
    Task<bool> NotifyChildTerminalAsync(
        ICoreUnitOfWork uow,
        Guid childExecutionId,
        string status,
        string? outputJson,
        string? statesJson,
        string? varsJson,
        CancellationToken ct);

    /// <summary>
    /// 親の指定 Fork 到達について <c>execution_branches</c> から Join を再評価する。
    /// </summary>
    /// <param name="parentExecutionId">親 execution。</param>
    /// <param name="forkNodeId">
    /// 当該並列エピソードの相関キー（親グラフ上の Fork 到達 <c>nodeId</c>）。
    /// </param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>評価結果（Waiting / Satisfied / Failed）。</returns>
    Task<ForkJoinEvaluation> EvaluateJoinAsync(
        Guid parentExecutionId,
        string forkNodeId,
        CancellationToken ct);

    /// <summary>
    /// 親に未終端（Running）の物理分岐が残っているかを返す。
    /// </summary>
    /// <remarks>
    /// durable Wait が無くても物理 Join 待ち中は runtime checkpoint を破棄してはならない判定に使う。
    /// </remarks>
    /// <param name="parentExecutionId">親 execution。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>Running の <c>execution_branches</c> が 1 件以上あるとき true。</returns>
    Task<bool> HasPendingPhysicalJoinBranchesAsync(Guid parentExecutionId, CancellationToken ct);

    /// <summary>
    /// 親 Cancel 時に、未終端（Running）の子へ Cancel work item を enqueue する。
    /// </summary>
    /// <remarks>ネスト時は各層の Cancel 処理で再帰的に孫へ伝播する。</remarks>
    /// <param name="parentExecutionId">親（または中間親）execution。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>enqueue が終わると完了するタスク。</returns>
    Task CascadeCancelToRunningChildrenAsync(Guid parentExecutionId, CancellationToken ct);

    /// <summary>
    /// 呼び出し側のトランザクションの中で、未終端（Running）の子へ Cancel work item を enqueue する。
    /// </summary>
    /// <remarks>
    /// 親を Engine に載せずに終端にするとき（プロセスの停止で中断した親を Failed にするなど）に、親の状態の書き込みと同じトランザクションで使う。
    /// Fork を展開した直後、親の checkpoint を保存する前にプロセスが止まると、親は中断として Failed になる一方で子は動き続けるので、ここで止める。
    /// </remarks>
    /// <param name="uow">参加中のユニットオブワーク。コミットは呼び出し側が行う。</param>
    /// <param name="parentExecutionId">親（または中間親）execution。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>enqueue が終わると完了するタスク。</returns>
    Task CascadeCancelToRunningChildrenAsync(ICoreUnitOfWork uow, Guid parentExecutionId, CancellationToken ct);

    /// <summary>
    /// 親 ID へ届いた Wait Resume / PublishEvent を、子の <c>execution_waits</c> へ解決する。
    /// </summary>
    /// <remarks>
    /// <para>要求 execution 自身に一致 Wait があるときは null（呼び出し側が従来どおり処理）。</para>
    /// <para>子にだけ一致が 1 件あるとき配送先を返す。複数一致は例外（422）。</para>
    /// </remarks>
    /// <param name="requestedExecutionId">クライアントが指定した execution。</param>
    /// <param name="nodeId">Resume の nodeId。PublishEvent 互換は null。</param>
    /// <param name="eventName">再開イベント名。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>子への振替先。振替不要または一致なしのとき null。</returns>
    /// <exception cref="ApiValidationException">複数子に一致 Wait があり曖昧なとき（422）。</exception>
    Task<ForkWaitDeliveryTarget?> TryResolveChildWaitDeliveryAsync(
        Guid requestedExecutionId,
        string? nodeId,
        string eventName,
        CancellationToken ct);

    /// <summary>
    /// 親の読み取り用 graph JSON を、直下（再帰）の物理子グラフと合成する（GET 時の論理 graph 合成）。
    /// </summary>
    /// <param name="executionId">対象 execution（親または中間親）。</param>
    /// <param name="baseGraphJson">当該 execution の永続 graph JSON。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>合成後 JSON。子が無ければ <paramref name="baseGraphJson"/>。</returns>
    Task<string> ComposeReadModelGraphJsonAsync(
        Guid executionId,
        string baseGraphJson,
        CancellationToken ct);

    /// <summary>
    /// 直下（再帰）の物理子 execution ID を列挙する（GET 時のイベント合成用）。
    /// </summary>
    /// <param name="parentExecutionId">ルート（または中間親）execution。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>子孫 ID（親自身は含まない）。順序は安定していればよい。</returns>
    Task<IReadOnlyList<Guid>> ListDescendantExecutionIdsAsync(
        Guid parentExecutionId,
        CancellationToken ct);
}

/// <summary>Fork 展開で Join を一意に解決できないとき。</summary>
public sealed class ForkJoinResolutionException : InvalidOperationException
{
    /// <summary>例外を生成する。</summary>
    /// <param name="message">説明。</param>
    public ForkJoinResolutionException(string message)
        : base(message)
    {
    }
}
