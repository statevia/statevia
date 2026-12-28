using Microsoft.Extensions.Logging;
using Statevia.Core.Engine.Abstractions;

namespace Statevia.Core.Application.Services;

/// <summary>所有を手放した後に Engine に残った実行を降ろす。</summary>
/// <remarks>
/// 所有を取り直したときの照合と、Worker の定期の掃除が使う。
/// 降ろす前に、呼び出し側がこのプロセスでの実行の処理枠を取っておく。取らないと、取り直した所有で動いている Engine を降ろしうる。
/// </remarks>
/// <param name="engine">実行を載せている Engine。</param>
/// <param name="ownership">残った Engine の控え。</param>
/// <param name="logger">ロガー。</param>
internal sealed class LeftoverEngineCleaner(
    IExecutionEngine engine,
    ExecutionOwnershipTracker ownership,
    ILogger<LeftoverEngineCleaner> logger)
{
    /// <summary>所有を手放した後に残った Engine を、やり直しのために載せておく上限。</summary>
    /// <remarks>失敗した work item は数秒から数分で取り直される。それより長く残った Engine は、ほかの Worker が引き継いだものとみなして降ろす。</remarks>
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(10);

    /// <summary>上限より長く残っている実行を返す。</summary>
    /// <returns>Execution ID。</returns>
    public IReadOnlyList<Guid> ListExpired() => ownership.ListLeftoverEnginesBefore(DateTime.UtcNow - Retention);

    /// <summary>取った所有で続きに使えない Engine が残っていれば降ろす。</summary>
    /// <remarks>
    /// 続きに使えるのは、この Worker が 1 つ前の世代で動かした Engine だけ。間にほかの所有が入っていれば、保存済みの Checkpoint のほうが新しい。
    /// 控えは消さない。新しい所有を登録した後に、呼び出し側が消す。
    /// 1 つ前の世代なら降ろさない。降ろすと、一時的な失敗のやり直しで、保存していない Action をもう一度動かすことになる。
    /// </remarks>
    /// <param name="executionId">所有を取った実行 ID。</param>
    /// <param name="ownerGeneration">取った所有の世代。</param>
    public void UnloadUnlessContinuous(Guid executionId, long ownerGeneration)
    {
        if (ownership.GetEngineGenerationOrNull(executionId) != ownerGeneration - 1)
            Unload(executionId);
    }

    /// <summary>残った Engine の控えを消して降ろす。</summary>
    /// <param name="executionId">実行 ID。</param>
    public void Discard(Guid executionId)
    {
        if (ownership.TakeLeftoverEngineGeneration(executionId) is not null)
            Unload(executionId);
    }

    private void Unload(Guid executionId)
    {
        var engineId = executionId.ToString();
        if (engine.GetSnapshot(engineId) is null)
            return;

        engine.AbortAndUnload(engineId);
        logger.UnloadedStaleEngine(executionId);
    }
}
