using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Statevia.Core.Application.Contracts.Auditing;
using Statevia.Core.Application.Contracts.Limits;
using Statevia.Core.Application.Services;
using Statevia.Core.Engine.Abstractions;
using Statevia.Infrastructure.Persistence;
using Statevia.Service.Api.Configuration;
using Statevia.Service.Api.Services;
using Statevia.Service.Api.Tests.Infrastructure;

namespace Statevia.Service.Api.Tests.Services;

/// <summary>
/// 投影キュー（<see cref="ExecutionProjectionUpdateQueueService"/>）と、Engine の通知ハンドラの登録役（<see cref="EngineHandlerRegistrationService"/>）の検証。
/// 通知から投影の更新までを通すテストは、ホストと同じ順で両方を起動・停止する（<see cref="ProjectionPipeline"/>）。
/// </summary>
public sealed class ExecutionProjectionUpdateQueueServiceTests
{
    private sealed class FakeExecutionEngine : IExecutionEngine
    {
        private ICheckpointSink? _checkpointSink;
        private Func<string, string, Task>? _suspendHandler;
        private Func<ForkExpansionEvent, Task>? _forkExpansionHandler;

        public string Start(
            CompiledWorkflowDefinition definition,
            string? executionId = null,
            object? input = null,
            string? initialState = null,
            ForkBranchStart? forkBranch = null) =>
            throw new NotSupportedException();

        public void ResumeWaitNode(string executionId, string nodeId, string eventName) =>
            throw new NotSupportedException();

        public void PublishEvent(string executionId, string eventName) =>
            throw new NotSupportedException();

        public ApplyResult PublishEvent(string executionId, string eventName, Guid clientEventId) =>
            throw new NotSupportedException();

        public Task CancelAsync(string executionId) =>
            throw new NotSupportedException();

        public Task<ApplyResult> CancelAsync(string executionId, Guid clientEventId) =>
            throw new NotSupportedException();

        public ExecutionSnapshot? GetSnapshot(string executionId) => null;

        public string ExportExecutionGraph(string executionId) =>
            throw new NotSupportedException();

        public void SetCheckpointSink(ICheckpointSink? sink)
        {
            _checkpointSink = sink;
        }

        public void SetSuspendHandler(Func<string, string, Task>? handler)
        {
            _suspendHandler = handler;
        }

        public void SetForkExpansionHandler(Func<ForkExpansionEvent, Task>? handler)
        {
            _forkExpansionHandler = handler;
        }

        public void CompletePhysicalJoin(
            string executionId,
            string joinStateName,
            IReadOnlyDictionary<string, object?> branchOutputs,
            IReadOnlyList<PhysicalJoinContextFragment>? contextMerges = null)
        {
        }

        public ExecutionRuntimeCheckpoint? ExportCheckpoint(string executionId) => null;

        public void Restore(string executionId, CompiledWorkflowDefinition definition, ExecutionRuntimeCheckpoint checkpoint)
        {
        }

        public ExecutionRuntimeCheckpoint Create(
            CompiledWorkflowDefinition definition,
            string? executionId = null,
            object? input = null,
            string? initialState = null,
            ForkBranchStart? forkBranch = null) =>
            throw new NotSupportedException();

        public void Run(string executionId, Func<string, ActionDeliveryPolicy>? deliveryPolicy = null)
        {
        }

