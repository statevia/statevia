using System.Collections.Concurrent;

namespace Statevia.Core.Application.Services;

/// <summary>
/// プロセス内の実行セッション所有（Worker ID + fencing 世代 + 獲得した時点の保存の連番）を保持する。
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
    /// <param name="executionId">Execution ID。登録済みなら上書きする。</param>
    /// <param name="workerId">所有する Worker の ID。</param>
    /// <param name="ownerGeneration">所有の世代。fencing に使う。</param>
    /// <param name="checkpointSeq">所有を獲得した時点の保存の連番。Engine から作ったグラフの新旧の判定に使う。</param>
    public void Set(Guid executionId, string workerId, long ownerGeneration, long checkpointSeq) =>
        _sessions[executionId] = new OwnedSession(workerId, ownerGeneration, checkpointSeq);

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

    /// <summary>このプロセスが所有を持てば、これから Engine から作るグラフの出どころを返す。持たなければ null。</summary>
    /// <remarks>
    /// Engine からグラフを作る前に控える。作った後に控えると、その間に待機の保存で所有を手放していて、古いグラフを条件なしで書いてしまう。
    /// 連番は獲得した時点の値のままでよい。所有を持つ間は、Checkpoint からの投影（反映済みの連番を進める）が動かないため。
    /// </remarks>
    /// <param name="executionId">Execution ID。</param>
    /// <returns>グラフの出どころ。登録が無ければ <see langword="null"/>。</returns>
    public ExecutionGraphSource? GetGraphSourceOrNull(Guid executionId) =>
        _sessions.TryGetValue(executionId, out var session)
            ? new ExecutionGraphSource(session.OwnerGeneration, session.CheckpointSeq)
            : null;

    /// <summary>所有登録を削除する。</summary>
    /// <param name="executionId">Execution ID。登録が無ければ何もしない。</param>
    public void Clear(Guid executionId) => _sessions.TryRemove(executionId, out _);

    /// <summary>
    /// 所有を持って始めた処理が、このプロセスでまだ同じ所有を持っているかを確かめる。手放していれば例外にする。
    /// </summary>
    /// <remarks>
    /// 遅れた Fork 展開の処理の保存などが、今の処理の所有を手放すことがある。
    /// 気付かずに続けると、終端を記録できないまま実行が止まる。例外にすれば、保存済みの Checkpoint から取り直せる。
    /// </remarks>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="source">処理の入口で控えた値。所有を持たずに始めた経路は null で、何も確かめない。</param>
    /// <exception cref="ExecutionOwnershipLostException">所有を手放していたか、別の世代になっていたとき。</exception>
    public void EnsureSessionStillOwned(Guid executionId, ExecutionGraphSource? source)
    {
        if (source is not null && GetGenerationOrNull(executionId) != source.OwnerGeneration)
            throw ExecutionOwnershipLostException.ForGeneration(executionId, source.OwnerGeneration);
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
        if (!_sessions.TryGetValue(executionId, out var session))
            return true;

        return session.OwnerGeneration == ownerGeneration
            && _sessions.TryRemove(new KeyValuePair<Guid, OwnedSession>(executionId, session));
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
        while (_sessions.TryGetValue(executionId, out var session))
        {
            if (_sessions.TryUpdate(executionId, session with { StepSaveFailed = true }, session))
                return;
        }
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
        _leftoverEngines[executionId] = new LeftoverEngine(ownerGeneration, leftAtUtc);
        if (!TryClear(executionId, ownerGeneration))
            _leftoverEngines.TryRemove(executionId, out _);
    }

    /// <summary>所有を手放した後に残った Engine か。</summary>
    /// <param name="executionId">Execution ID。</param>
    /// <returns>所有の登録が無く、残った Engine の控えがあれば <see langword="true"/>。</returns>
    public bool IsLeftoverEngine(Guid executionId) =>
        !_sessions.ContainsKey(executionId) && _leftoverEngines.ContainsKey(executionId);

    /// <summary>載っている Engine を動かした所有の世代。所有を手放した後に残った Engine なら、手放した世代。</summary>
    /// <remarks>Engine の断面を取る前に控え、Checkpoint を保存するときの条件にする。ほかの所有が入った後に、古い断面を書かないため。</remarks>
    /// <param name="executionId">Execution ID。</param>
    /// <returns>世代。所有の登録も控えも無ければ <see langword="null"/>。</returns>
    public long? GetEngineGenerationOrNull(Guid executionId) =>
        GetGenerationOrNull(executionId)
        ?? (_leftoverEngines.TryGetValue(executionId, out var leftover) ? leftover.OwnerGeneration : null);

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

    private sealed record OwnedSession(string WorkerId, long OwnerGeneration, long CheckpointSeq, string? JoiningForkNodeId = null, bool StepSaveFailed = false);

    private sealed record LeftoverEngine(long OwnerGeneration, DateTime LeftAtUtc);
}
