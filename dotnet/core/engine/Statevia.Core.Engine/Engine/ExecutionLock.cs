using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Statevia.Core.Engine.Engine;

/// <summary>
/// 1 つの実行が持つ排他。実行の記録（グラフ・Join・Context・枝の範囲・状態の集合）を触る処理は、すべてこの排他の中で行う。
/// </summary>
/// <remarks>
/// <para>
/// Fact の記録から遷移までを 1 つの排他に入れるため、実行ごとに別々だった排他（<see cref="ExecutionInstance"/>・<see cref="ExecutionGraphs.ExecutionGraph"/>・
/// <see cref="Join.JoinTracker"/>・<see cref="WorkflowExecutionContext"/>・<see cref="InProcessForkEpisode"/>）を 1 つにまとめる。
/// 入れ子で入ってもよい（<see cref="Monitor"/> は再入できる）。
/// </para>
/// <para>
/// 排他の中で <c>await</c>・Action の呼び出し・Host への通知をしない。<see cref="Enter"/> は <c>using</c> と組み合わせて使い、
/// 非同期のメソッドの中で同じ排他を持ったまま <c>await</c> する形を、C# のコンパイラでは止められないので、レビューで拒否する。
/// </para>
/// <para>
/// 待たされたときだけ、待ち時間を計測する（待たなかったときは何も記録しない）。計測値は <see cref="Meter"/> 名
/// <c>Statevia.Core.Engine</c> の <c>statevia.engine.execution_lock.contended</c>（待たされた回数）と
/// <c>statevia.engine.execution_lock.wait</c>（待ち時間、ミリ秒）に出る。
/// </para>
/// </remarks>
internal sealed class ExecutionLock
{
    private static readonly Meter EngineMeter = new("Statevia.Core.Engine");

    private static readonly Counter<long> ContendedCounter =
        EngineMeter.CreateCounter<long>(
            "statevia.engine.execution_lock.contended",
            description: "実行ごとの排他で、他の処理に待たされた回数。");

    private static readonly Histogram<double> WaitHistogram =
        EngineMeter.CreateHistogram<double>(
            "statevia.engine.execution_lock.wait",
            unit: "ms",
            description: "実行ごとの排他で、待たされた時間。");

    private readonly object _gate = new();

    /// <summary>排他に入る。戻り値を <c>using</c> で破棄すると出る。</summary>
    /// <returns>排他から出るための値。</returns>
    public Releaser Enter()
    {
        if (!Monitor.TryEnter(_gate))
        {
            var started = Stopwatch.GetTimestamp();
            Monitor.Enter(_gate);
            ContendedCounter.Add(1);
            WaitHistogram.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }

        return new Releaser(_gate);
    }

    /// <summary>排他から出るための値。</summary>
    internal readonly struct Releaser(object gate) : IDisposable
    {
        /// <summary>排他から出る。</summary>
        public void Dispose() => Monitor.Exit(gate);
    }
}
