using System.Collections.Concurrent;
using System.Collections.Immutable;
using Statevia.Core.Engine.Abstractions;

namespace Statevia.Core.Application.Services;

/// <summary>
/// プロセス内の実行セッション所有（Worker ID + fencing 世代）を保持する。
/// </summary>
/// <remarks>
/// Worker が claim 後に登録し、ステップ checkpoint / heartbeat が世代一致更新に使う。
/// </remarks>
public sealed class ExecutionOwnershipTracker
{
    private readonly ConcurrentDictionary<Guid, OwnedSession> _sessions = new();

    /// <summary>セッションが終わった後も Engine に載ったままの実行と、最後に動かした所有の世代。</summary>
    private readonly ConcurrentDictionary<Guid, LeftoverEngine> _leftoverEngines = new();

    /// <summary>所有セッションを登録する。</summary>
    /// <remarks>前の所有が残した Engine を続けて使うときは復元し直さないので、復元した時点の進み具合の控えを引き継ぐ。</remarks>
    /// <param name="executionId">Execution ID。登録済みなら上書きする。</param>
    /// <param name="workerId">所有する Worker の ID。</param>
    /// <param name="ownerGeneration">所有の世代。fencing に使う。</param>
    /// <param name="tenant">実行のテナントの文脈。省略すると、ステップごとの保存がテナントを引き直す。</param>
    public void Set(
        Guid executionId,
        string workerId,
        long ownerGeneration,
        TenantContextState? tenant = null)
    {
        RemoveSession(executionId);
        _sessions[executionId] = new OwnedSession(workerId, ownerGeneration)
        {
            Tenant = tenant,
            RestoredCompletedNodeCount = _leftoverEngines.TryGetValue(executionId, out var leftover)
                ? leftover.RestoredCompletedNodeCount
                : null
        };
    }

    /// <summary>所有している実行のテナントの文脈。ステップを保存するたびにテナントを引かないために使う。</summary>
    /// <param name="executionId">Execution ID。</param>
    /// <returns>所有の獲得のときに控えた文脈。所有していないか、控えていなければ <see langword="null"/>。</returns>
    public TenantContextState? GetTenantOrNull(Guid executionId) =>
        _sessions.TryGetValue(executionId, out var session) ? session.Tenant : null;

    /// <summary>いまの所有で最後に保存したステップの控え。</summary>
    /// <remarks>控えの読み書きは、<see cref="ExecutionCheckpointService.EnterSaveGateAsync"/> の中で行う。</remarks>
    /// <param name="executionId">Execution ID。</param>
    /// <returns>控え。まだ保存していないか、何が保存されているか分からなくなっていれば <see langword="null"/>。</returns>
    internal SavedStep? GetSavedStepOrNull(Guid executionId) =>
        _sessions.TryGetValue(executionId, out var session) ? session.SavedStep : null;

    /// <summary>いまの所有で保存したステップを控える。別の世代の所有になっていれば何もしない。</summary>
    /// <param name="executionId">Execution ID。</param>
    /// <param name="ownerGeneration">保存に使った所有の世代。</param>
    /// <param name="savedStep">コミットした断面の控え。分からなくなったら <see langword="null"/>（次の保存で待機も書く）。</param>
    internal void SetSavedStep(Guid executionId, long ownerGeneration, SavedStep? savedStep)
    {
        TryUpdateSession(
            executionId,
            session => session.OwnerGeneration == ownerGeneration,
            session => session with { SavedStep = savedStep });
    }

    /// <summary>これから Engine に適用する再開を、いまの所有に控える。</summary>
    /// <remarks>
    /// 複数の待機を続けて再開できるように、再開ごとに控える。控えは所有と一緒に消える。待機を閉じたステップを保存したら
    /// <see cref="SettleSavedResumes"/> で、適用できなかったら <see cref="RemovePendingResume"/> で消す。
    /// 控えてから適用するまでの間に保存が入ると、適用していない再開を記録しうるので、
    /// <see cref="ExecutionCheckpointService.EnterSaveGateAsync"/> の中で、適用と続けて呼ぶ。
    /// </remarks>
    /// <param name="executionId">Execution ID。</param>
    /// <param name="resume">再開の内容。</param>
    /// <returns>控えたら <see langword="true"/>。所有を持っていなければ <see langword="false"/>（適用しても保存できないので、適用しないこと）。</returns>
    internal bool SetPendingResume(Guid executionId, PendingResume resume) =>
        TryUpdateSession(executionId, _ => true, session => session with
        {
            PendingResumes = session.PendingResumes.SetItem(resume.ApplicationId, resume)
        });

