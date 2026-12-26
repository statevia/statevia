using Statevia.Core.Engine.Abstractions;

namespace Statevia.Core.Application.Services;

/// <summary>
/// <see cref="IExecutionEngine"/> を Host の都合で手放すための拡張。
/// </summary>
internal static class ExecutionEngineExtensions
{
    /// <summary>
    /// 実行を打ち切ってから、Engine から外す。所有を失った・失敗した・無進捗で降ろすなど、休止でも終端でもない実行を手放すときに使う。
    /// </summary>
    /// <remarks>
    /// <see cref="IExecutionEngine.Unload"/> は、休止か打ち切りか終端の実行しか外さない。打ち切りは実行を終端にせず、Checkpoint は最後に保存した値のまま残る。
    /// 休止か終端の実行に呼んでも害はない（Checkpoint は変わらない）。
    /// </remarks>
    /// <param name="engine">実行エンジン。</param>
    /// <param name="executionId">Engine 内の実行 ID。</param>
    /// <returns>外せたとき true。載っていなければ false。</returns>
    public static bool AbortAndUnload(this IExecutionEngine engine, string executionId)
    {
        ArgumentNullException.ThrowIfNull(engine);
        engine.Abort(executionId);
        return engine.Unload(executionId);
    }
}
