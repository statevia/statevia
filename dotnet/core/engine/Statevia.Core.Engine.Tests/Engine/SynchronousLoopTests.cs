using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Definition;
using Statevia.Core.Engine.Execution;
using Xunit;

namespace Statevia.Core.Engine.Tests.Engine;

/// <summary>同期で完了する Action だけで循環する定義が、スタックを積み増さずに進み、途中で止められることを確かめる。</summary>
/// <remarks>スタックがあふれると、テストの失敗ではなくテストのプロセスごと落ちる。</remarks>
public sealed class SynchronousLoopTests
{
    private const int LoopCount = 10_000;

    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);

    /// <summary>同期で完了する Checkpoint の渡し先でも、1 万回の循環が最後まで進み、保存は連番の順になる。</summary>
    [Fact]
    public async Task Run_TenThousandSynchronousLoops_Completes()
    {
        // Arrange
        var calls = 0;
        var savedSeqs = new List<long>();
        var definition = CreateLoop(() => Interlocked.Increment(ref calls) <= LoopCount);
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 1);
        engine.SetCheckpointSink(new SynchronousSink(checkpoint => savedSeqs.Add(checkpoint.CheckpointSeq)));

        // Act
        var id = engine.Start(definition);
        await WaitUntilAsync(() => engine.GetSnapshot(id)!.IsCompleted);
        await ParkAsync(engine, id);

        // Assert
        Assert.Equal(LoopCount + 1, calls);
        Assert.False(engine.GetSnapshot(id)!.IsFailed);

        // 開始で 1、循環ごとに 1、抜けるときの Work と Done で 2。
        Assert.Equal(Enumerable.Range(1, LoopCount + 3).Select(seq => (long)seq), savedSeqs);
    }

    /// <summary>終わらない循環でも Start は呼び出し元へ戻り、Cancel で取り消しの終端になって、以後 Action を呼ばない。</summary>
    [Fact]
    public async Task CancelAsync_DuringEndlessSynchronousLoop_Stops()
    {
        // Arrange
        var calls = 0;
        var definition = CreateLoop(() => Interlocked.Increment(ref calls) > 0);
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 1);
        var id = engine.Start(definition);
        await WaitUntilAsync(() => Volatile.Read(ref calls) >= 100);

        // Act
        await engine.CancelAsync(id);
        await WaitUntilAsync(() => engine.ExportCheckpoint(id)!.Graph.Nodes.All(node => node.State is not NodeState.Dispatched));

        // Assert
        var callsAfterStop = Volatile.Read(ref calls);
        var final = engine.ExportCheckpoint(id)!;
        Assert.True(final.IsCancelled);
        Assert.False(final.IsFailed);
        Assert.False(final.IsCompleted);
        await Task.Delay(50);
        Assert.Equal(callsAfterStop, Volatile.Read(ref calls));
    }

    /// <summary>終わらない循環を Abort すると、次の Action を呼ばずに止まり、Unload しても失敗として扱わない。</summary>
    [Fact]
    public async Task Abort_DuringEndlessSynchronousLoop_StopsWithoutFailure()
    {
        // Arrange
        var calls = 0;
        var definition = CreateLoop(() => Interlocked.Increment(ref calls) > 0);
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 1);
        var id = engine.Start(definition);
        await WaitUntilAsync(() => Volatile.Read(ref calls) >= 100);

        // Act
        engine.Abort(id);
        await ParkAsync(engine, id);

        // Assert
        var callsAfterStop = Volatile.Read(ref calls);
        var final = engine.ExportCheckpoint(id)!;
        Assert.False(final.IsTerminal);
        Assert.Single(final.Graph.Nodes, node => node.State is NodeState.Dispatched);
        Assert.True(engine.Unload(id));
        await Task.Delay(50);
        Assert.Equal(callsAfterStop, Volatile.Read(ref calls));
    }

    /// <summary>
    /// <c>Work</c> が自分自身へ戻る定義を作る。<paramref name="shouldContinue"/> が false を返すと、<c>Failed</c> の遷移で <c>Done</c> へ抜ける。
    /// </summary>
    /// <remarks>
    /// Checkpoint はステップごとに全ノードを書き出し、総量がステップ数の 2 乗で増える。1 回の循環を 1 ステップにして、1 万回を流せる長さに抑える
    /// （定義の検証は自分自身への遷移を受け付けないので、コンパイル済みの形で作る）。
    /// </remarks>
    private static CompiledWorkflowDefinition CreateLoop(Func<bool> shouldContinue) => new()
    {
        Name = "SynchronousLoop",
        Transitions = new Dictionary<string, IReadOnlyDictionary<string, TransitionTarget>>
        {
            ["Work"] = new Dictionary<string, TransitionTarget>
            {
                ["Completed"] = new TransitionTarget { Next = "Work" },
                ["Failed"] = new TransitionTarget { Next = "Done" }
            },
            ["Done"] = new Dictionary<string, TransitionTarget> { ["Completed"] = new TransitionTarget { End = true } }
        },
        ForkTable = new Dictionary<string, IReadOnlyList<string>>(),
        JoinTable = new Dictionary<string, IReadOnlyList<string>>(),
        WaitEventRouteTable = new Dictionary<string, IReadOnlyDictionary<string, WaitEventRouteDefinition>>(StringComparer.OrdinalIgnoreCase),
        InitialState = "Work",
        StateExecutorFactory = new DictionaryStateExecutorFactory(new Dictionary<string, IStateExecutor>
        {
            ["Work"] = new DefaultStateExecutor((_, _, _) => shouldContinue()
                ? Task.FromResult<object?>(null)
                : Task.FromException<object?>(new InvalidOperationException("循環を抜ける。"))),
            ["Done"] = new DefaultStateExecutor((_, _, _) => Task.FromResult<object?>(null))
        })
    };

    /// <summary>呼び出し中の Action と反映の途中のステップが、すべて終わるのを待つ。</summary>
    private static async Task ParkAsync(IExecutionEngine engine, string executionId)
    {
        using var deadline = new CancellationTokenSource(Timeout);
        await engine.ParkAsync(executionId, deadline.Token);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(Timeout);
        while (!condition())
        {
            await Task.Delay(10, deadline.Token);
        }
    }

    private sealed class SynchronousSink(Action<ExecutionRuntimeCheckpoint> onAccept) : ICheckpointSink
    {
        public ValueTask AcceptAsync(ExecutionRuntimeCheckpoint checkpoint, CancellationToken cancellationToken)
        {
            onAccept(checkpoint);
            return ValueTask.CompletedTask;
        }
    }
}