    /// <summary>まだ保存していない、適用中の再開。</summary>
    /// <param name="executionId">Execution ID。</param>
    /// <returns>控え。無ければ空。</returns>
    internal IReadOnlyCollection<PendingResume> GetPendingResumes(Guid executionId) =>
        _sessions.TryGetValue(executionId, out var session) ? [.. session.PendingResumes.Values] : [];

    /// <summary>適用中の再開のうち、指定した work item のもの。</summary>
    /// <param name="executionId">Execution ID。</param>
    /// <param name="applicationId">再開の適用済みの記録のキー。</param>
    /// <returns>控え。無ければ <see langword="null"/>。</returns>
    internal PendingResume? GetPendingResumeOrNull(Guid executionId, Guid applicationId) =>
        _sessions.TryGetValue(executionId, out var session) ? session.PendingResumes.GetValueOrDefault(applicationId) : null;

    /// <summary>Engine が受け付けなかった再開の控えを消す。</summary>
    /// <param name="executionId">Execution ID。</param>
    /// <param name="resume">適用できなかった再開。</param>
    internal void RemovePendingResume(Guid executionId, PendingResume resume)
    {
        TryUpdateSession(
            executionId,
            session => session.PendingResumes.ContainsKey(resume.ApplicationId),
            session => session with { PendingResumes = session.PendingResumes.Remove(resume.ApplicationId) });
        resume.Settle(isSaved: false);
    }

    /// <summary>保存した断面が閉じた再開の控えを消し、待っている側へ保存できたことを知らせる。まだ閉じていない再開は残す。</summary>
    /// <param name="executionId">Execution ID。</param>
    /// <param name="savedCheckpoint">コミットした断面。</param>
    internal void SettleSavedResumes(Guid executionId, ExecutionRuntimeCheckpoint savedCheckpoint)
    {
        foreach (var resume in GetPendingResumes(executionId).Where(resume => resume.IsClosedBy(savedCheckpoint)))
        {
            TryUpdateSession(
                executionId,
                session => session.PendingResumes.ContainsKey(resume.ApplicationId),
                session => session with { PendingResumes = session.PendingResumes.Remove(resume.ApplicationId) });
            resume.Settle(isSaved: true);
        }
    }

    /// <summary>登録済み所有を取得する。</summary>
    /// <param name="executionId">Execution ID。</param>
    /// <returns>登録があれば <see langword="true"/>。</returns>
    /// <param name="workerId">所有する Worker の ID。登録が無ければ空文字。</param>
    /// <param name="ownerGeneration">所有の世代。登録が無ければ 0。</param>
    public bool TryGet(Guid executionId, out string workerId, out long ownerGeneration)
    {
        if (_sessions.TryGetValue(executionId, out var session))
        {
            workerId = session.WorkerId;
            ownerGeneration = session.OwnerGeneration;
            return true;
        }

        workerId = string.Empty;
        ownerGeneration = 0;
        return false;
    }

    /// <summary>このプロセスが所有を持てば、その世代を返す。持たなければ null。</summary>
    /// <remarks>終端の前の確かめに渡す世代を、処理の入口で控えるときに使う。</remarks>
    /// <param name="executionId">Execution ID。</param>
    /// <returns>所有の世代。登録が無ければ <see langword="null"/>。</returns>
    public long? GetGenerationOrNull(Guid executionId) =>
        TryGet(executionId, out _, out var ownerGeneration) ? ownerGeneration : null;

    /// <summary>所有登録を削除する。</summary>
    /// <param name="executionId">Execution ID。登録が無ければ何もしない。</param>
    public void Clear(Guid executionId) => RemoveSession(executionId);

