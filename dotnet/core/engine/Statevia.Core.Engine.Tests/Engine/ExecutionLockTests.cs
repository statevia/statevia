using System.Diagnostics.Metrics;
using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Definition;
using Statevia.Core.Engine.Engine;
using Statevia.Core.Engine.Execution;
using Xunit;

namespace Statevia.Core.Engine.Tests.Engine;

/// <summary>
/// 実行ごとの排他（<see cref="ExecutionLock"/>）が、グラフ・Join・Context で 1 つに共有され、待たされた回数と時間が計測に出ることを確かめる。
/// </summary>
public sealed class ExecutionLockTests
{
    /// <summary>排他を持っている間、グラフの読み取りは待たされ、手放すと進む。</summary>
    [Fact]
    public async Task Graph_WhileExecutionLockHeld_BlocksUntilReleased()
    {
        // Arrange
        var instance = CreateInstance();
        using var holder = HoldLock(instance.Sync);

        // Act
        var read = Task.Run(() => instance.Graph.GetNodesSnapshot());
        var finishedWhileHeld = await Task.WhenAny(read, Task.Delay(200)) == read;
        holder.Release();
        await read.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.False(finishedWhileHeld);
    }

    /// <summary>排他を持っている間、Join の記録と Context の書き込みも待たされる。</summary>
    [Fact]
    public async Task JoinAndContext_WhileExecutionLockHeld_BlockUntilReleased()
    {
        // Arrange
        var instance = CreateInstance();
        instance.InitializeContext(null);
        using var holder = HoldLock(instance.Sync);

        // Act
        var join = Task.Run(() => instance.JoinTracker.RecordFact("A", "Completed", null));
        var context = Task.Run(() => instance.Context.SetStateOutput("A", 1));
        var finishedWhileHeld = await Task.WhenAny(Task.WhenAll(join, context), Task.Delay(200)) == Task.WhenAll(join, context);
        holder.Release();
        await Task.WhenAll(join, context).WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.False(finishedWhileHeld);
    }

    /// <summary>同じスレッドは入れ子で排他に入れる。</summary>
    [Fact]
    public void Enter_NestedOnSameThread_DoesNotDeadlock()
    {
        // Arrange
        var sync = new ExecutionLock();

        // Act
        using var outer = sync.Enter();
        using var inner = sync.Enter();

        // Assert
        Assert.True(true);
    }

    /// <summary>他のスレッドに待たされたときだけ、待たされた回数と時間が計測に出る。</summary>
    [Fact]
    public async Task Enter_WhenContended_RecordsContendedCountAndWait()
    {
        // Arrange
        var contended = 0L;
        var waits = new List<double>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == "Statevia.Core.Engine")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
        {
            if (instrument.Name == "statevia.engine.execution_lock.contended")
            {
                Interlocked.Add(ref contended, value);
            }
        });
        listener.SetMeasurementEventCallback<double>((instrument, value, _, _) =>
        {
            if (instrument.Name == "statevia.engine.execution_lock.wait")
            {
                lock (waits)
                {
                    waits.Add(value);
                }
            }
        });
        listener.Start();
        var sync = new ExecutionLock();
        using var holder = HoldLock(sync);

        // Act
        var waiter = Task.Run(() =>
        {
            using var _ = sync.Enter();
        });
        await Task.Delay(100);
        holder.Release();
        await waiter.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.True(Interlocked.Read(ref contended) >= 1);
        lock (waits)
        {
            Assert.Contains(waits, wait => wait >= 50);
        }
    }

    // 排他は呼び出したスレッドのものなので、専用のスレッドで持ち、合図で手放す。
    private static LockHolder HoldLock(ExecutionLock sync) => new(sync);

    private sealed class LockHolder : IDisposable
    {
        private readonly ManualResetEventSlim _release = new();
        private readonly Thread _thread;

        public LockHolder(ExecutionLock sync)
        {
            using var acquired = new ManualResetEventSlim();
            _thread = new Thread(() =>
            {
                using var held = sync.Enter();
                acquired.Set();
                _release.Wait();
            });
            _thread.Start();
            acquired.Wait();
        }

        public void Release() => _release.Set();

        public void Dispose()
        {
            _release.Set();
            _thread.Join();
            _release.Dispose();
        }
    }

    private static ExecutionInstance CreateInstance() =>
        new DefaultExecutionInstanceFactory().Create(
            new CompiledWorkflowDefinition
            {
                Name = "Lock",
                Transitions = new Dictionary<string, IReadOnlyDictionary<string, TransitionTarget>>(StringComparer.OrdinalIgnoreCase),
                ForkTable = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase),
                JoinTable = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase),
                WaitEventRouteTable = new Dictionary<string, IReadOnlyDictionary<string, WaitEventRouteDefinition>>(StringComparer.OrdinalIgnoreCase),
                InitialState = "A",
                StateExecutorFactory = new DictionaryStateExecutorFactory(new Dictionary<string, IStateExecutor>(StringComparer.OrdinalIgnoreCase)),
            },
            "lock-1");
}
