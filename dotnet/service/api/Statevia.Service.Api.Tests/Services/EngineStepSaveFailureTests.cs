using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Statevia.Core.Application.Services;
using Statevia.Core.Engine.Abstractions;
using Statevia.Service.Api.Services;
using Statevia.Service.Api.Tests.Infrastructure;

namespace Statevia.Service.Api.Tests.Services;

/// <summary>
/// ステップの保存に失敗したときに、Engine の通知ハンドラの登録役（<see cref="EngineHandlerRegistrationService"/>）がやり直し、
/// 上限に達したら Engine を打ち切って、所有に記録を残すことの検証。
/// </summary>
/// <remarks>Engine の本物を使わず、渡し先を直接呼ぶ。待ち時間は、すぐに進む時計で代える。</remarks>
public sealed class EngineStepSaveFailureTests
{
    private static readonly Guid ExecutionId = Guid.Parse("91919191-9191-9191-9191-919191919191");
    private static readonly int MaxSaveAttempts = EngineHandlerRegistrationService.StepSaveRetryDelays.Count + 1;

    /// <summary>一時的な失敗なら、決めた間隔でやり直して受け取りに成功し、Engine を打ち切らない。</summary>
    [Fact]
    public async Task Accept_WhenSaveFailsThenSucceeds_RetriesWithoutAborting()
    {
        // Arrange
        using var host = await StepSaveHost.StartAsync(saveFailures: MaxSaveAttempts - 1);

        // Act
        await host.AcceptAsync(isTerminal: false);

        // Assert
        Assert.Equal(MaxSaveAttempts, host.SaveCalls);
        Assert.Equal(EngineHandlerRegistrationService.StepSaveRetryDelays, host.Time.Delays);
        Assert.Empty(host.EngineCalls);
        Assert.False(host.Ownership.HasStepSaveFailure(ExecutionId));
        Assert.Equal(1, host.ProjectionEnqueues);
    }

    /// <summary>失敗し続けたら、所有に記録してから Engine を打ち切って降ろし、例外を返して次の Action を呼ばせない。</summary>
    [Fact]
    public async Task Accept_WhenSaveKeepsFailing_MarksOwnershipThenAbortsAndThrows()
    {
        // Arrange
        using var host = await StepSaveHost.StartAsync(saveFailures: int.MaxValue);

        // Act
        var exception = await Record.ExceptionAsync(() => host.AcceptAsync(isTerminal: false));

        // Assert
        Assert.IsType<InvalidOperationException>(exception);
        Assert.Equal(MaxSaveAttempts, host.SaveCalls);
        Assert.Equal(["Abort marked=True", "Unload marked=True"], host.EngineCalls);
        Assert.Equal(0, host.ProjectionEnqueues);
    }

    /// <summary>やり直す間に同じ Worker が次の世代で取り直していても、載っている Engine を打ち切り、新しい所有に記録する。</summary>
    [Fact]
    public async Task Accept_WhenOwnershipReacquiredWhileRetrying_StillAborts()
    {
        // Arrange
        using var host = await StepSaveHost.StartAsync(saveFailures: int.MaxValue);
        host.OnSave = call =>
        {
            if (call == 2)
                host.Ownership.Set(ExecutionId, "worker-a", ownerGeneration: 2, checkpointSeq: 0);
        };

        // Act
        await Record.ExceptionAsync(() => host.AcceptAsync(isTerminal: false));

        // Assert
        Assert.Equal(["Abort marked=True", "Unload marked=True"], host.EngineCalls);
        Assert.True(host.Ownership.HasStepSaveFailure(ExecutionId));
    }

    /// <summary>
    /// やり直す間に Engine が実行を手放したら、やり直しも打ち切りもせず、記録も残さない。
    /// 同じ実行が載せ直されていても、新しいほうを打ち切らない。
    /// </summary>
    [Fact]
    public async Task Accept_WhenEngineDiscardedWhileRetrying_StopsWithoutAborting()
    {
        // Arrange
        using var discarded = new CancellationTokenSource();
        using var host = await StepSaveHost.StartAsync(saveFailures: int.MaxValue);
        host.OnSave = call =>
        {
            if (call == 2)
                discarded.Cancel();
        };

        // Act
        var exception = await Record.ExceptionAsync(() => host.AcceptAsync(isTerminal: false, discarded.Token));

        // Assert
        Assert.NotNull(exception);
        Assert.Equal(2, host.SaveCalls);
        Assert.Empty(host.EngineCalls);
        Assert.False(host.Ownership.HasStepSaveFailure(ExecutionId));
    }