    /// <summary>
    /// 所有を持って始めた処理が、このプロセスでまだ同じ所有を持っているかを確かめる。手放していれば例外にする。
    /// </summary>
    /// <remarks>
    /// 遅れた Fork 展開の処理の保存などが、今の処理の所有を手放すことがある。
    /// 気付かずに続けると、終端を記録できないまま実行が止まる。例外にすれば、保存済みの Checkpoint から取り直せる。
    /// </remarks>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ownerGeneration">処理の入口で控えた所有の世代。所有を持たずに始めた経路は null で、何も確かめない。</param>
    /// <exception cref="ExecutionOwnershipLostException">所有を手放していたか、別の世代になっていたとき。</exception>
    public void EnsureSessionStillOwned(Guid executionId, long? ownerGeneration)
    {
        if (ownerGeneration is { } expected && GetGenerationOrNull(executionId) != expected)
            throw ExecutionOwnershipLostException.ForGeneration(executionId, expected);
    }

    /// <summary>控えた世代の所有だけを消す。</summary>
    /// <remarks>
    /// DB の所有を手放してからここで消すまでの間に、同じ Worker の別の work item が所有を取り直すことがある。
    /// 世代を見ずに消すと、その所有まで消え、以後の処理が所有なしの経路に入って Checkpoint を失う。
    /// </remarks>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ownerGeneration">手放した所有の世代。</param>
    /// <returns>別の世代の所有が残っていれば <see langword="false"/>。消したか、もともと無ければ <see langword="true"/>。</returns>
    public bool TryClear(Guid executionId, long ownerGeneration)
    {
        // 再開の控えなどの更新と重なったら、新しい値で世代から確かめ直す。
        while (_sessions.TryGetValue(executionId, out var session))
        {
            if (session.OwnerGeneration != ownerGeneration)
                return false;

            if (_sessions.TryRemove(new KeyValuePair<Guid, OwnedSession>(executionId, session)))
            {
                session.SettleUnsavedResumes();
                return true;
            }
        }

        return true;
    }

    /// <summary>いまの所有で、この Fork の合流を処理していることを控える。</summary>
    /// <remarks>
    /// Fork 展開の処理は遅れることがある。その待機の保存が、合流を処理している所有を手放さないようにする。
    /// 控えは所有と一緒に消える。所有が無ければ何もしない。
    /// </remarks>
    /// <param name="executionId">親の Execution ID。</param>
    /// <param name="forkNodeId">合流を処理する Fork の元ノードの ID。</param>
    public void MarkJoining(Guid executionId, string forkNodeId)
    {
        if (_sessions.TryGetValue(executionId, out var session))
            _sessions.TryUpdate(executionId, session with { JoiningForkNodeId = forkNodeId }, session);
    }

    /// <summary>いまの所有が、この Fork の合流を処理しているか。</summary>
    /// <param name="executionId">親の Execution ID。</param>
    /// <param name="forkNodeId">Fork の元ノードの ID。</param>
    /// <returns><see cref="MarkJoining"/> で控えた Fork と同じなら <see langword="true"/>。</returns>
    public bool IsJoining(Guid executionId, string forkNodeId) =>
        _sessions.TryGetValue(executionId, out var session)
        && string.Equals(session.JoiningForkNodeId, forkNodeId, StringComparison.Ordinal);

    /// <summary>
    /// いまの所有で、ステップを保存できずに Engine を打ち切ったことを記録する。
    /// </summary>
    /// <remarks>
    /// Engine を降ろす前に呼ぶ。後に呼ぶと、降りたのを見た Worker が、保存できたものとして work item を終えてしまう。
    /// 記録は所有と一緒に消える。所有が無ければ何もしない。
    /// </remarks>
    /// <param name="executionId">Execution ID。</param>
    public void MarkStepSaveFailed(Guid executionId)
    {
        TryUpdateSession(executionId, _ => true, session => session with { StepSaveFailed = true });
        if (_sessions.TryGetValue(executionId, out var failed))
            failed.SettleUnsavedResumes();
    }

