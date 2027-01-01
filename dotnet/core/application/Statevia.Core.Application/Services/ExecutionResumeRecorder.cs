using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.FSM;

namespace Statevia.Core.Application.Services;

/// <summary>再開を適用したことの記録（監査イベント <c>EventPublished</c> と配送の適用済み）を、待機を閉じたステップの保存と同じトランザクションに書く。</summary>
/// <remarks>
/// <para>Worker は、Engine に再開を適用する前に内容を所有のセッションに控える（<see cref="ExecutionOwnershipTracker.SetPendingResume"/>）。
/// 待機を閉じた Checkpoint を最初に保存するトランザクションが、ここで記録を書く。保存と記録の片方だけが残ることはない。</para>
/// <para>保存できなければ記録も残らないので、取り直した work item は待機から再開し直す。記録があれば、取り直した work item は再開を適用せず、続きだけを進める。</para>
/// <para>保存がコミットしたか分からずにやり直すことがあるので、書く前に記録の有無を読む。</para>
/// </remarks>
/// <param name="ownership">適用中の再開の控え。</param>
/// <param name="eventDeliveryDedup">適用済みの記録（<c>event_delivery_dedup</c>）。</param>
/// <param name="eventStore">監査イベント（<c>event_store</c>）。</param>
internal sealed class ExecutionResumeRecorder(
    ExecutionOwnershipTracker ownership,
    IEventDeliveryDedupRepository eventDeliveryDedup,
    IEventStoreRepository eventStore)
{
    /// <summary>この再開を適用した記録があるか。</summary>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="resume">確かめる再開。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>待機を閉じたステップが保存済みなら <see langword="true"/>。</returns>
    public async Task<bool> IsAppliedAsync(ICoreUnitOfWork uow, Guid executionId, PendingResume resume, CancellationToken ct) =>
        await eventDeliveryDedup.FindAsync(uow, resume.TenantId, executionId, resume.ApplicationId, ct).ConfigureAwait(false)
            is not null;

    /// <summary>保存する断面が閉じた、適用中の再開をすべて記録する。控えが無いか、まだ閉じていなければ何もしない。</summary>
    /// <remarks>1 つの断面が複数の待機を閉じていることがある（並列分岐の待機を続けて再開したとき）。実行の状態か所有の確かめを済ませた、Checkpoint の保存と同じトランザクションで呼ぶ。</remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="checkpoint">保存する断面。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>書き込みが終わると完了するタスク。</returns>
    public async Task RecordIfClosedAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        ExecutionRuntimeCheckpoint checkpoint,
        CancellationToken ct)
    {
        foreach (var resume in ownership.GetPendingResumes(executionId).Where(resume => resume.IsClosedBy(checkpoint)))
            await RecordAsync(uow, executionId, resume, ct).ConfigureAwait(false);
    }

    private async Task RecordAsync(ICoreUnitOfWork uow, Guid executionId, PendingResume resume, CancellationToken ct)
    {
        if (await IsAppliedAsync(uow, executionId, resume, ct).ConfigureAwait(false))
            return;

        var now = DateTime.UtcNow;
        await eventDeliveryDedup
            .AddAsync(
                uow,
                new EventDeliveryDedupRow
                {
                    TenantId = resume.TenantId,
                    ExecutionId = executionId,
                    ClientEventId = resume.ApplicationId,
                    BatchId = null,
                    Status = EventDeliveryDedupStatuses.Applied,
                    AcceptedAt = now,
                    AppliedAt = now,
                    ErrorCode = null,
                    UpdatedAt = now
                },
                ct)
            .ConfigureAwait(false);
        await eventStore
            .AppendAsync(uow, executionId, EventStoreEventType.EventPublished, resume.PayloadJson, resume.Origin, ct)
            .ConfigureAwait(false);
    }
}

/// <summary>Engine に適用した（またはこれから適用する）再開の控え。</summary>
/// <param name="ApplicationId">適用済みの記録のキー。再開の work item から決まり、取り直しても変わらない。</param>
/// <param name="TenantId">実行のテナント ID。</param>
/// <param name="NodeId">再開する待機のノード ID。</param>
/// <param name="PayloadJson">監査イベントのペイロード。</param>
/// <param name="Origin">監査イベントに残す Actor と相関 ID。</param>
internal sealed record PendingResume(Guid ApplicationId, Guid TenantId, string NodeId, string PayloadJson, AuditOrigin Origin)
{
    private readonly TaskCompletionSource<bool> _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>待機を閉じたステップの保存が決まると完了する。保存したら <see langword="true"/>、いまの所有では保存できなかったら <see langword="false"/>。</summary>
    public Task<bool> Settled => _settled.Task;

    /// <summary>保存できたかを、待っている側へ知らせる。2 度目からは何もしない。</summary>
    /// <param name="isSaved">待機を閉じたステップを保存したか。</param>
    public void Settle(bool isSaved) => _settled.TrySetResult(isSaved);

    /// <summary>断面で、この待機が再開によって閉じているか。</summary>
    /// <remarks>Cancel が先に待機を閉じたときは、再開は適用されていないので <see langword="false"/> になる。</remarks>
    /// <param name="checkpoint">確かめる断面。</param>
    /// <returns>待機のノードが完了（Fact が Completed）していれば <see langword="true"/>。</returns>
    public bool IsClosedBy(ExecutionRuntimeCheckpoint checkpoint) =>
        checkpoint.Graph.Nodes.Any(node =>
            string.Equals(node.NodeId, NodeId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(node.Fact, Fact.Completed, StringComparison.Ordinal));
}