        public Task ParkAsync(string executionId, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task WaitForIdleAsync(string executionId, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task WaitForSettledAsync(string executionId, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public void Abort(string executionId)
        {
        }

        public bool Unload(string executionId) => false;

        // ステップ完了・Suspend・Fork 展開の 3 つのハンドラがすべて登録されているか。
        internal bool HasAllHandlers =>
            _checkpointSink is not null && _suspendHandler is not null && _forkExpansionHandler is not null;

        // 停止で外す通知のハンドラが残っているか。Checkpoint の渡し先は、停止の後も残す。
        internal bool HasAnyHandler =>
            _suspendHandler is not null || _forkExpansionHandler is not null;

        internal Task EmitNodeCompletedAsync(Guid executionId) =>
            _checkpointSink?.AcceptAsync(CreateCheckpoint(executionId), CancellationToken.None).AsTask() ?? Task.CompletedTask;

        /// <summary>渡し先が使うのは実行 ID だけなので、ほかは空の Checkpoint を作る。</summary>
        private static ExecutionRuntimeCheckpoint CreateCheckpoint(Guid executionId) =>
            new()
            {
                ExecutionId = executionId.ToString("D"),
                DefinitionName = "def",
                ActiveStates = [],
                StateAttempts = new Dictionary<string, int>(),
                AppliedPublishClientEventIds = [],
                AppliedCancelClientEventIds = [],
                Context = new CheckpointContextData { States = new Dictionary<string, System.Text.Json.JsonElement?>() },
                Graph = new CheckpointGraphData { Nodes = [], Edges = [] },
                Join = new CheckpointJoinData
                {
                    JoinStateResults = new Dictionary<string, IReadOnlyDictionary<string, CheckpointJoinObserved>>(),
                    JoinSourceNodeIds = new Dictionary<string, IReadOnlyDictionary<string, string>>(),
                    StartedJoins = []
                },
                PendingWaits = []
            };

        internal Task EmitSuspendAsync(string executionId, string nodeId) =>
            _suspendHandler?.Invoke(executionId, nodeId) ?? Task.CompletedTask;

        internal Task EmitForkExpansionAsync(ForkExpansionEvent evt) =>
            _forkExpansionHandler?.Invoke(evt) ?? Task.CompletedTask;
    }

    private sealed class FakeExecutionService : IExecutionService
    {
        private int _failuresBeforeSuccess;

        internal int UpdateProjectionCallCount { get; private set; }

        // true なら、失敗を所有の喪失（ExecutionOwnershipLostException）にする。
        internal bool ThrowOwnershipLost { get; init; }

        internal FakeExecutionService(int failuresBeforeSuccess)
        {
            _failuresBeforeSuccess = failuresBeforeSuccess;
        }

        internal void SetFailuresBeforeSuccess(int failuresBeforeSuccess)
        {
            _failuresBeforeSuccess = failuresBeforeSuccess;
        }

        public Task UpdateProjectionAsync(Guid executionId, CancellationToken ct)
        {
            UpdateProjectionCallCount += 1;
            if (_failuresBeforeSuccess > 0)
            {
                _failuresBeforeSuccess -= 1;
                throw ThrowOwnershipLost
                    ? new ExecutionOwnershipLostException("ownership lost")
                    : new InvalidOperationException("projection update failed");
            }

            return Task.CompletedTask;
        }

        public Task PersistCheckpointAndUnloadAsync(Guid executionId, string nodeId, CancellationToken ct) => Task.CompletedTask;
        public Task RecoverExecutionAsync(Guid executionId, CommandRequestContext requestContext, CancellationToken ct) => Task.CompletedTask;
        public Task<bool> EndUnrecoverableAsync(Guid executionId, string? failureCode, CancellationToken ct) => throw new NotSupportedException();

        public Task ExecuteQueuedStartAsync(Guid executionId, StartExecutionRequest request, ForkBranchStartPayload? forkBranch, CancellationToken ct) => Task.FromResult(new ExecutionResponse());
        public bool HasStepSaveFailure(Guid executionId) => false;
        public Task PersistCheckpointKeepLoadedAsync(ExecutionRuntimeCheckpoint stepCheckpoint, CancellationToken ct)
        {
            LastKeepLoadedToken = ct;
            return Task.CompletedTask;
        }

        /// <summary>ステップ完了のハンドラから最後に渡された停止トークン。</summary>
        internal CancellationToken? LastKeepLoadedToken { get; private set; }
        public Task<long?> BeginOwnedSessionAsync(Guid executionId, string workerId, TimeSpan leaseDuration, CancellationToken ct) => Task.FromResult<long?>(1);
        public Task<bool> RenewOwnedSessionLeaseAsync(Guid executionId, TimeSpan leaseDuration, CancellationToken ct) => Task.FromResult(true);
        public Task EndOwnedSessionAsync(Guid executionId, CancellationToken ct) => Task.CompletedTask;
        public Task AbandonLocalOwnedSessionAsync(Guid executionId) => Task.CompletedTask;

        public Task AwaitLocalExecutionLoadAsync(Guid executionId, TimeSpan noProgressTimeout, CancellationToken ct) => Task.CompletedTask;

        internal int PersistCheckpointAndUnloadByEngineIdCallCount { get; private set; }

        public Task PersistCheckpointAndUnloadByEngineIdAsync(string engineExecutionId, string nodeId, CancellationToken ct)
        {
            PersistCheckpointAndUnloadByEngineIdCallCount += 1;
            return Task.CompletedTask;
        }

        public Task<ExecutionResponse> StartAsync(StartExecutionRequest request, string? idempotencyKey, CommandRequestContext requestContext, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<PagedResult<ExecutionResponse>> ListPagedAsync(ExecutionListPageQuery query, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ExecutionCountsResponse> CountAsync(ExecutionCountFilter filter, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ExecutionResponse> GetExecutionResponseAsync(string idOrUuid, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task EnsureExecutionExistsAsync(Guid executionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<string> GetGraphJsonAsync(string idOrUuid, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ExecutionWaitsResponse> GetExecutionWaitsAsync(string idOrUuid, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<string?> TryGetSnapshotGraphJsonByExecutionIdAsync(Guid executionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ExecutionViewDto> GetExecutionViewAsync(string idOrUuid, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ExecutionViewDto> GetExecutionViewAtSeqAsync(string idOrUuid, long atSeq, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ExecutionEventsResponseDto> ListEventsAsync(string idOrUuid, long afterSeq, int limit, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task ResumeNodeAsync(string idOrUuid, string nodeId, string? resumeKey, string? idempotencyKey, CommandRequestContext requestContext, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task CancelAsync(string idOrUuid, string? idempotencyKey, CommandRequestContext requestContext, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task PublishEventAsync(string idOrUuid, string eventName, string? idempotencyKey, CommandRequestContext requestContext, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    /// <summary>投影更新時にテナント文脈が解決されているか観測する。</summary>
    private sealed class TenantContextObservingExecutionService : IExecutionService
    {
        private readonly ITenantContextAccessor _tenantContextAccessor;

        internal bool WasResolvedDuringUpdate { get; private set; }

        internal Guid? TenantIdDuringUpdate { get; private set; }

        internal TenantContextObservingExecutionService(ITenantContextAccessor tenantContextAccessor) =>
            _tenantContextAccessor = tenantContextAccessor;

        public Task UpdateProjectionAsync(Guid executionId, CancellationToken ct)
        {
            WasResolvedDuringUpdate = _tenantContextAccessor.IsResolved;
            TenantIdDuringUpdate = _tenantContextAccessor.TenantId;
            return Task.CompletedTask;
        }

        public Task PersistCheckpointAndUnloadAsync(Guid executionId, string nodeId, CancellationToken ct) => Task.CompletedTask;
        public Task RecoverExecutionAsync(Guid executionId, CommandRequestContext requestContext, CancellationToken ct) => Task.CompletedTask;
        public Task<bool> EndUnrecoverableAsync(Guid executionId, string? failureCode, CancellationToken ct) => throw new NotSupportedException();

        public Task ExecuteQueuedStartAsync(Guid executionId, StartExecutionRequest request, ForkBranchStartPayload? forkBranch, CancellationToken ct) => Task.FromResult(new ExecutionResponse());
        public bool HasStepSaveFailure(Guid executionId) => false;
        public Task PersistCheckpointKeepLoadedAsync(ExecutionRuntimeCheckpoint stepCheckpoint, CancellationToken ct) => Task.CompletedTask;
        public Task<long?> BeginOwnedSessionAsync(Guid executionId, string workerId, TimeSpan leaseDuration, CancellationToken ct) => Task.FromResult<long?>(1);
        public Task<bool> RenewOwnedSessionLeaseAsync(Guid executionId, TimeSpan leaseDuration, CancellationToken ct) => Task.FromResult(true);
        public Task EndOwnedSessionAsync(Guid executionId, CancellationToken ct) => Task.CompletedTask;
        public Task AbandonLocalOwnedSessionAsync(Guid executionId) => Task.CompletedTask;

        public Task AwaitLocalExecutionLoadAsync(Guid executionId, TimeSpan noProgressTimeout, CancellationToken ct) => Task.CompletedTask;
        public Task PersistCheckpointAndUnloadByEngineIdAsync(string engineExecutionId, string nodeId, CancellationToken ct) => Task.CompletedTask;


        public Task<ExecutionResponse> StartAsync(StartExecutionRequest request, string? idempotencyKey, CommandRequestContext requestContext, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<PagedResult<ExecutionResponse>> ListPagedAsync(ExecutionListPageQuery query, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ExecutionCountsResponse> CountAsync(ExecutionCountFilter filter, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ExecutionResponse> GetExecutionResponseAsync(string idOrUuid, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task EnsureExecutionExistsAsync(Guid executionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<string> GetGraphJsonAsync(string idOrUuid, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ExecutionWaitsResponse> GetExecutionWaitsAsync(string idOrUuid, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<string?> TryGetSnapshotGraphJsonByExecutionIdAsync(Guid executionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ExecutionViewDto> GetExecutionViewAsync(string idOrUuid, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ExecutionViewDto> GetExecutionViewAtSeqAsync(string idOrUuid, long atSeq, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ExecutionEventsResponseDto> ListEventsAsync(string idOrUuid, long afterSeq, int limit, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task ResumeNodeAsync(string idOrUuid, string nodeId, string? resumeKey, string? idempotencyKey, CommandRequestContext requestContext, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task CancelAsync(string idOrUuid, string? idempotencyKey, CommandRequestContext requestContext, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task PublishEventAsync(string idOrUuid, string eventName, string? idempotencyKey, CommandRequestContext requestContext, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    /// <summary>最初の投影更新だけ完了シグナル待ちでブロックし、グローバルキュー滞留を再現する。</summary>
    private sealed class BlockFirstProjectionUpdateExecutionService : IExecutionService
    {
        private readonly TaskCompletionSource<bool> _firstUpdateMayProceed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _firstUpdateStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _updateProjectionCallCount;

        internal int UpdateProjectionCallCount => _updateProjectionCallCount;

        /// <summary>1 回目の投影更新が始まると完了する（固定の待ち時間に頼らず、Worker が 1 件目を取り出したことを待つ）。</summary>
        internal Task FirstUpdateStarted => _firstUpdateStarted.Task;

        internal void ReleaseFirstUpdate() => _firstUpdateMayProceed.TrySetResult(true);

        public async Task UpdateProjectionAsync(Guid executionId, CancellationToken ct)
        {
            var callNumber = Interlocked.Increment(ref _updateProjectionCallCount);
            if (callNumber == 1)
            {
                _firstUpdateStarted.TrySetResult(true);
                await _firstUpdateMayProceed.Task.WaitAsync(ct);
            }
        }

        public Task PersistCheckpointAndUnloadAsync(Guid executionId, string nodeId, CancellationToken ct) => Task.CompletedTask;
        public Task RecoverExecutionAsync(Guid executionId, CommandRequestContext requestContext, CancellationToken ct) => Task.CompletedTask;
        public Task<bool> EndUnrecoverableAsync(Guid executionId, string? failureCode, CancellationToken ct) => throw new NotSupportedException();

        public Task ExecuteQueuedStartAsync(Guid executionId, StartExecutionRequest request, ForkBranchStartPayload? forkBranch, CancellationToken ct) => Task.FromResult(new ExecutionResponse());
        public bool HasStepSaveFailure(Guid executionId) => false;
        public Task PersistCheckpointKeepLoadedAsync(ExecutionRuntimeCheckpoint stepCheckpoint, CancellationToken ct) => Task.CompletedTask;
        public Task<long?> BeginOwnedSessionAsync(Guid executionId, string workerId, TimeSpan leaseDuration, CancellationToken ct) => Task.FromResult<long?>(1);
        public Task<bool> RenewOwnedSessionLeaseAsync(Guid executionId, TimeSpan leaseDuration, CancellationToken ct) => Task.FromResult(true);
        public Task EndOwnedSessionAsync(Guid executionId, CancellationToken ct) => Task.CompletedTask;
        public Task AbandonLocalOwnedSessionAsync(Guid executionId) => Task.CompletedTask;

        public Task AwaitLocalExecutionLoadAsync(Guid executionId, TimeSpan noProgressTimeout, CancellationToken ct) => Task.CompletedTask;
        public Task PersistCheckpointAndUnloadByEngineIdAsync(string engineExecutionId, string nodeId, CancellationToken ct) => Task.CompletedTask;


        public Task<ExecutionResponse> StartAsync(StartExecutionRequest request, string? idempotencyKey, CommandRequestContext requestContext, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<PagedResult<ExecutionResponse>> ListPagedAsync(ExecutionListPageQuery query, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ExecutionCountsResponse> CountAsync(ExecutionCountFilter filter, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ExecutionResponse> GetExecutionResponseAsync(string idOrUuid, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task EnsureExecutionExistsAsync(Guid executionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<string> GetGraphJsonAsync(string idOrUuid, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ExecutionWaitsResponse> GetExecutionWaitsAsync(string idOrUuid, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<string?> TryGetSnapshotGraphJsonByExecutionIdAsync(Guid executionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ExecutionViewDto> GetExecutionViewAsync(string idOrUuid, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ExecutionViewDto> GetExecutionViewAtSeqAsync(string idOrUuid, long atSeq, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ExecutionEventsResponseDto> ListEventsAsync(string idOrUuid, long afterSeq, int limit, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task ResumeNodeAsync(string idOrUuid, string nodeId, string? resumeKey, string? idempotencyKey, CommandRequestContext requestContext, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task CancelAsync(string idOrUuid, string? idempotencyKey, CommandRequestContext requestContext, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task PublishEventAsync(string idOrUuid, string eventName, string? idempotencyKey, CommandRequestContext requestContext, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    /// <summary>
    /// ノード完了通知の投影更新前に execution のテナント文脈が確立されることを確認する。
    /// </summary>
    [Fact]
    public async Task EmitNodeCompletedAsync_EstablishesTenantContext_BeforeProjectionUpdate()
    {
        // Arrange
        var executionId = Guid.NewGuid();
        using var database = new SqliteTestDatabase();
        var definitionId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var projectId = Guid.NewGuid();

        await using (var seed = database.Factory.CreateDbContext())
        {
            ProjectTestData.AddDefaultProject(seed, TestTenantIds.T1TenantId, "t1", projectId);
            DefinitionTestData.AddDefinitionWithVersion(
                seed,
                TestTenantIds.T1TenantId,
                definitionId,
                "wf-projection-queue",
                projectId,
                versionId: versionId);
            seed.Executions.Add(new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = definitionId,
                DefinitionVersionId = versionId,
                Status = "Running",
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                CancelRequested = false,
            });
            await seed.SaveChangesAsync();
        }

        var executionEngine = new FakeExecutionEngine();
        var tenantContextAccessor = new TenantContextAccessor();
        var executionService = new TenantContextObservingExecutionService(tenantContextAccessor);
        await using var serviceProvider = BuildServiceProvider(
            executionService,
            tenantContextAccessor,
            new PlatformDataAccess(database.Factory, new DefaultIdGenerator()));
        var pipeline = BuildPipeline(executionEngine, serviceProvider, new ExecutionProjectionQueueOptions
        {
            MaxGlobalQueueSize = 10,
            ProjectionFlushDebounceMs = 0
        });
        await pipeline.StartAsync(CancellationToken.None);

        try
        {
            // Act
            await executionEngine.EmitNodeCompletedAsync(executionId);
            using var drainTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await pipeline.DrainAsync(executionId, drainTimeout.Token);

            // Assert
            Assert.True(executionService.WasResolvedDuringUpdate);
            Assert.Equal(TestTenantIds.T1TenantId, executionService.TenantIdDuringUpdate);
            Assert.False(tenantContextAccessor.IsResolved);
        }
        finally
        {
            await pipeline.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>投影の更新に失敗したら、その場では再試行せずに終え、30 秒の間は追いつきの対象から外す。試されないまま 10 分過ぎたら失敗の記録を捨てる。次の通知は通常どおり処理する。</summary>
    [Fact]
    public async Task EmitNodeCompletedAsync_WhenProjectionUpdateFails_EndsWithoutRetryAndDefersCatchUp()
    {
        // Arrange
        var executionId = Guid.NewGuid();
        var executionEngine = new FakeExecutionEngine();
        var executionService = new FakeExecutionService(failuresBeforeSuccess: int.MaxValue);
        await using var serviceProvider = BuildServiceProvider(executionService);
        var pipeline = BuildPipeline(executionEngine, serviceProvider, new ExecutionProjectionQueueOptions
        {
            MaxGlobalQueueSize = 10,
            ProjectionFlushDebounceMs = 0
        });
        await pipeline.StartAsync(CancellationToken.None);

        try
        {
            // Act
            await executionEngine.EmitNodeCompletedAsync(executionId);
            using var drainTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await pipeline.DrainAsync(executionId, drainTimeout.Token);

            var callCountAfterFailure = executionService.UpdateProjectionCallCount;
            var nowUtc = DateTime.UtcNow;
            var deferredNow = pipeline.Queue.GetDeferredExecutionIds(nowUtc);
            var deferredLater = pipeline.Queue.GetDeferredExecutionIds(nowUtc.AddSeconds(31));
            _ = pipeline.Queue.GetDeferredExecutionIds(nowUtc.AddMinutes(11));
            var deferredAfterDiscard = pipeline.Queue.GetDeferredExecutionIds(nowUtc);
            await executionEngine.EmitNodeCompletedAsync(executionId);
            await pipeline.DrainAsync(executionId, drainTimeout.Token);

            // Assert
            Assert.Equal(1, callCountAfterFailure);
            Assert.Equal([executionId], deferredNow);
            Assert.Empty(deferredLater);
            Assert.Empty(deferredAfterDiscard);
            Assert.Equal(2, executionService.UpdateProjectionCallCount);
        }
        finally
        {
            await pipeline.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// 所有を失った投影の更新は、失敗に数えずに終え、次の通知は通常どおり処理する。
    /// </summary>
    [Fact]
    public async Task EmitNodeCompletedAsync_WhenOwnershipLost_EndsWithoutDeferringCatchUp()
    {
        // Arrange
        var executionId = Guid.NewGuid();
        var executionEngine = new FakeExecutionEngine();
        var executionService = new FakeExecutionService(failuresBeforeSuccess: 1) { ThrowOwnershipLost = true };
        await using var serviceProvider = BuildServiceProvider(executionService);
        var pipeline = BuildPipeline(executionEngine, serviceProvider, new ExecutionProjectionQueueOptions
        {
            MaxGlobalQueueSize = 10,
            ProjectionFlushDebounceMs = 0
        });
        await pipeline.StartAsync(CancellationToken.None);

        try
        {
            // Act
            await executionEngine.EmitNodeCompletedAsync(executionId);
            using var drainTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await pipeline.DrainAsync(executionId, drainTimeout.Token);
            var callCountAfterLost = executionService.UpdateProjectionCallCount;
            var deferred = pipeline.Queue.GetDeferredExecutionIds(DateTime.UtcNow);
            await executionEngine.EmitNodeCompletedAsync(executionId);
            await pipeline.DrainAsync(executionId, drainTimeout.Token);

            // Assert
            Assert.Equal(1, callCountAfterLost);
            Assert.Empty(deferred);
            Assert.Equal(2, executionService.UpdateProjectionCallCount);
        }
        finally
        {
            await pipeline.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>続けて失敗すると、追いつきの対象に戻るまでの間隔が倍々に延び、10 分で頭打ちになる。成功すると待ちは消える。</summary>
    [Fact]
    public async Task EnqueueAsync_WhenFailuresContinue_DoublesDeferralUpToTenMinutesAndClearsOnSuccess()
    {
        // Arrange
        var executionId = Guid.NewGuid();
        var executionService = new FakeExecutionService(failuresBeforeSuccess: 7);
        await using var serviceProvider = BuildServiceProvider(executionService);
        var pipeline = BuildPipeline(new FakeExecutionEngine(), serviceProvider, new ExecutionProjectionQueueOptions
        {
            MaxGlobalQueueSize = 10,
            ProjectionFlushDebounceMs = 0
        });
        await pipeline.StartAsync(CancellationToken.None);

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            async Task ProjectAsync(int times)
            {
                foreach (var _ in Enumerable.Range(0, times))
                {
                    await pipeline.Queue.EnqueueAsync(executionId, timeout.Token);
                    await pipeline.DrainAsync(executionId, timeout.Token);
                }
            }

            // Act
            await ProjectAsync(times: 2);
            var afterSecondFailure = DateTime.UtcNow;
            var deferredAt50Seconds = pipeline.Queue.GetDeferredExecutionIds(afterSecondFailure.AddSeconds(50));
            var deferredAt61Seconds = pipeline.Queue.GetDeferredExecutionIds(afterSecondFailure.AddSeconds(61));
            await ProjectAsync(times: 5);
            var afterSeventhFailure = DateTime.UtcNow;
            var deferredAt590Seconds = pipeline.Queue.GetDeferredExecutionIds(afterSeventhFailure.AddSeconds(590));
            var deferredAt601Seconds = pipeline.Queue.GetDeferredExecutionIds(afterSeventhFailure.AddSeconds(601));
            await ProjectAsync(times: 1);

            // Assert
            Assert.Equal([executionId], deferredAt50Seconds);
            Assert.Empty(deferredAt61Seconds);
            Assert.Equal([executionId], deferredAt590Seconds);
            Assert.Empty(deferredAt601Seconds);
            Assert.Empty(pipeline.Queue.GetDeferredExecutionIds(DateTime.UtcNow));
        }
        finally
        {
            await pipeline.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>積む途中で取り消されても、その実行は次の投入で投影され、drain も終わる。</summary>
    [Fact]
    public async Task EnqueueAsync_WhenCancelled_NextEnqueueStillProjects()
    {
        // Arrange
        var executionId = Guid.NewGuid();
        var executionService = new FakeExecutionService(failuresBeforeSuccess: 0);
        await using var serviceProvider = BuildServiceProvider(executionService);
        var pipeline = BuildPipeline(new FakeExecutionEngine(), serviceProvider, new ExecutionProjectionQueueOptions
        {
            MaxGlobalQueueSize = 10,
            ProjectionFlushDebounceMs = 0
        });
        await pipeline.StartAsync(CancellationToken.None);

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            // Act
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => pipeline.Queue.EnqueueAsync(executionId, new CancellationToken(canceled: true)));
            await pipeline.DrainAsync(executionId, timeout.Token);
            await pipeline.Queue.EnqueueAsync(executionId, timeout.Token);
            await pipeline.DrainAsync(executionId, timeout.Token);

            // Assert
            Assert.Equal(1, executionService.UpdateProjectionCallCount);
        }
        finally
        {
            await pipeline.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// 停止要求直前に enqueue された更新が、shutdown ドレインで取りこぼされず 1 回は反映されることを確認する。
    /// </summary>
    [Fact]
    public async Task StopAsync_WhenPendingUpdateExists_DrainsBeforeStopping()
    {
        // Arrange
        var executionId = Guid.NewGuid();
        var executionEngine = new FakeExecutionEngine();
        var executionService = new FakeExecutionService(failuresBeforeSuccess: 0);
        await using var serviceProvider = BuildServiceProvider(executionService);
        var pipeline = BuildPipeline(executionEngine, serviceProvider, new ExecutionProjectionQueueOptions
        {
            MaxGlobalQueueSize = 10,
            ProjectionFlushDebounceMs = 200
        });
        await pipeline.StartAsync(CancellationToken.None);

        try
        {
            // Act
            await executionEngine.EmitNodeCompletedAsync(executionId);
            await pipeline.StopAsync(CancellationToken.None);

            // Assert
            Assert.Equal(1, executionService.UpdateProjectionCallCount);
        }
        finally
        {
            // 既に Stop 済みでも二重停止は許容されるため、テスト終了時に安全側で呼ぶ。
            await pipeline.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// 登録役の StartAsync が返った時点で、エンジンの通知ハンドラ 3 つが登録済みであることを確認する。
    /// 登録を遅らせると、起動直後の Worker が始めた実行の通知を取りこぼす。
    /// </summary>
    [Fact]
    public async Task EngineHandlerRegistration_StartAsync_WhenReturned_RegistersAllEngineHandlers()
    {
        // Arrange
        var executionEngine = new FakeExecutionEngine();
        var executionService = new FakeExecutionService(failuresBeforeSuccess: 0);
        await using var serviceProvider = BuildServiceProvider(executionService);
        var pipeline = BuildPipeline(executionEngine, serviceProvider, new ExecutionProjectionQueueOptions
        {
            MaxGlobalQueueSize = 10,
            ProjectionFlushDebounceMs = 0
        });

        // Act
        await pipeline.Registrar.StartAsync(CancellationToken.None);

        try
        {
            // Assert
            Assert.True(executionEngine.HasAllHandlers);
        }
        finally
        {
            await pipeline.Registrar.StopAsync(CancellationToken.None);
            await pipeline.Registrar.StoppedAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// 投影キューだけを起動しても、エンジンの通知ハンドラは登録されないことを確認する（投影が Engine の経路を決めない）。
    /// </summary>
    [Fact]
    public async Task QueueStartAsync_WhenRegistrarNotStarted_RegistersNoEngineHandler()
    {
        // Arrange
        var executionEngine = new FakeExecutionEngine();
        var executionService = new FakeExecutionService(failuresBeforeSuccess: 0);
        await using var serviceProvider = BuildServiceProvider(executionService);
        var pipeline = BuildPipeline(executionEngine, serviceProvider, new ExecutionProjectionQueueOptions
        {
            MaxGlobalQueueSize = 10,
            ProjectionFlushDebounceMs = 0
        });

        // Act
        await pipeline.Queue.StartAsync(CancellationToken.None);

        try
        {
            // Assert
            Assert.False(executionEngine.HasAnyHandler);
        }
        finally
        {
            await pipeline.Queue.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// ハンドラに渡した停止トークンは、登録役と投影キューの StopAsync の後も取り消されず、登録役の StoppedAsync で初めて取り消されることを確認する
    /// （動いている Checkpoint の保存を、投影キューのドレインより先に打ち切らないため）。
    /// </summary>
    [Fact]
    public async Task EngineHandlerRegistration_HandlerToken_IsCancelledOnlyAfterStopped()
    {
        // Arrange
        var executionEngine = new FakeExecutionEngine();
        var executionService = new FakeExecutionService(failuresBeforeSuccess: 0);
        await using var serviceProvider = BuildServiceProvider(executionService);
        var pipeline = BuildPipeline(executionEngine, serviceProvider, new ExecutionProjectionQueueOptions
        {
            MaxGlobalQueueSize = 10,
            ProjectionFlushDebounceMs = 0
        });
        await pipeline.StartAsync(CancellationToken.None);
        await executionEngine.EmitNodeCompletedAsync(Guid.NewGuid());
        var handlerToken = Assert.NotNull(executionService.LastKeepLoadedToken);

        // Act
        await pipeline.Registrar.StopAsync(CancellationToken.None);
        await pipeline.Queue.StopAsync(CancellationToken.None);
        var cancelledBeforeStopped = handlerToken.IsCancellationRequested;
        await pipeline.Registrar.StoppedAsync(CancellationToken.None);

        // Assert
        Assert.False(cancelledBeforeStopped);
        Assert.True(handlerToken.IsCancellationRequested);
    }

    /// <summary>
    /// 登録役の StopAsync で、待機と Fork 展開の通知のハンドラが外れることを確認する。
    /// </summary>
    [Fact]
    public async Task EngineHandlerRegistration_StopAsync_UnregistersEngineHandlers()
    {
        // Arrange
        var executionEngine = new FakeExecutionEngine();
        var executionService = new FakeExecutionService(failuresBeforeSuccess: 0);
        await using var serviceProvider = BuildServiceProvider(executionService);
        var pipeline = BuildPipeline(executionEngine, serviceProvider, new ExecutionProjectionQueueOptions
        {
            MaxGlobalQueueSize = 10,
            ProjectionFlushDebounceMs = 0
        });
        await pipeline.StartAsync(CancellationToken.None);

        // Act
        await pipeline.Registrar.StopAsync(CancellationToken.None);

        // Assert
        Assert.False(executionEngine.HasAnyHandler);
        await pipeline.Queue.StopAsync(CancellationToken.None);
        await pipeline.Registrar.StoppedAsync(CancellationToken.None);
    }

    /// <summary>
    /// Dispose の後に StopAsync が呼ばれても例外にならないことを確認する（WebApplicationFactory の破棄で起きる順序）。
    /// </summary>
    [Fact]
    public async Task StopAsync_AfterDispose_DoesNotThrow()
    {
        // Arrange
        var executionEngine = new FakeExecutionEngine();
        var executionService = new FakeExecutionService(failuresBeforeSuccess: 0);
        await using var serviceProvider = BuildServiceProvider(executionService);
        var pipeline = BuildPipeline(executionEngine, serviceProvider, new ExecutionProjectionQueueOptions
        {
            MaxGlobalQueueSize = 10,
            ProjectionFlushDebounceMs = 0
        });
        await pipeline.StartAsync(CancellationToken.None);
        pipeline.Dispose();

        // Act
        var exception = await Record.ExceptionAsync(() => pipeline.StopAsync(CancellationToken.None));

        // Assert
        Assert.Null(exception);
        Assert.False(executionEngine.HasAnyHandler);
    }

    /// <summary>
    /// グローバルキューが満杯のとき、別 execution の投入がブロックし、スロット解放後に完了することを確認する。
    /// </summary>
    [Fact]
    public async Task EnqueueAsync_WhenGlobalQueueIsFull_BlocksUntilSlotAvailable()
    {
        // Arrange
        var executionIdFirst = Guid.NewGuid();
        var executionIdSecond = Guid.NewGuid();
        var executionIdThird = Guid.NewGuid();
        var executionEngine = new FakeExecutionEngine();
        var executionService = new BlockFirstProjectionUpdateExecutionService();
        await using var serviceProvider = BuildServiceProvider(executionService);
        var pipeline = BuildPipeline(executionEngine, serviceProvider, new ExecutionProjectionQueueOptions
        {
            MaxGlobalQueueSize = 1,
            ProjectionFlushDebounceMs = 0
        });
        await pipeline.StartAsync(CancellationToken.None);

        try
        {
            // Act
            await executionEngine.EmitNodeCompletedAsync(executionIdFirst);
            await executionService.FirstUpdateStarted.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, executionService.UpdateProjectionCallCount);

            await executionEngine.EmitNodeCompletedAsync(executionIdSecond);
            await Task.Delay(50);

            var thirdEnqueue = Task.Run(() => executionEngine.EmitNodeCompletedAsync(executionIdThird));
            var thirdCompletedWithinTimeout = await Task.WhenAny(thirdEnqueue, Task.Delay(200)) == thirdEnqueue;
            Assert.False(thirdCompletedWithinTimeout);

            executionService.ReleaseFirstUpdate();
            await thirdEnqueue;

            using var drainTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await pipeline.DrainAsync(executionIdFirst, drainTimeout.Token);
            await pipeline.DrainAsync(executionIdSecond, drainTimeout.Token);
            await pipeline.DrainAsync(executionIdThird, drainTimeout.Token);

            // Assert
            Assert.True(executionService.UpdateProjectionCallCount >= 3);
        }
        finally
        {
            executionService.ReleaseFirstUpdate();
            await pipeline.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>投影キューが要求する Platform lookup のスタブ。</summary>
    /// <summary>Suspend 通知で PersistCheckpointAndUnload が呼ばれる。</summary>
    [Fact]
    public async Task EmitSuspendAsync_WhenTenantFound_PersistsCheckpointAndUnload()
    {
        // Arrange
        var executionId = Guid.NewGuid();
        var executionEngine = new FakeExecutionEngine();
        var executionService = new FakeExecutionService(failuresBeforeSuccess: 0);
        await using var serviceProvider = BuildServiceProvider(executionService);
        var pipeline = BuildPipeline(executionEngine, serviceProvider, new ExecutionProjectionQueueOptions
        {
            MaxGlobalQueueSize = 10,
            ProjectionFlushDebounceMs = 0
        });
        await pipeline.StartAsync(CancellationToken.None);

        try
        {
            // Act
            await executionEngine.EmitSuspendAsync(executionId.ToString("D"), "wait1");

            // Assert
            Assert.Equal(1, executionService.PersistCheckpointAndUnloadByEngineIdCallCount);
        }
        finally
        {
            await pipeline.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>不正な executionId の Suspend は checkpoint をスキップする。</summary>
    [Fact]
    public async Task EmitSuspendAsync_WhenExecutionIdInvalid_SkipsPersist()
    {
        // Arrange
        var executionEngine = new FakeExecutionEngine();
        var executionService = new FakeExecutionService(failuresBeforeSuccess: 0);
        await using var serviceProvider = BuildServiceProvider(executionService);
        var pipeline = BuildPipeline(executionEngine, serviceProvider, new ExecutionProjectionQueueOptions
        {
            MaxGlobalQueueSize = 10,
            ProjectionFlushDebounceMs = 0
        });
        await pipeline.StartAsync(CancellationToken.None);

        try
        {
            // Act
            await executionEngine.EmitSuspendAsync("not-a-guid", "wait1");

            // Assert
            Assert.Equal(0, executionService.PersistCheckpointAndUnloadByEngineIdCallCount);
        }
        finally
        {
            await pipeline.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>テナントが無い Suspend は checkpoint をスキップする。</summary>
    [Fact]
    public async Task EmitSuspendAsync_WhenTenantMissing_SkipsPersist()
    {
        // Arrange
        var executionId = Guid.NewGuid();
        var executionEngine = new FakeExecutionEngine();
        var executionService = new FakeExecutionService(failuresBeforeSuccess: 0);
        var platform = new StubPlatformDataAccess { TenantToReturn = null };
        await using var serviceProvider = BuildServiceProvider(
            executionService,
            new TenantContextAccessor(),
            platform);
        var pipeline = BuildPipeline(executionEngine, serviceProvider, new ExecutionProjectionQueueOptions
        {
            MaxGlobalQueueSize = 10,
            ProjectionFlushDebounceMs = 0
        });
        await pipeline.StartAsync(CancellationToken.None);

        try
        {
            // Act
            await executionEngine.EmitSuspendAsync(executionId.ToString("D"), "wait1");

            // Assert
            Assert.Equal(0, executionService.PersistCheckpointAndUnloadByEngineIdCallCount);
        }
        finally
        {
            await pipeline.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>ForkExpansion 通知で HostHandler が呼ばれる。</summary>
    [Fact]
    public async Task EmitForkExpansionAsync_WhenTenantFound_InvokesHostHandler()
    {
        // Arrange
        var executionId = Guid.NewGuid();
        var executionEngine = new FakeExecutionEngine();
        var executionService = new FakeExecutionService(failuresBeforeSuccess: 0);
        var forkHandler = new RecordingForkExpansionHostHandler();
        await using var serviceProvider = BuildServiceProvider(executionService, forkHandler: forkHandler);
        var pipeline = BuildPipeline(executionEngine, serviceProvider, new ExecutionProjectionQueueOptions
        {
            MaxGlobalQueueSize = 10,
            ProjectionFlushDebounceMs = 0
        });
        await pipeline.StartAsync(CancellationToken.None);

        try
        {
            // Act
            await executionEngine.EmitForkExpansionAsync(new ForkExpansionEvent(
                executionId.ToString("D"),
                "fork1",
                "n1",
                [new ForkBranchExpansionPlan("branchA", null)],
                WorkflowInput: null,
                ParentContext: new ForkParentContext(null, null, executionId.ToString("D"))));

            // Assert
            Assert.Equal(1, forkHandler.HandleCallCount);
        }
        finally
        {
            await pipeline.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>不正な executionId の ForkExpansion は HostHandler を呼ばない。</summary>
    [Fact]
    public async Task EmitForkExpansionAsync_WhenExecutionIdInvalid_SkipsHandler()
    {
        // Arrange
        var executionEngine = new FakeExecutionEngine();
        var executionService = new FakeExecutionService(failuresBeforeSuccess: 0);
        var forkHandler = new RecordingForkExpansionHostHandler();
        await using var serviceProvider = BuildServiceProvider(executionService, forkHandler: forkHandler);
        var pipeline = BuildPipeline(executionEngine, serviceProvider, new ExecutionProjectionQueueOptions
        {
            MaxGlobalQueueSize = 10,
            ProjectionFlushDebounceMs = 0
        });
        await pipeline.StartAsync(CancellationToken.None);

        try
        {
            // Act
            await executionEngine.EmitForkExpansionAsync(new ForkExpansionEvent(
                "bad-id",
                "fork1",
                "n1",
                [new ForkBranchExpansionPlan("branchA", null)],
                WorkflowInput: null,
                ParentContext: new ForkParentContext(null, null, "bad-id")));

            // Assert
            Assert.Equal(0, forkHandler.HandleCallCount);
        }
        finally
        {
            await pipeline.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>テナント欠落の ForkExpansion は HostHandler を呼ばず、展開できたことにせずに例外にする。</summary>
    [Fact]
    public async Task EmitForkExpansionAsync_WhenTenantMissing_ThrowsWithoutHandler()
    {
        // Arrange
        var executionId = Guid.NewGuid();
        var executionEngine = new FakeExecutionEngine();
        var executionService = new FakeExecutionService(failuresBeforeSuccess: 0);
        var forkHandler = new RecordingForkExpansionHostHandler();
        var platform = new StubPlatformDataAccess { TenantToReturn = null };
        await using var serviceProvider = BuildServiceProvider(
            executionService,
            new TenantContextAccessor(),
            platform,
            forkHandler);
        var pipeline = BuildPipeline(executionEngine, serviceProvider, new ExecutionProjectionQueueOptions
        {
            MaxGlobalQueueSize = 10,
            ProjectionFlushDebounceMs = 0
        });
        await pipeline.StartAsync(CancellationToken.None);

        try
        {
            // Act
            var exception = await Record.ExceptionAsync(() => executionEngine.EmitForkExpansionAsync(new ForkExpansionEvent(
                executionId.ToString("D"),
                "fork1",
                "n1",
                [new ForkBranchExpansionPlan("branchA", null)],
                WorkflowInput: null,
                ParentContext: new ForkParentContext(null, null, executionId.ToString("D")))));

            // Assert
            Assert.IsType<ExecutionOwnershipLostException>(exception);
            Assert.Equal(0, forkHandler.HandleCallCount);
        }
        finally
        {
            await pipeline.StopAsync(CancellationToken.None);
        }
    }

    private sealed class RecordingForkExpansionHostHandler : IForkExpansionHostHandler
    {
        public int HandleCallCount { get; private set; }

        public Task HandleAsync(ForkExpansionEvent evt, CancellationToken ct)
        {
            HandleCallCount += 1;
            return Task.CompletedTask;
        }
    }

    private sealed class StubPlatformDataAccess : IPlatformDataAccess
    {
        public ExecutionTenantLookup? TenantToReturn { get; set; } = new(
            TestTenantIds.T1TenantId,
            "t1",
            TenantLifecycle.Active);

        public Task<ExecutionTenantLookup?> FindExecutionTenantAsync(Guid executionId, CancellationToken cancellationToken) =>
            Task.FromResult(TenantToReturn);

        public Task<TenantRow?> FindTenantByKeyAsync(string tenantKey, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<TenantRow?> FindTenantByIdAsync(Guid tenantId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<TenantRow>> ListActiveTenantsAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<TenantLimitOverride>> ListTenantLimitOverridesAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<LoginCredentialLookup?> FindLoginCredentialAsync(string tenantKey, string username, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<LoginCredentialLookup?> FindUserPrincipalAsync(Guid tenantId, Guid principalId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> TryUpdateUserPasswordHashAsync(
            Guid tenantId,
            Guid userId,
            string passwordHash,
            AuditRecord auditRecord,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ApiKeyCredentialLookup?> FindApiKeyCredentialAsync(string keyPrefix, string keyHash, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task TouchApiKeyLastUsedAsync(Guid apiKeyId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task EnsureDefaultTenantAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task EnsurePermissionCatalogAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> IsTenantAdminAsync(Guid principalId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<string>> ExpandPrincipalPermissionKeysAsync(Guid principalId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<PrincipalRow?> FindPrincipalAsync(Guid principalId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<GroupSnapshot>> GetGroupSnapshotsForPrincipalAsync(Guid principalId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private static ServiceProvider BuildServiceProvider(
        IExecutionService executionService,
        IForkExpansionHostHandler? forkHandler = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ITenantContextAccessor, TenantContextAccessor>();
        services.AddSingleton<IPlatformDataAccess, StubPlatformDataAccess>();
        services.AddScoped<IExecutionService>(_ => executionService);
        services.AddScoped<IForkExpansionHostHandler>(_ => forkHandler ?? new RecordingForkExpansionHostHandler());
        return services.BuildServiceProvider();
    }

    private static ServiceProvider BuildServiceProvider(
        IExecutionService executionService,
        ITenantContextAccessor tenantContextAccessor,
        IPlatformDataAccess platformDataAccess,
        IForkExpansionHostHandler? forkHandler = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(tenantContextAccessor);
        services.AddSingleton(platformDataAccess);
        services.AddScoped<IExecutionService>(_ => executionService);
        services.AddScoped<IForkExpansionHostHandler>(_ => forkHandler ?? new RecordingForkExpansionHostHandler());
        return services.BuildServiceProvider();
    }

    private static ProjectionPipeline BuildPipeline(
        IExecutionEngine executionEngine,
        ServiceProvider serviceProvider,
        ExecutionProjectionQueueOptions options)
    {
        var scopeFactory = serviceProvider.GetRequiredService<IServiceScopeFactory>();
        var queue = new ExecutionProjectionUpdateQueueService(
            scopeFactory,
            Options.Create(options),
            NullLogger<ExecutionProjectionUpdateQueueService>.Instance);
        var registrar = new EngineHandlerRegistrationService(
            scopeFactory,
            executionEngine,
            queue,
            new ExecutionOwnershipTracker(),
            TimeProvider.System,
            NullLogger<EngineHandlerRegistrationService>.Instance);
        return new ProjectionPipeline(queue, registrar);
    }

    /// <summary>
    /// 投影キューと登録役を、ホストと同じ順で起動・停止する組。
    /// 起動は投影キュー → 登録役、停止は登録役 → 投影キュー → 登録役の停止後の処理（ハンドラの停止トークンの取り消し）。
    /// </summary>
    private sealed class ProjectionPipeline(
        ExecutionProjectionUpdateQueueService projectionQueue,
        EngineHandlerRegistrationService handlerRegistration) : IDisposable
    {
        public ExecutionProjectionUpdateQueueService Queue => projectionQueue;

        public EngineHandlerRegistrationService Registrar => handlerRegistration;

        public async Task StartAsync(CancellationToken ct)
        {
            await projectionQueue.StartAsync(ct);
            await handlerRegistration.StartAsync(ct);
        }

        public async Task StopAsync(CancellationToken ct)
        {
            await handlerRegistration.StopAsync(ct);
            await projectionQueue.StopAsync(ct);
            await handlerRegistration.StoppedAsync(ct);
        }

        public Task DrainAsync(Guid executionId, CancellationToken ct) => projectionQueue.DrainAsync(executionId, ct);

        public void Dispose()
        {
            handlerRegistration.Dispose();
            projectionQueue.Dispose();
        }
    }
}