    /// <summary>いまの所有で、ステップを保存できずに Engine を打ち切ったか。</summary>
    /// <param name="executionId">Execution ID。</param>
    /// <returns><see cref="MarkStepSaveFailed"/> で記録した所有が残っていれば <see langword="true"/>。</returns>
    public bool HasStepSaveFailure(Guid executionId) =>
        _sessions.TryGetValue(executionId, out var session) && session.StepSaveFailed;

    /// <summary>Engine を載せたまま所有の登録を消し、その Engine を最後に動かした世代を控える。</summary>
    /// <remarks>
    /// 控えは、登録を消す前に書く。後に書くと、その間に始まった保存が、どの世代の Engine の断面か分からなくなる。
    /// 控えが消えるのは、次に所有を取ったとき、放棄したとき、長く残って掃除されたとき（<see cref="LeftoverEngineCleaner"/>）。
    /// </remarks>
    /// <param name="executionId">Execution ID。</param>
    /// <param name="ownerGeneration">手放した所有の世代。</param>
    /// <param name="leftAtUtc">手放した時刻（UTC）。</param>
    public void ClearLeavingEngine(Guid executionId, long ownerGeneration, DateTime leftAtUtc)
    {
        _leftoverEngines[executionId] = new LeftoverEngine(
            ownerGeneration,
            leftAtUtc,
            _sessions.TryGetValue(executionId, out var session) ? session.RestoredCompletedNodeCount : null);
        if (!TryClear(executionId, ownerGeneration))
            _leftoverEngines.TryRemove(executionId, out _);
    }

    /// <summary>載っている Engine を動かした所有の世代。所有を手放した後に残った Engine なら、手放した世代。</summary>
    /// <remarks>Engine の断面を取る前に控え、Checkpoint を保存するときの条件にする。ほかの所有が入った後に、古い断面を書かないため。</remarks>
    /// <param name="executionId">Execution ID。</param>
    /// <returns>世代。所有の登録も控えも無ければ <see langword="null"/>。</returns>
    public long? GetEngineGenerationOrNull(Guid executionId) =>
        GetGenerationOrNull(executionId)
        ?? (_leftoverEngines.TryGetValue(executionId, out var leftover) ? leftover.OwnerGeneration : null);

    /// <summary>載っている Engine を動かした所有の世代。どの所有の Engine か分からなければ例外にする。</summary>
    /// <remarks>実行の記録を書くのは、所有の世代が分かっている断面だけ。分からない断面を書くと、ほかの Worker の記録を上書きしうる。</remarks>
    /// <param name="executionId">Execution ID。</param>
    /// <returns>所有の世代。</returns>
    /// <exception cref="ExecutionOwnershipLostException">所有の登録も、残った Engine の控えも無いとき。</exception>
    public long RequireEngineGeneration(Guid executionId) =>
        GetEngineGenerationOrNull(executionId)
        ?? throw ExecutionOwnershipLostException.NotHeld(executionId);

    /// <summary>復元した Checkpoint の、完了済みのノードの数を控える。</summary>
    /// <param name="executionId">Execution ID。</param>
    /// <param name="completedNodeCount">復元した時点で完了していたノードの数。</param>
    internal void SetRestoredProgress(Guid executionId, int completedNodeCount)
    {
        TryUpdateSession(executionId, _ => true, session => session with { RestoredCompletedNodeCount = completedNodeCount });
    }

    /// <summary>いまの所有で復元した後に、新しく完了したノードを含む断面か。</summary>
    /// <remarks>再発行だけのステップでは進んだことにしない。呼ぶたびに Worker を落とす Action を、いつまでも繰り返さないため。</remarks>
    /// <param name="executionId">Execution ID。</param>
    /// <param name="checkpoint">これから保存する断面。</param>
    /// <returns>復元した時点より完了済みのノードが多ければ <see langword="true"/>。いまの所有で復元していなければ <see langword="false"/>。</returns>
    internal bool HasProgressedSinceRestore(Guid executionId, ExecutionRuntimeCheckpoint checkpoint) =>
        _sessions.TryGetValue(executionId, out var session)
        && session.RestoredCompletedNodeCount is { } restored
        && CountCompletedNodes(checkpoint) > restored;