    /// <summary>所有を失っていたら、やり直さずに Engine を打ち切り、例外を返して次の Action を呼ばせない。</summary>
    [Fact]
    public async Task Accept_WhenOwnershipLost_AbortsWithoutRetry()
    {
        // Arrange
        using var host = await StepSaveHost.StartAsync(saveFailures: 0);
        host.OnSave = _ => throw new ExecutionOwnershipLostException("lost");

        // Act
        var exception = await Record.ExceptionAsync(() => host.AcceptAsync(isTerminal: false));

        // Assert
        Assert.IsType<ExecutionOwnershipLostException>(exception);
        Assert.Equal(1, host.SaveCalls);
        Assert.Equal(["Abort marked=True", "Unload marked=True"], host.EngineCalls);
    }

    /// <summary>テナントを引く読み取りが失敗しても、展開の失敗として引き継ぎに回す（合流待ちとして降ろすと、子の無い親が取り残される）。</summary>
    [Fact]
    public async Task ExpandFork_WhenTenantLookupThrows_MarksOwnershipThenAborts()
    {
        // Arrange
        using var host = await StepSaveHost.StartAsync(saveFailures: 0);
        host.TenantLookupException = new TimeoutException("db is down");

        // Act
        var exception = await Record.ExceptionAsync(host.ExpandForkAsync);

        // Assert
        Assert.IsType<TimeoutException>(exception);
        Assert.Equal(["Abort marked=True", "Unload marked=True"], host.EngineCalls);
    }

    /// <summary>停止で通知のハンドラを外しても、Checkpoint の渡し先は残す（外すと、Engine が保存せずに次の Action を呼ぶ）。</summary>
    [Fact]
    public async Task Stop_KeepsCheckpointSink()
    {
        // Arrange
        using var host = await StepSaveHost.StartAsync(saveFailures: 0);

        // Act
        await host.StopAsync();

        // Assert
        Assert.True(host.HasSink);
    }

    /// <summary>合流を処理している Fork の展開の通知は、展開せずに終え、Engine を打ち切らない。</summary>
    [Fact]
    public async Task ExpandFork_WhileJoining_DoesNotExpandOrAbort()
    {
        // Arrange
        using var host = await StepSaveHost.StartAsync(saveFailures: 0);
        host.Ownership.MarkJoining(ExecutionId, "fork-1");

        // Act
        var exception = await Record.ExceptionAsync(host.ExpandForkAsync);

        // Assert
        Assert.Null(exception);
        Assert.Empty(host.EngineCalls);
    }

    /// <summary>所有の控えも実行のテナントも無ければ（実行が消えている）、保存できたことにせず、やり直さずに打ち切る。</summary>
    [Fact]
    public async Task Accept_WhenTenantMissing_AbortsWithoutSaving()
    {
        // Arrange
        using var host = await StepSaveHost.StartAsync(saveFailures: 0);
        host.TenantExists = false;

        // Act
        var exception = await Record.ExceptionAsync(() => host.AcceptAsync(isTerminal: false));

        // Assert
        Assert.IsType<ExecutionOwnershipLostException>(exception);
        Assert.Equal(0, host.SaveCalls);
        Assert.Equal(["Abort marked=True", "Unload marked=True"], host.EngineCalls);
    }

    /// <summary>終端のステップも保存してから、投影の更新を積む。</summary>
    [Fact]
    public async Task Accept_WhenTerminal_SavesAndEnqueuesProjection()
    {
        // Arrange
        using var host = await StepSaveHost.StartAsync(saveFailures: 0);

        // Act
        await host.AcceptAsync(isTerminal: true);

        // Assert
        Assert.Equal(1, host.SaveCalls);
        Assert.Equal(1, host.ProjectionEnqueues);
    }

