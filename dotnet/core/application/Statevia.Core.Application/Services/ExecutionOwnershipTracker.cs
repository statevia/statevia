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

    private sealed record OwnedSession(string WorkerId, long OwnerGeneration, long CheckpointSeq);
}