    /// <summary>断面の中の、完了済みのノードを数える。</summary>
    /// <param name="checkpoint">断面。</param>
    /// <returns>完了済みのノードの数。</returns>
    internal static int CountCompletedNodes(ExecutionRuntimeCheckpoint checkpoint) =>
        checkpoint.Graph.Nodes.Count(node => node.CompletedAt is not null);

    /// <summary>残った Engine の控えを取り出して消す。</summary>
    /// <param name="executionId">Execution ID。</param>
    /// <returns>最後に動かした所有の世代。控えが無ければ <see langword="null"/>。</returns>
    public long? TakeLeftoverEngineGeneration(Guid executionId) =>
        _leftoverEngines.TryRemove(executionId, out var leftover) ? leftover.OwnerGeneration : null;

    /// <summary>指定の時刻より前に所有を手放し、Engine が残った実行を返す。控えは消さない。</summary>
    /// <param name="cutoffUtc">この時刻より前のものを返す。</param>
    /// <returns>Execution ID。</returns>
    public IReadOnlyList<Guid> ListLeftoverEnginesBefore(DateTime cutoffUtc) =>
        [.. _leftoverEngines.Where(pair => pair.Value.LeftAtUtc < cutoffUtc).Select(pair => pair.Key)];

    // 保存していない再開を待っている側には、保存できなかったと知らせる。
    private void RemoveSession(Guid executionId)
    {
        if (_sessions.TryRemove(executionId, out var session))
            session.SettleUnsavedResumes();
    }

    // ほかの更新と重なったら、新しい値で条件から確かめ直す。
    private bool TryUpdateSession(
        Guid executionId,
        Func<OwnedSession, bool> isTarget,
        Func<OwnedSession, OwnedSession> change)
    {
        while (_sessions.TryGetValue(executionId, out var session) && isTarget(session))
        {
            if (_sessions.TryUpdate(executionId, change(session), session))
                return true;
        }

        return false;
    }

    private sealed record OwnedSession(string WorkerId, long OwnerGeneration, string? JoiningForkNodeId = null, bool StepSaveFailed = false)
    {
        /// <summary>実行のテナントの文脈。</summary>
        public TenantContextState? Tenant { get; init; }

        /// <summary>この所有で最後に保存したステップ。分からなければ null。</summary>
        public SavedStep? SavedStep { get; init; }

        /// <summary>この所有で復元した Checkpoint の、完了済みのノードの数。復元していなければ null。</summary>
        public int? RestoredCompletedNodeCount { get; init; }

        /// <summary>適用中で、まだ保存していない再開。キーは適用済みの記録のキー。</summary>
        public ImmutableDictionary<Guid, PendingResume> PendingResumes { get; init; } = ImmutableDictionary<Guid, PendingResume>.Empty;

        /// <summary>残っている再開を待っている側へ、この所有では保存できなかったと知らせる。</summary>
        public void SettleUnsavedResumes()
        {
            foreach (var resume in PendingResumes.Values)
                resume.Settle(isSaved: false);
        }
    }

    private sealed record LeftoverEngine(long OwnerGeneration, DateTime LeftAtUtc, int? RestoredCompletedNodeCount);
}

/// <summary>最後に保存したステップの控え。同じステップの保存し直しと、変わっていない待機の書き込みを省くために使う。</summary>
/// <remarks>待機の中身（許可イベントと購読）は、ノードを置いたときに決まって変わらないので、ノード ID の組だけを持つ。</remarks>
/// <param name="CheckpointSeq">保存した断面の連番。</param>
/// <param name="WaitNodeIds">保存した待機のノード ID。</param>
internal sealed record SavedStep(long CheckpointSeq, IReadOnlySet<string> WaitNodeIds)
{
    /// <summary>断面から控えを作る。</summary>
    /// <param name="checkpoint">保存した断面。</param>
    /// <returns>控え。</returns>
    public static SavedStep From(ExecutionRuntimeCheckpoint checkpoint) =>
        new(checkpoint.CheckpointSeq, checkpoint.PendingWaits.Select(wait => wait.NodeId).ToHashSet(StringComparer.Ordinal));
}