    /// <summary>分岐の展開が例外で終わったら、所有に記録してから Engine を打ち切り、保存済みの Checkpoint からの引き継ぎに任せる。</summary>
    [Fact]
    public async Task ExpandFork_WhenHandlerThrows_MarksOwnershipThenAborts()
    {
        // Arrange
        using var host = await StepSaveHost.StartAsync(saveFailures: 0);

        // Act
        var exception = await Record.ExceptionAsync(host.ExpandForkAsync);

        // Assert
        Assert.IsType<InvalidOperationException>(exception);
        Assert.Equal(["Abort marked=True", "Unload marked=True"], host.EngineCalls);
    }

    /// <summary>投影の更新を積めなくても、受け取りは成功する（投影の失敗で実行を止めない）。</summary>
    [Fact]
    public async Task Accept_WhenProjectionEnqueueFails_Succeeds()
    {
        // Arrange
        using var host = await StepSaveHost.StartAsync(saveFailures: 0, projectionFails: true);

        // Act
        await host.AcceptAsync(isTerminal: false);

        // Assert
        Assert.Equal(1, host.ProjectionEnqueues);
        Assert.Empty(host.EngineCalls);
    }

    /// <summary>所有を取り直すと、保存に失敗した記録は消える。</summary>
    [Fact]
    public void HasStepSaveFailure_AfterReacquire_IsCleared()
    {
        // Arrange
        var ownership = new ExecutionOwnershipTracker();
        ownership.Set(ExecutionId, "worker-a", ownerGeneration: 1, checkpointSeq: 0);
        ownership.MarkStepSaveFailed(ExecutionId);

        // Act
        ownership.Set(ExecutionId, "worker-a", ownerGeneration: 2, checkpointSeq: 0);

        // Assert
        Assert.False(ownership.HasStepSaveFailure(ExecutionId));
    }

    /// <summary>登録役と、呼び出しを数えるフェイクの組。</summary>
    private sealed class StepSaveHost : IDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly EngineHandlerRegistrationService _registrar;
        private ICheckpointSink? _sink;
        private Func<ForkExpansionEvent, Task>? _expandFork;

        private StepSaveHost(int saveFailures, bool projectionFails)
        {
            var engine = CallbackProxy.Create<IExecutionEngine>((method, args) => method switch
            {
                nameof(IExecutionEngine.SetCheckpointSink) => _sink = (ICheckpointSink?)args[0],
                nameof(IExecutionEngine.SetForkExpansionHandler) => _expandFork = (Func<ForkExpansionEvent, Task>?)args[0],
                nameof(IExecutionEngine.GetSnapshot) => new ExecutionSnapshot
                {
                    ExecutionId = (string)args[0]!,
                    WorkflowName = "wf",
                    ActiveStates = [],
                    IsCompleted = false,
                    IsCancelled = false,
                    IsFailed = false
                },
                nameof(IExecutionEngine.Abort) => RecordEngineCall("Abort"),
                nameof(IExecutionEngine.Unload) => RecordEngineCall("Unload"),
                _ => null
            });
            var executions = CallbackProxy.Create<IExecutionService>((method, _) =>
            {
                Assert.Equal(nameof(IExecutionService.PersistCheckpointKeepLoadedAsync), method);
                SaveCalls++;
                OnSave?.Invoke(SaveCalls);
                return SaveCalls <= saveFailures
                    ? Task.FromException(new InvalidOperationException("save failed"))
                    : Task.CompletedTask;
            });
            var projection = CallbackProxy.Create<IExecutionProjectionUpdateQueue>((_, _) =>
            {
                ProjectionEnqueues++;
                return projectionFails
                    ? Task.FromException(new InvalidOperationException("enqueue failed"))
                    : Task.CompletedTask;
            });
            var platform = CallbackProxy.Create<IPlatformDataAccess>((_, _) => TenantLookupException is { } lookupException
                ? Task.FromException<ExecutionTenantLookup?>(lookupException)
                : Task.FromResult<ExecutionTenantLookup?>(TenantExists ? new(TestTenantIds.T1TenantId, "t1", TenantLifecycle.Active) : null));

            _provider = new ServiceCollection()
                .AddSingleton<ITenantContextAccessor, TenantContextAccessor>()
                .AddSingleton(platform)
                .AddSingleton(executions)
                .AddSingleton(CallbackProxy.Create<IForkExpansionHostHandler>((_, _) =>
                    Task.FromException(new InvalidOperationException("expansion failed"))))
                .BuildServiceProvider();
            _registrar = new EngineHandlerRegistrationService(
                _provider.GetRequiredService<IServiceScopeFactory>(),
                engine,
                projection,
                Ownership,
                Time,
                NullLogger<EngineHandlerRegistrationService>.Instance);
            Ownership.Set(ExecutionId, "worker-a", ownerGeneration: 1, checkpointSeq: 0);
        }

        public ExecutionOwnershipTracker Ownership { get; } = new();

        public ImmediateTimeProvider Time { get; } = new();

        public Action<int>? OnSave { get; set; }

        public bool TenantExists { get; set; } = true;

        public Exception? TenantLookupException { get; set; }

        public bool HasSink => _sink is not null;

        public int SaveCalls { get; private set; }

        public int ProjectionEnqueues { get; private set; }

        public List<string> EngineCalls { get; } = [];

        public static async Task<StepSaveHost> StartAsync(int saveFailures, bool projectionFails = false)
        {
            var host = new StepSaveHost(saveFailures, projectionFails);
            await host._registrar.StartAsync(CancellationToken.None);
            return host;
        }

        public Task AcceptAsync(bool isTerminal, CancellationToken discarded = default) =>
            _sink!.AcceptAsync(CreateCheckpoint(isTerminal), discarded).AsTask();

        public Task StopAsync() => _registrar.StopAsync(CancellationToken.None);

        public Task ExpandForkAsync() =>
            _expandFork!(new ForkExpansionEvent(
                ExecutionId.ToString("D"),
                "Fork",
                "fork-1",
                [],
                WorkflowInput: null,
                new ForkParentContext(Vars: null, States: null, ExecutionId.ToString("D"))));

        public void Dispose()
        {
            _registrar.Dispose();
            _provider.Dispose();
        }

        private static ExecutionRuntimeCheckpoint CreateCheckpoint(bool isTerminal) =>
            new()
            {
                ExecutionId = ExecutionId.ToString("D"),
                DefinitionName = "def",
                IsCompleted = isTerminal,
                ActiveStates = [],
                StateAttempts = new Dictionary<string, int>(),
                AppliedPublishClientEventIds = [],
                AppliedCancelClientEventIds = [],
                Context = new CheckpointContextData { States = new Dictionary<string, JsonElement?>() },
                Graph = new CheckpointGraphData { Nodes = [], Edges = [] },
                Join = new CheckpointJoinData
                {
                    JoinStateResults = new Dictionary<string, IReadOnlyDictionary<string, CheckpointJoinObserved>>(),
                    JoinSourceNodeIds = new Dictionary<string, IReadOnlyDictionary<string, string>>(),
                    StartedJoins = []
                },
                PendingWaits = []
            };

        private object RecordEngineCall(string name)
        {
            EngineCalls.Add($"{name} marked={Ownership.HasStepSaveFailure(ExecutionId)}");
            return true;
        }
    }

    /// <summary>待ち時間を記録して、すぐに満了させる時計。</summary>
    private sealed class ImmediateTimeProvider : TimeProvider
    {
        public List<TimeSpan> Delays { get; } = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Delays.Add(dueTime);
            return base.CreateTimer(callback, state, TimeSpan.Zero, period);
        }
    }

    /// <summary>呼び出しをコールバックへ渡すフェイク。</summary>
#pragma warning disable CA1852 // DispatchProxy は実行時に派生型を作るので、sealed にできない
    internal class CallbackProxy : DispatchProxy
#pragma warning restore CA1852
    {
        private Func<string, object?[], object?> _callback = (_, _) => null;

        internal static T Create<T>(Func<string, object?[], object?> callback)
            where T : class
        {
            var proxy = Create<T, CallbackProxy>();
            ((CallbackProxy)(object)proxy)._callback = callback;
            return proxy;
        }

        /// <inheritdoc />
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            _callback(targetMethod!.Name, args ?? []);
    }
}
