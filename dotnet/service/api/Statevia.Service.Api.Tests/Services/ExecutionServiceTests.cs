using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Statevia.Core.Application.Configuration;
using Statevia.Core.Application.Contracts.Auditing;
using Statevia.Core.Application.Services;
using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Engine;
using Statevia.Core.Engine.FSM;
using Statevia.Infrastructure.Persistence;
using Statevia.Infrastructure.Persistence.Repositories;
using Statevia.Service.Api.Hosting;
using Statevia.Service.Api.Tests.Infrastructure;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Statevia.Service.Api.Tests.Services;

public sealed class ExecutionServiceTests
{
    private static readonly IOptions<EventDeliveryRetryOptions> DefaultEventDeliveryRetryOptions = Microsoft.Extensions.Options.Options.Create(
        new EventDeliveryRetryOptions
        {
            MaxAttempts = 3,
            BaseDelayMs = 0,
            MaxDelayMs = 1,
            Jitter = false,
            MaxTotalBackoffMs = 10_000
        });

    private static IHttpContextAccessor UnitTestHttpContextAccessor(string traceId = "trace-unit-test")
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Items[RequestLogContext.TraceIdItemKey] = traceId;
        return new HttpContextAccessor { HttpContext = httpContext };
    }

    private sealed class FixedCorrelationIdAccessor(string correlationId = "trace-unit-test") : ICorrelationIdAccessor
    {
        public string GetCorrelationId() => correlationId;
    }

    private sealed class FixedIdGenerator : IIdGenerator
    {
        private readonly Guid _id;
        public FixedIdGenerator(Guid id) => _id = id;
        public Guid NewSequentialGuid() => _id;
        public Guid NewRandomGuid() => _id;
    }

    private sealed class DummyExecutorFactory : IStateExecutorFactory
    {
        public IStateExecutor? GetExecutor(string stateName) => null;
    }

    private sealed class FakeDisplayIdService : IDisplayIdService, IDisplayIdWriteService
    {
        public Guid? ResolveResultDefinition { get; set; }
        public Guid? ResolveResultExecution { get; set; }
        public string? AllocateResultWorkflow { get; set; } = "WF-DISP-1";
        public string? GetDisplayIdResult { get; set; }

        public Task<string> AllocateAsync(ICoreUnitOfWork uow, string kind, Guid uuid, CancellationToken ct = default)
        {
            _ = uow;
            return Task.FromResult(AllocateResultWorkflow ?? uuid.ToString("D"));
        }

        public async Task<Guid?> ResolveAsync(string kind, string idOrUuid, CancellationToken ct = default)
        {
            await Task.Yield(); // async boundary for coverage
            return kind switch
            {
                "definition" => ResolveResultDefinition,
                "execution" => ResolveResultExecution,
                _ => null
            };
        }

        public async Task<string?> GetDisplayIdAsync(string kind, string idOrUuid, CancellationToken ct = default)
        {
            await Task.Yield(); // async boundary for coverage
            return GetDisplayIdResult;
        }

        public Task<IReadOnlyDictionary<Guid, string>> GetDisplayIdsAsync(string kind, IEnumerable<Guid> resourceIds, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeExecutionEngine : IExecutionEngine
    {
        public ExecutionSnapshot? SnapshotToReturn { get; set; }
        public string GraphJsonToReturn { get; set; } = "{\"nodes\":[]}";
        public bool StartCalled { get; private set; }
        public object? LastInput { get; private set; }
        public ForkBranchStart? LastForkBranch { get; private set; }
        public string? LastEngineId { get; private set; }
        public CompiledWorkflowDefinition? LastDefinition { get; private set; }

        public bool CancelCalled { get; private set; }
        public string? PublishEventLastExecutionId { get; private set; }
        public string? PublishEventLastName { get; private set; }
        public Guid? PublishEventLastClientEventId { get; private set; }
        public Guid? CancelAsyncLastClientEventId { get; private set; }

        public string? ResumeWaitNodeLastExecutionId { get; private set; }
        public string? ResumeWaitNodeLastNodeId { get; private set; }
        public string? ResumeWaitNodeLastEventName { get; private set; }

        /// <summary>設定時、一致する <c>clientEventId</c> の Publish で <see cref="ApplyResult.AlreadyApplied"/> を返す。</summary>
        public Guid? PublishAlreadyAppliedWhenClientEventIdEquals { get; set; }

        /// <summary>設定時、一致する <c>clientEventId</c> の Cancel で <see cref="ApplyResult.AlreadyApplied"/> を返す。</summary>
        public Guid? CancelAlreadyAppliedWhenClientEventIdEquals { get; set; }

        public string Start(
            CompiledWorkflowDefinition definition,
            string? executionId = null,
            object? input = null,
            string? initialState = null,
            ForkBranchStart? forkBranch = null)
        {
            StartCalled = true;
            LastDefinition = definition;
            LastInput = input;
            LastForkBranch = forkBranch;
            var resolvedId = executionId ?? "generated";
            LastEngineId = resolvedId;
            // 実 Engine 同様、Start 後は投影可能な Running スナップショットを返す。
            SnapshotToReturn ??= new ExecutionSnapshot
            {
                ExecutionId = resolvedId,
                WorkflowName = definition.Name,
                ActiveStates = string.IsNullOrWhiteSpace(initialState)
                    ? Array.Empty<string>()
                    : [initialState],
                IsCompleted = false,
                IsCancelled = false,
                IsFailed = false
            };
            return resolvedId;
        }

        /// <summary>設定時、PublishEvent(executionId, name, clientEventId) がこの例外を投げる。</summary>
        public Exception? PublishEventExceptionToThrow { get; set; }

        /// <summary>設定時、ResumeWaitNode がこの例外を投げる。</summary>
        public Exception? ResumeWaitNodeExceptionToThrow { get; set; }

        public void ResumeWaitNode(string executionId, string nodeId, string eventName)
        {
            if (ResumeWaitNodeExceptionToThrow is { } resumeEx)
                throw resumeEx;

            ResumeWaitNodeLastExecutionId = executionId;
            ResumeWaitNodeLastNodeId = nodeId;
            ResumeWaitNodeLastEventName = eventName;
            OnResumeWaitNode?.Invoke();
        }

        /// <summary>設定時、<see cref="ResumeWaitNode"/> の最後に呼ぶ（再開の後に実行が進んだ状態を作る）。</summary>
        public Action? OnResumeWaitNode { get; set; }

        public void PublishEvent(string executionId, string eventName)
        {
            PublishEventLastExecutionId = executionId;
            PublishEventLastName = eventName;
            PublishEventLastClientEventId = null;
        }

        public ApplyResult PublishEvent(string executionId, string eventName, Guid clientEventId)
        {
            if (PublishEventExceptionToThrow is { } publishEx)
                throw publishEx;

            PublishEventLastExecutionId = executionId;
            PublishEventLastName = eventName;
            PublishEventLastClientEventId = clientEventId;
            if (PublishAlreadyAppliedWhenClientEventIdEquals is { } publishDup && publishDup == clientEventId)
                return ApplyResult.AlreadyApplied;

            return ApplyResult.Applied;
        }

        public Task CancelAsync(string executionId)
        {
            CancelCalled = true;
            RuntimeCallOrder.Add("Cancel");
            MarkCancelled();
            CancelAsyncLastClientEventId = null;
            return Task.CompletedTask;
        }

        public Task<ApplyResult> CancelAsync(string executionId, Guid clientEventId)
        {
            CancelCalled = true;
            CancelAsyncLastClientEventId = clientEventId;
            if (CancelAlreadyAppliedWhenClientEventIdEquals is { } cancelDup && cancelDup == clientEventId)
                return Task.FromResult(ApplyResult.AlreadyApplied);

            MarkCancelled();
            return Task.FromResult(ApplyResult.Applied);
        }

        /// <summary>実 Engine と同じく、動いている実行だけを取り消し済みにする。</summary>
        private void MarkCancelled()
        {
            if (SnapshotToReturn is { IsTerminal: false } running)
            {
                SnapshotToReturn = new ExecutionSnapshot
                {
                    ExecutionId = running.ExecutionId,
                    WorkflowName = running.WorkflowName,
                    ActiveStates = [],
                    IsCompleted = false,
                    IsCancelled = true,
                    IsFailed = false
                };
            }
        }

        /// <summary>指定時は <see cref="GetSnapshot"/> がこの順で返す。尽きたら <see cref="SnapshotToReturn"/>。</summary>
        public Queue<ExecutionSnapshot?> SnapshotReads { get; } = new();

        public ExecutionSnapshot? GetSnapshot(string executionId) =>
            SnapshotReads.Count > 0 ? SnapshotReads.Dequeue() : SnapshotToReturn;

        public string ExportExecutionGraph(string executionId) => GraphJsonToReturn;

        /// <summary>ステップの保存の途中か。<see cref="WaitForIdleAsync"/> で待つと保存が終わる。</summary>
        public bool IsSavingStep { get; set; }

        /// <summary>保存の終わりを待つ上限を過ぎても、保存が終わらないことにするか。</summary>
        public bool IsStepSaveStuck { get; set; }

        /// <summary>実 Engine と同じく、動いている Action が終わるまで戻らない。</summary>
        public async Task WaitForIdleAsync(string executionId, CancellationToken cancellationToken = default)
        {
            if (IsStepSaveStuck)
                throw new OperationCanceledException("The step save did not finish in time.");

            IsSavingStep = false;
            while (ExecutionOwnershipService.HasRunningNonWaitNodes(GraphJsonToReturn))
                await Task.Delay(TimeSpan.FromMilliseconds(10), cancellationToken);
        }

        /// <summary>実 Engine と同じく、終端でなく Action が動いている間は戻らない。</summary>
        public Task WaitForSettledAsync(string executionId, CancellationToken cancellationToken = default) =>
            IsSavingStep ? Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken) :
            SnapshotToReturn is { IsTerminal: false }
            && ExecutionOwnershipService.HasRunningNonWaitNodes(GraphJsonToReturn)
                ? Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken)
                : Task.CompletedTask;

        public void SetCheckpointSink(ICheckpointSink? sink)
        {
            // no-op for tests
        }

        public void SetForkExpansionHandler(Func<ForkExpansionEvent, Task>? handler)
        {
            // no-op for tests
        }

        public void CompletePhysicalJoin(
            string executionId,
            string joinStateName,
            IReadOnlyDictionary<string, object?> branchOutputs,
            IReadOnlyList<PhysicalJoinContextFragment>? contextMerges = null)
        {
            Interlocked.Increment(ref _completePhysicalJoinCalls);
            if (GraphJsonAfterPhysicalJoin is not null)
                GraphJsonToReturn = GraphJsonAfterPhysicalJoin;
            OnCompletePhysicalJoin?.Invoke();
        }

        /// <summary>設定時、<see cref="CompletePhysicalJoin"/> の最後に呼ぶ（合流の後に親が進んだ状態を作る）。</summary>
        public Action? OnCompletePhysicalJoin { get; set; }

        /// <summary><see cref="CompletePhysicalJoinCalls"/> の値。並行に呼ばれるので <see cref="Interlocked"/> で数える。</summary>
        private int _completePhysicalJoinCalls;

        /// <summary><see cref="CompletePhysicalJoin"/> が呼ばれた回数。</summary>
        public int CompletePhysicalJoinCalls => Volatile.Read(ref _completePhysicalJoinCalls);

        /// <summary>設定時、<see cref="CompletePhysicalJoin"/> の後に <see cref="ExportExecutionGraph"/> がこの値を返す。</summary>
        public string? GraphJsonAfterPhysicalJoin { get; set; }

        /// <summary>設定時、<see cref="ExportCheckpoint"/> がこの値を返す。</summary>
        public ExecutionRuntimeCheckpoint? CheckpointToExport { get; set; }

        /// <summary>指定時は <see cref="ExportCheckpoint"/> がこの順で返す。尽きたら <see cref="CheckpointToExport"/>。</summary>
        public Queue<ExecutionRuntimeCheckpoint?> CheckpointReads { get; } = new();

        /// <summary>設定時、<see cref="Unload"/> がこの例外を投げる。</summary>
        public Exception? UnloadExceptionToThrow { get; set; }

        /// <summary>Restore・Cancel・Run が呼ばれた順。</summary>
        public List<string> RuntimeCallOrder { get; } = [];

        /// <summary><see cref="Restore"/> が呼ばれた回数。</summary>
        public int RestoreCalls { get; private set; }

        public ExecutionRuntimeCheckpoint? ExportCheckpoint(string executionId) =>
            CheckpointReads.Count > 0 ? CheckpointReads.Dequeue() : CheckpointToExport ?? BuildCheckpointOrNull(executionId);

        /// <summary>実 Engine は載っている実行の断面を必ず返すので、載っていれば、指定が無くても状態とグラフの待機から作って返す。</summary>
        private ExecutionRuntimeCheckpoint? BuildCheckpointOrNull(string executionId) =>
            SnapshotToReturn is { } snapshot
                ? CreateMinimalCheckpoint(
                    executionId,
                    (snapshot.IsCompleted, snapshot.IsCancelled, snapshot.IsFailed),
                    ReadPendingWaits(GraphJsonToReturn))
                : null;

        private static List<CheckpointPendingWait> ReadPendingWaits(string graphJson)
        {
            using var graph = JsonDocument.Parse(graphJson);
            return graph.RootElement.TryGetProperty("nodes", out var nodes)
                ? [.. nodes.EnumerateArray()
                    .Where(node => node.TryGetProperty("nodeType", out var type)
                        && type.GetString() == "Wait"
                        && !(node.TryGetProperty("completedAt", out var completedAt) && completedAt.ValueKind is JsonValueKind.String))
                    .Select(node => new CheckpointPendingWait
                    {
                        NodeId = node.GetProperty("nodeId").GetString()!,
                        NodeName = node.TryGetProperty("nodeName", out var name) ? name.GetString()! : "wait",
                        AllowedEvents = node.TryGetProperty("allowedEvents", out var events)
                            ? [.. events.EnumerateArray().Select(item => item.GetString()!)]
                            : []
                    })]
                : [];
        }

        public void Restore(string executionId, CompiledWorkflowDefinition definition, ExecutionRuntimeCheckpoint checkpoint)
        {
            _ = definition;
            _ = checkpoint;
            RestoreCalls += 1;
            RuntimeCallOrder.Add("Restore");
            SnapshotToReturn ??= new ExecutionSnapshot
            {
                ExecutionId = checkpoint.ExecutionId,
                WorkflowName = checkpoint.DefinitionName,
                ActiveStates = checkpoint.ActiveStates,
                IsCompleted = checkpoint.IsCompleted,
                IsCancelled = checkpoint.IsCancelled,
                IsFailed = checkpoint.IsFailed
            };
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
            _ = executionId;
            LastDeliveryPolicy = deliveryPolicy;
            RunCalls += 1;
            RuntimeCallOrder.Add("Run");
        }

        /// <summary>最後の <see cref="Run"/> に渡された配送ポリシーの引き方。</summary>
        public Func<string, ActionDeliveryPolicy>? LastDeliveryPolicy { get; private set; }

        /// <summary><see cref="Run"/> が呼ばれた回数。</summary>
        public int RunCalls { get; private set; }

        public Task ParkAsync(string executionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public void Abort(string executionId)
        {
            _ = executionId;
            AbortCalls += 1;
        }

        /// <summary><see cref="Abort"/> が呼ばれた回数。</summary>
        public int AbortCalls { get; private set; }

        /// <summary><see cref="Unload"/> が呼ばれた回数。</summary>
        public int UnloadCalls { get; private set; }

        public bool Unload(string executionId)
        {
            if (UnloadExceptionToThrow is { } unloadEx)
                throw unloadEx;

            UnloadCalls += 1;
            SnapshotToReturn = null;
            return true;
        }

        public bool HasPendingWait(string executionId) =>
            SnapshotToReturn is { IsTerminal: false } && ReadPendingWaits(GraphJsonToReturn).Count > 0;

        /// <summary>設定時、<see cref="TryUnloadParked"/> が判定の前に 1 回だけ呼ぶ（降ろす直前に再開や Cancel が入った状態を作る）。</summary>
        public Action? BeforeTryUnloadParked { get; set; }

        /// <summary>設定時、<see cref="TryUnloadParked"/> がこの順で返す。尽きたらグラフから決める。</summary>
        public Queue<ParkedUnloadResult> ParkedUnloadResults { get; } = new();

        /// <summary>実 Engine と同じく、終端でなく、未完了のノードが待機だけなら降ろす。</summary>
        public ParkedUnloadResult TryUnloadParked(string executionId)
        {
            var before = BeforeTryUnloadParked;
            BeforeTryUnloadParked = null;
            before?.Invoke();
            if (ParkedUnloadResults.TryDequeue(out var configured) && configured is not ParkedUnloadResult.Unloaded)
                return configured;
            if (SnapshotToReturn is null)
                return ParkedUnloadResult.Unloaded;
            if (SnapshotToReturn.IsTerminal || HasOpenAction(GraphJsonToReturn))
                return ParkedUnloadResult.NotParked;

            Unload(executionId);
            return ParkedUnloadResult.Unloaded;
        }

        private static bool HasOpenAction(string graphJson)
        {
            using var graph = JsonDocument.Parse(graphJson);
            return graph.RootElement.TryGetProperty("nodes", out var nodes)
                && nodes.EnumerateArray().Any(node =>
                    node.GetProperty("nodeType").GetString() != "Wait"
                    && !(node.TryGetProperty("completedAt", out var completedAt) && completedAt.ValueKind is JsonValueKind.String));
        }
    }

    private sealed class FakeProjectionUpdateQueue : IExecutionProjectionUpdateQueue
    {
        public int EnqueueCalls { get; private set; }
        public Guid? LastEnqueueExecutionId { get; private set; }

        /// <summary>積むときに呼ぶ。積む途中の取り消しに使う。</summary>
        public Action? OnEnqueue { get; init; }

        public Task EnqueueAsync(Guid executionId, CancellationToken ct)
        {
            EnqueueCalls += 1;
            LastEnqueueExecutionId = executionId;
            OnEnqueue?.Invoke();
            return ct.IsCancellationRequested ? Task.FromCanceled(ct) : Task.CompletedTask;
        }

    }

    private sealed class FakeEventDeliveryDedupRepository : IEventDeliveryDedupRepository
    {
        private readonly ConcurrentDictionary<(Guid TenantId, Guid ExecutionId, Guid ClientEventId), EventDeliveryDedupRow> _rows = new();

        /// <summary>テスト用: 既存行を投入する。</summary>
        public void SeedRow(EventDeliveryDedupRow row) =>
            _rows[(row.TenantId, row.ExecutionId, row.ClientEventId)] = Clone(row);

        public Task<EventDeliveryDedupRow?> FindAsync(
            ICoreUnitOfWork uow,
            Guid tenantId,
            Guid executionId,
            Guid clientEventId,
            CancellationToken cancellationToken)
        {
            _ = uow;
            return Task.FromResult(_rows.TryGetValue((tenantId, executionId, clientEventId), out var row) ? Clone(row) : null);
        }

        public Task AddAsync(ICoreUnitOfWork uow, EventDeliveryDedupRow row, CancellationToken cancellationToken)
        {
            _ = uow;
            var key = (row.TenantId, row.ExecutionId, row.ClientEventId);
            if (!_rows.TryAdd(key, Clone(row)))
            {
                var inner = new PostgresException(
                    messageText: "duplicate key value violates unique constraint",
                    severity: "ERROR",
                    invariantSeverity: "ERROR",
                    sqlState: "23505");
                throw new DbUpdateException("duplicate key", inner);
            }

            return Task.CompletedTask;
        }

        public Task<bool> TryUpdateStatusAsync(
            ICoreUnitOfWork uow,
            Guid tenantId,
            Guid executionId,
            Guid clientEventId,
            EventDeliveryDedupStatusUpdate update,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(update);
            var key = (tenantId, executionId, clientEventId);
            if (!_rows.TryGetValue(key, out var row))
                return Task.FromResult(false);

            row.Status = update.Status;
            row.UpdatedAt = update.UtcNow;
            row.AppliedAt = update.AppliedAt;
            row.ErrorCode = update.ErrorCode;
            return Task.FromResult(true);
        }

        private static EventDeliveryDedupRow Clone(EventDeliveryDedupRow r) => new()
        {
            TenantId = r.TenantId,
            ExecutionId = r.ExecutionId,
            ClientEventId = r.ClientEventId,
            BatchId = r.BatchId,
            Status = r.Status,
            AcceptedAt = r.AcceptedAt,
            AppliedAt = r.AppliedAt,
            ErrorCode = r.ErrorCode,
            UpdatedAt = r.UpdatedAt
        };
    }

    /// <summary>先頭 N 回の <see cref="IEventDeliveryDedupRepository.InsertReceivedAsync"/> のみ例外を投げ、以降は通常の fake に委譲する。</summary>
    private sealed class FlakyThenSuccessEventDeliveryDedupRepository : IEventDeliveryDedupRepository
    {
        private readonly FakeEventDeliveryDedupRepository _inner = new();
        private readonly int _transientFailuresBeforeSuccess;
        private readonly Exception _transientFailure;

        public FlakyThenSuccessEventDeliveryDedupRepository(int transientFailuresBeforeSuccess, Exception transientFailure)
        {
            _transientFailuresBeforeSuccess = transientFailuresBeforeSuccess;
            _transientFailure = transientFailure;
        }

        /// <summary><see cref="InsertReceivedAsync"/> が呼ばれた累計回数。</summary>
        public int InsertReceivedCallCount { get; private set; }

        public Task<EventDeliveryDedupRow?> FindAsync(
            ICoreUnitOfWork uow,
            Guid tenantId,
            Guid executionId,
            Guid clientEventId,
            CancellationToken cancellationToken) =>
            _inner.FindAsync(uow, tenantId, executionId, clientEventId, cancellationToken);

        public Task AddAsync(ICoreUnitOfWork uow, EventDeliveryDedupRow row, CancellationToken cancellationToken)
        {
            InsertReceivedCallCount++;
            if (InsertReceivedCallCount <= _transientFailuresBeforeSuccess)
                throw _transientFailure;

            return _inner.AddAsync(uow, row, cancellationToken);
        }

        public Task<bool> TryUpdateStatusAsync(
            ICoreUnitOfWork uow,
            Guid tenantId,
            Guid executionId,
            Guid clientEventId,
            EventDeliveryDedupStatusUpdate update,
            CancellationToken cancellationToken) =>
            _inner.TryUpdateStatusAsync(
                uow,
                tenantId,
                executionId,
                clientEventId,
                update,
                cancellationToken);
    }

    private sealed class FakeCommandDedupService : ICommandDedupService
    {
        private readonly CommandDedupKey? _keyToReturn;
        public string? LastRequestHash { get; private set; }
        public string? LastEndpoint { get; private set; }

        public FakeCommandDedupService(CommandDedupKey? keyToReturn) => _keyToReturn = keyToReturn;

        public CommandDedupKey? Create(string tenantKey, string? idempotencyKey, string method, string path, string? requestHash = null)
        {
            LastRequestHash = requestHash;
            LastEndpoint = $"{method} {path}".Trim();
            return _keyToReturn;
        }
    }

    private sealed class FakeCommandDedupRepository : ICommandDedupRepository
    {
        public CommandDedupRow? NextFindValid { get; set; }

        /// <summary>非 null のとき、記録のキーで引いた結果を <see cref="NextFindValid"/> の代わりに返す。</summary>
        public Func<string, CommandDedupRow?>? FindValidByKey { get; set; }

        /// <summary>非 null のとき <see cref="FindValidConflictingRequestHashAsync"/> がこれを返す。</summary>
        public CommandDedupRow? NextConflictingRow { get; set; }

        public List<CommandDedupRow> SavedRows { get; } = [];

        public async Task<CommandDedupRow?> FindValidAsync(ICoreUnitOfWork uow, string dedupKey, DateTime utcNow, CancellationToken ct)
        {
            _ = uow;
            await Task.Yield(); // async boundary for coverage
            return FindValidByKey is null ? NextFindValid : FindValidByKey(dedupKey);
        }

        public async Task<CommandDedupRow?> FindValidConflictingRequestHashAsync(
            ICoreUnitOfWork uow,
            string tenantKey,
            string endpoint,
            string idempotencyKey,
            string requestHash,
            DateTime utcNow,
            CancellationToken ct)
        {
            _ = uow;
            await Task.Yield();
            return NextConflictingRow;
        }

        /// <summary>非 null のとき <see cref="SaveAsync"/> がこの例外を投げる（同じキーの同時の要求で一意制約に当たった場面）。</summary>
        public Exception? SaveException { get; set; }

        /// <summary><see cref="SaveAsync"/> の最初に呼ぶ処理（同時の要求が先にコミットした場面を作る）。</summary>
        public Action? OnSave { get; set; }

        public async Task SaveAsync(ICoreUnitOfWork uow, CommandDedupRow row, CancellationToken ct)
        {
            _ = uow;
            OnSave?.Invoke();
            if (SaveException is not null)
                throw SaveException;
            SavedRows.Add(row);
            await Task.Yield(); // async boundary for coverage
        }

        public Task<int> DeleteExpiredAsync(ICoreUnitOfWork uow, DateTime utcNow, int limit, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class FakeExecutionRepository : IExecutionRepository
    {
        public ExecutionRow? ByIdResult { get; set; }
        public ExecutionGraphSnapshotRow? SnapshotByExecutionId { get; set; }
        public int GetByIdCalls { get; private set; }
        public Action<ExecutionRow, int>? OnGetById { get; set; }

        public List<(ExecutionRow Execution, ExecutionGraphSnapshotRow Snapshot)> Added { get; } = [];
        public List<(Guid ExecutionId, string Status, string GraphJson)> Updates { get; } = [];

        /// <summary>設定時、Running の書き込みは「既に終端」として何も書かずに false を返す。</summary>
        public bool RejectRunningUpdates { get; set; }

        public (int TotalCount, List<(ExecutionRow Execution, string? DisplayId, bool Waiting)> Items) ListWithDisplayIdsPageResult { get; set; } = (0, []);

        /// <summary><see cref="IExecutionRepository.ListWithDisplayIdsPageAsync"/> の呼び出し回数。</summary>
        public int ListWithDisplayIdsPageCalls { get; private set; }

        public async Task<ExecutionRow?> GetByIdAsync(ICoreUnitOfWork uow, Guid tenantId, Guid executionId, CancellationToken ct)
        {
            _ = uow;
            await Task.Yield(); // async boundary for coverage
            GetByIdCalls++;
            if (ByIdResult is not null)
                OnGetById?.Invoke(ByIdResult, GetByIdCalls);
            return ByIdResult;
        }

        public Task<ExecutionRow?> GetByExecutionIdAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct) =>
            GetByIdAsync(uow, Guid.Empty, executionId, ct);

        /// <inheritdoc cref="IExecutionRepository.ListWithDisplayIdsPageAsync" />
        async Task<(int TotalCount, List<(ExecutionRow Execution, string? DisplayId, bool Waiting)> Items)> IExecutionRepository.ListWithDisplayIdsPageAsync(
            ICoreUnitOfWork uow,
            Guid tenantId,
            Guid principalId,
            ExecutionListPageQuery query,
            CancellationToken ct)
        {
            _ = uow;
            _ = tenantId;
            _ = principalId;
            _ = query;
            await Task.Yield(); // async boundary for coverage
            ListWithDisplayIdsPageCalls++;
            return ListWithDisplayIdsPageResult;
        }

        public async Task AddExecutionAndSnapshotAsync(
            ICoreUnitOfWork uow,
            ExecutionRow execution,
            ExecutionGraphSnapshotRow snapshot,
            CancellationToken ct)
        {
            _ = uow;
            Added.Add((execution, snapshot));
            await Task.Yield(); // async boundary for coverage
        }

        public async Task<ExecutionGraphSnapshotRow?> GetSnapshotByExecutionIdAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct)
        {
            _ = uow;
            await Task.Yield(); // async boundary for coverage
            return SnapshotByExecutionId;
        }


        public string? ExecutionStatus { get; set; }


        public Task<string?> TryGetExecutionStatusByExecutionIdAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct) =>
            Task.FromResult(ExecutionStatus);

        public Task<bool> TryMarkRunningAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct)
        {
            _ = uow;
            _ = ct;
            if (ByIdResult is null || ByIdResult.ExecutionId != executionId)
                return Task.FromResult(false);

            BeforeLock?.Invoke(ByIdResult);
            if (RejectRunningUpdates || ExecutionProjectionStatuses.IsTerminal(ByIdResult.Status))
                return Task.FromResult(false);

            Updates.Add((executionId, ExecutionProjectionStatuses.Running, string.Empty));
            ByIdResult.Status = ExecutionProjectionStatuses.Running;
            return Task.FromResult(true);
        }

        public Task WriteTerminalStatusAndGraphAsync(
            ICoreUnitOfWork uow,
            Guid executionId,
            string status,
            string graphJson,
            CancellationToken ct)
        {
            _ = uow;
            _ = ct;
            Updates.Add((executionId, status, graphJson));
            if (ByIdResult is not null && ByIdResult.ExecutionId == executionId)
            {
                ByIdResult.Status = status;
                ByIdResult.CancelRequested |= status == ExecutionProjectionStatuses.Cancelled;
            }

            return Task.CompletedTask;
        }

        /// <summary>
        /// 設定すると <see cref="TryLockActiveAsync"/> と <see cref="LockAndGetStatusAsync"/> の直前に呼ぶ
        /// （判定のあとに Cancel が届いた場面や、実行が終端になった場面を作る）。
        /// </summary>
        public Action<ExecutionRow>? BeforeLock { get; set; }

        public Task<bool> TryLockActiveAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct)
        {
            _ = uow;
            _ = ct;
            if (ByIdResult is null || ByIdResult.ExecutionId != executionId)
                return Task.FromResult(false);

            BeforeLock?.Invoke(ByIdResult);
            return Task.FromResult(!RejectRunningUpdates && !ExecutionProjectionStatuses.IsTerminal(ByIdResult.Status));
        }

        /// <summary><see cref="LockAndGetStatusAsync"/> の呼び出し回数。</summary>
        public int LockAndGetStatusCalls { get; private set; }

        public Task<string?> LockAndGetStatusAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct)
        {
            _ = uow;
            _ = ct;
            LockAndGetStatusCalls += 1;
            if (ByIdResult is null || ByIdResult.ExecutionId != executionId)
                return Task.FromResult<string?>(null);

            BeforeLock?.Invoke(ByIdResult);
            return Task.FromResult<string?>(ByIdResult.Status);
        }

        /// <summary><see cref="WriteTerminalStatusAsync"/> で書いた終端の状態。グラフは書かない。</summary>
        public List<(Guid ExecutionId, string Status)> TerminalStatuses { get; } = [];

        public Task WriteTerminalStatusAsync(ICoreUnitOfWork uow, Guid executionId, string status, CancellationToken ct)
        {
            _ = uow;
            TerminalStatuses.Add((executionId, status));
            if (ByIdResult is not null && ByIdResult.ExecutionId == executionId)
            {
                ByIdResult.Status = status;
                ByIdResult.CancelRequested |= status == ExecutionProjectionStatuses.Cancelled;
            }

            return Task.CompletedTask;
        }

        /// <summary><see cref="MarkCancelRequestedAsync"/> に渡された実行 ID。</summary>
        public List<Guid> CancelRequestedExecutionIds { get; } = [];

        public Task MarkCancelRequestedAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct)
        {
            _ = uow;
            _ = ct;
            CancelRequestedExecutionIds.Add(executionId);
            if (ByIdResult is not null && ByIdResult.ExecutionId == executionId)
                ByIdResult.CancelRequested = true;

            return Task.CompletedTask;
        }
    }

    private sealed class FakeExecutionCheckpointStore : IExecutionCheckpointStore
    {
        public int AcquireCalls { get; private set; }
        public int RenewCalls { get; private set; }
        public int ClearOwnershipCalls { get; private set; }
        public int GenerationUpsertCalls { get; private set; }

        /// <summary><see cref="TrySaveStepAsync"/> に渡された保存の履歴。</summary>
        public List<ExecutionStepSave> StepSaves { get; } = [];

        /// <summary><see cref="TrySaveStepAsync"/> が書けたことにするか。</summary>
        public bool StepSaveResult { get; set; } = true;
        public long? AcquireGenerationToReturn { get; set; } = 1;
        public bool RenewResult { get; set; } = true;
        public bool GenerationUpsertResult { get; set; } = true;
        public bool LockOwnershipResult { get; set; } = true;

        /// <summary>設定時、<see cref="TryLockOwnershipAsync"/> はこの値を返す（<see cref="LockOwnershipResult"/> より優先）。</summary>
        public ExecutionOwnershipLockResult? LockOwnershipOutcome { get; set; }
        public int LockOwnershipCalls { get; private set; }

        /// <summary>設定時、<see cref="TryLockOwnershipAsync"/> で呼ぶ（状態を書いた後、Checkpoint を扱う前に割り込む動きを作る）。</summary>
        public Action? OnLockOwnership { get; set; }

        /// <summary>設定時、<see cref="TryUpsertRuntimeWithGenerationAsync"/> で呼ぶ（Checkpoint を書く間に割り込む動きを作る）。</summary>
        public Action? OnGenerationUpsert { get; set; }

        /// <summary>設定時、<see cref="TryClearOwnershipAsync"/> で呼ぶ（所有を手放した直後に割り込む動きを作る）。</summary>
        public Action? OnClearOwnership { get; set; }

        public ExecutionCheckpointDocument? DocumentById { get; set; }
        public int DeleteCalls { get; private set; }
        /// <summary>最後に <see cref="TryClearOwnershipAsync"/> へ渡された世代。</summary>
        public long? LastClearedOwnerGeneration { get; private set; }

        /// <summary><see cref="TryCountRestoreAsync"/> の呼び出し回数。</summary>
        public int CountRestoreCalls { get; private set; }

        /// <summary><see cref="TryCountRestoreAsync"/> の世代が一致することにするか。</summary>
        public bool CountRestoreResult { get; set; } = true;

        public Task<int?> TryCountRestoreAsync(ICoreUnitOfWork uow, Guid executionId, long ownerGeneration, CancellationToken ct)
        {
            CountRestoreCalls += 1;
            if (!CountRestoreResult)
                return Task.FromResult<int?>(null);

            return Task.FromResult<int?>(DocumentById is { } document ? ++document.RestoreCount : CountRestoreCalls);
        }

        public Task<ExecutionCheckpointDocument?> GetByExecutionIdAsync(
            ICoreUnitOfWork uow,
            Guid executionId,
            CancellationToken ct)
        {
            _ = uow;
            _ = executionId;
            return Task.FromResult(DocumentById);
        }

        public Task DeleteAsync(
            ICoreUnitOfWork uow,
            Guid executionId,
            CancellationToken ct)
        {
            _ = uow;
            DeleteCalls += 1;
            if (DocumentById is not null && DocumentById.ExecutionId == executionId)
                DocumentById = null;
            return Task.CompletedTask;
        }

        public Task<ExecutionOwnershipAcquisition?> TryAcquireOwnershipAsync(
            ICoreUnitOfWork uow,
            Guid executionId,
            string workerId,
            DateTime leaseUntilUtc,
            ExecutionCheckpointDocument? seed,
            CancellationToken ct)
        {
            _ = uow;
            _ = executionId;
            _ = workerId;
            _ = leaseUntilUtc;
            _ = seed;
            AcquireCalls += 1;
            return Task.FromResult(
                AcquireGenerationToReturn is { } generation ? new ExecutionOwnershipAcquisition(generation) : null);
        }

        public Task<ExecutionOwnershipLockResult> TryLockOwnershipAsync(
            ICoreUnitOfWork uow,
            Guid executionId,
            long ownerGeneration,
            CancellationToken ct)
        {
            _ = uow;
            _ = executionId;
            _ = ownerGeneration;
            LockOwnershipCalls += 1;
            OnLockOwnership?.Invoke();
            return Task.FromResult(
                LockOwnershipOutcome
                ?? (LockOwnershipResult ? ExecutionOwnershipLockResult.Held : ExecutionOwnershipLockResult.OtherGeneration));
        }

        public Task<bool> TryRenewOwnershipLeaseAsync(
            ICoreUnitOfWork uow,
            Guid executionId,
            long ownerGeneration,
            DateTime leaseUntilUtc,
            CancellationToken ct)
        {
            _ = uow;
            _ = executionId;
            _ = ownerGeneration;
            _ = leaseUntilUtc;
            RenewCalls += 1;
            return Task.FromResult(RenewResult);
        }

        public Task<ExecutionCheckpointSaveResult> TryUpsertRuntimeWithGenerationAsync(
            ICoreUnitOfWork uow,
            ExecutionCheckpointRuntimeUpsert upsert,
            CancellationToken ct)
        {
            _ = uow;
            _ = upsert;
            GenerationUpsertCalls += 1;
            OnGenerationUpsert?.Invoke();
            return Task.FromResult(
                GenerationUpsertResult ? ExecutionCheckpointSaveResult.Saved : ExecutionCheckpointSaveResult.OwnershipLost);
        }

        public Task<bool> TrySaveStepAsync(ICoreUnitOfWork uow, ExecutionStepSave step, CancellationToken ct)
        {
            StepSaves.Add(step);
            return Task.FromResult(StepSaveResult);
        }

        public Task<bool> TryClearOwnershipAsync(
            ICoreUnitOfWork uow,
            Guid executionId,
            long ownerGeneration,
            CancellationToken ct)
        {
            _ = uow;
            _ = executionId;
            ClearOwnershipCalls += 1;
            LastClearedOwnerGeneration = ownerGeneration;
            OnClearOwnership?.Invoke();
            return Task.FromResult(true);
        }

        public Task<bool> TryDeleteProjectedTerminalAsync(
            ICoreUnitOfWork uow,
            Guid executionId,
            long projectedSeq,
            CancellationToken ct) =>
            Task.FromResult(false);
    }

    private sealed class FakeExecutionWaitRepository : IExecutionWaitRepository
    {
        /// <summary><see cref="DeleteByNodeIdAsync"/> に渡された (executionId, nodeId) の履歴。</summary>
        public List<(Guid ExecutionId, string NodeId)> DeletedByNodeId { get; } = [];

        /// <summary><see cref="ListByExecutionIdAsync"/> が返す wait 行。</summary>
        public IReadOnlyList<ExecutionWaitRow> ListByExecutionIdResult { get; set; } = Array.Empty<ExecutionWaitRow>();

        /// <summary><see cref="ReplaceWaitsAsync"/> が呼ばれた回数。</summary>
        public int ReplaceWaitsCalls { get; private set; }

        public Task ReplaceWaitsAsync(
            ICoreUnitOfWork uow,
            Guid executionId,
            IReadOnlyList<ExecutionWaitRow> waits,
            CancellationToken ct)
        {
            ReplaceWaitsCalls += 1;
            return Task.CompletedTask;
        }

        public Task DeleteByNodeIdAsync(
            ICoreUnitOfWork uow,
            Guid executionId,
            string nodeId,
            CancellationToken ct)
        {
            DeletedByNodeId.Add((executionId, nodeId));
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ExecutionWaitRow>> ListByExecutionIdAsync(
            ICoreUnitOfWork uow,
            Guid executionId,
            CancellationToken ct) =>
            Task.FromResult(ListByExecutionIdResult);

        public Task<IReadOnlyList<ExecutionWaitRow>> ListExpiredDelayWaitsAsync(
            DateTime utcNow,
            int limit,
            CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ExecutionWaitRow>>(Array.Empty<ExecutionWaitRow>());

        public Task<IReadOnlyList<MatchingWaitSubscription>> ListMatchingSubscriptionsAsync(
            ICoreUnitOfWork uow,
            Guid tenantId,
            string topic,
            string correlationKey,
            Guid evaluatedPrincipalId,
            CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<MatchingWaitSubscription>>(Array.Empty<MatchingWaitSubscription>());

        /// <inheritdoc />
        public Task<IReadOnlyList<EventSubscriptionCandidate>> ListDistinctSubscriptionCandidatesAsync(
            ICoreUnitOfWork uow,
            Guid tenantId,
            Guid principalId,
            int limit,
            CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<EventSubscriptionCandidate>>([]);
    }

    private sealed class FakeEventStoreRepository : IEventStoreRepository
    {
        public List<(EventStoreEventType Type, Guid ExecutionId, string? Payload, AuditOrigin Origin)> Appended { get; } = [];
        public List<EventStoreRow> AfterSeqItems { get; set; } = [];
        public bool AfterSeqHasMore { get; set; }
        public long MaxSeq { get; set; }

        private readonly HashSet<(Guid ExecutionId, Guid ClientEventId, EventStoreEventType Type)> _clientEventDedupKeys = [];

        /// <summary>設定時に追記処理で例外を投げて巻き戻し分岐を通す。</summary>
        public Exception? ThrowFromAppendWithDb { get; set; }

        public async Task AppendAsync(
            ICoreUnitOfWork uow,
            Guid executionId,
            EventStoreEventType eventType,
            string? payloadJson,
            AuditOrigin origin,
            CancellationToken ct = default)
        {
            _ = uow;
            _ = ct;
            if (ThrowFromAppendWithDb is { } ex)
                throw ex;

            Appended.Add((eventType, executionId, payloadJson, origin));
            await Task.Yield(); // async boundary for coverage
        }

        public Task<bool> TryAppendIfAbsentByClientEventAsync(
            ICoreUnitOfWork uow,
            Guid executionId,
            Guid clientEventId,
            EventStoreEventType eventType,
            string? payloadJson,
            AuditOrigin origin,
            CancellationToken cancellationToken)
        {
            _ = uow;
            if (ThrowFromAppendWithDb is { } ex)
                throw ex;

            var key = (executionId, clientEventId, eventType);
            if (!_clientEventDedupKeys.Add(key))
                return Task.FromResult(false);

            Appended.Add((eventType, executionId, payloadJson, origin));
            return Task.FromResult(true);
        }

        /// <summary>execution ごとの行。未設定時は <see cref="AfterSeqItems"/> を使う。</summary>
        public Dictionary<Guid, List<EventStoreRow>> ItemsByExecutionId { get; } = new();

        public async Task<(IReadOnlyList<EventStoreRow> Items, bool HasMore)> ListAfterSeqAsync(
            ICoreUnitOfWork uow,
            Guid executionId,
            long afterSeq,
            int limit,
            CancellationToken ct = default)
        {
            _ = uow;
            await Task.Yield(); // async boundary for coverage
            var source = ItemsByExecutionId.TryGetValue(executionId, out var keyed)
                ? keyed
                : AfterSeqItems;
            var page = source
                .Where(r => r.Seq > afterSeq)
                .OrderBy(r => r.Seq)
                .Take(limit + 1)
                .ToList();
            var hasMore = page.Count > limit;
            if (!hasMore
                && ItemsByExecutionId.Count == 0
                && AfterSeqHasMore)
            {
                hasMore = true;
            }

            if (page.Count > limit)
                page.RemoveAt(page.Count - 1);
            return (page, hasMore);
        }

        public Task<bool> ExistsAsync(ICoreUnitOfWork uow, Guid executionId, EventStoreEventType eventType, CancellationToken ct)
        {
            _ = uow;
            _ = ct;
            return Task.FromResult(Appended.Exists(x => x.ExecutionId == executionId && x.Type == eventType));
        }

        public async Task<long> GetMaxSeqAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct = default)
        {
            _ = uow;
            await Task.Yield(); // async boundary for coverage
            return MaxSeq;
        }
    }

    /// <summary><see cref="DummyCompiledDefinition"/> の GraphHash（名前には依存しない）。</summary>
    private static readonly string DummyGraphHash =
        Statevia.Core.Engine.Definition.GraphHasher.Compute(DummyCompiledDefinition("def"));

    private static CompiledWorkflowDefinition DummyCompiledDefinition(string name)
    {
        return new CompiledWorkflowDefinition
        {
            Name = name,
            Transitions = new Dictionary<string, IReadOnlyDictionary<string, TransitionTarget>>(),
            ForkTable = new Dictionary<string, IReadOnlyList<string>>(),
            JoinTable = new Dictionary<string, IReadOnlyList<string>>(),
            WaitEventRouteTable = new Dictionary<string, IReadOnlyDictionary<string, WaitEventRouteDefinition>>(StringComparer.OrdinalIgnoreCase),
            InitialState = "Initial",
            StateExecutorFactory = new DummyExecutorFactory()
        };
    }

    /// <summary>冪等キー一致かつキャッシュ本文が有効なとき再実行せず応答を返す。</summary>
    [Fact]
    public async Task StartAsync_WhenDedupHitAndCachedResponseValid_ReturnsCachedResponse()
    {
        // Arrange
        var defUuid = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var cached = new ExecutionResponse
        {
            DisplayId = "CACHED-DISP",
            ResourceId = defUuid, // will be overwritten by JSON if needed; kept for serialization consistency
            Status = "ACTIVE",
            StartedAt = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        };
        var cachedJson = JsonSerializer.Serialize(cached, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

        var dedupRepo = new FakeCommandDedupRepository
        {
            NextFindValid = new CommandDedupRow
            {
                DedupKey = "d1",
                Endpoint = "POST /v1/executions",
                IdempotencyKey = "idem",
                ResponseBody = cachedJson,
                StatusCode = 201,
                CreatedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddHours(1)
            }
        };

        var dedupKey = new CommandDedupKey { DedupKey = "d1", Endpoint = "POST /v1/executions", IdempotencyKey = "idem" };
        var dedupService = new FakeCommandDedupService(dedupKey);

        var engine = new FakeExecutionEngine();
        var display = new FakeDisplayIdService();
        var compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("x"), "{}"));
        var idGen = new FixedIdGenerator(Guid.NewGuid());
        var executionRepo = new FakeExecutionRepository();
        var definitionsRepo = new StubDefinitionRepository();
        var dedupRepoRepo = dedupRepo;
        var eventStore = new FakeEventStoreRepository();

        using var sqlite = new SqliteTestDatabase();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = engine,
                DisplayIds = display,
                Compiler = compiler,
                IdGenerator = idGen,
                DedupService = dedupService,
                Executions = executionRepo,
                Definitions = definitionsRepo,
                Dedup = dedupRepoRepo,
                EventStore = eventStore,
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
            });

        using var inputDoc = JsonDocument.Parse("{\"a\":1}");
        var request = new StartExecutionRequest { DefinitionId = "def-1", Input = inputDoc.RootElement };

        // Act
        var res = await sut.StartAsync(
            request: request,
            idempotencyKey: "idem",
            requestContext: new CommandRequestContext("POST", "/v1/executions"),
            CancellationToken.None);

        // Assert
        Assert.False(string.IsNullOrWhiteSpace(dedupService.LastRequestHash));
        Assert.Empty(dedupRepo.SavedRows);
        Assert.Equal("CACHED-DISP", res.DisplayId);
        Assert.Equal(cached.ResourceId, res.ResourceId);
        Assert.Equal("ACTIVE", res.Status);

        Assert.False(engine.StartCalled);
    }

    /// <summary>冪等キーは同一だが要求本文が異なるとき 409 相当の例外を投げる。</summary>
    [Fact]
    public async Task StartAsync_WhenIdempotencyKeyReusedWithDifferentBody_ThrowsIdempotencyConflictException()
    {
        var dedupRepo = new FakeCommandDedupRepository
        {
            NextFindValid = null,
            NextConflictingRow = new CommandDedupRow
            {
                DedupKey = "t1|POST /v1/executions:idem:deadbeef",
                Endpoint = "POST /v1/executions",
                IdempotencyKey = "idem",
                RequestHash = "deadbeef",
                StatusCode = StatusCodes.Status201Created,
                CreatedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddHours(1)
            }
        };

        var dedupKey = new CommandDedupKey { DedupKey = "d-new", Endpoint = "POST /v1/executions", IdempotencyKey = "idem" };
        var dedupService = new FakeCommandDedupService(dedupKey);

        var engine = new FakeExecutionEngine();
        var display = new FakeDisplayIdService();
        var compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("x"), "{}"));
        var idGen = new FixedIdGenerator(Guid.NewGuid());
        var executionRepo = new FakeExecutionRepository();
        var definitionsRepo = new StubDefinitionRepository();
        var eventStore = new FakeEventStoreRepository();

        using var sqlite = new SqliteTestDatabase();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = engine,
                DisplayIds = display,
                Compiler = compiler,
                IdGenerator = idGen,
                DedupService = dedupService,
                Executions = executionRepo,
                Definitions = definitionsRepo,
                Dedup = dedupRepo,
                EventStore = eventStore,
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
            });

        using var inputDoc = JsonDocument.Parse("{}");
        var request = new StartExecutionRequest { DefinitionId = "def-1", Input = inputDoc.RootElement };

        await Assert.ThrowsAsync<IdempotencyConflictException>(() => sut.StartAsync(
            request: request,
            idempotencyKey: "idem",
            requestContext: new CommandRequestContext("POST", "/v1/executions"),
            CancellationToken.None));

        Assert.False(engine.StartCalled);
    }

    /// <summary>冪等一致でもキャッシュ本文が壊れているとき通常起動して要求要約を保存する。</summary>
    [Fact]
    public async Task StartAsync_WhenDedupHitButCachedInvalid_ProceedsAndSavesDedupRequestHash()
    {
        // Arrange
        var defUuid = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        var executionId = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");
        var engineSnapshot = new ExecutionSnapshot
        {
            ExecutionId = executionId.ToString(),
            WorkflowName = "wf",
            ActiveStates = Array.Empty<string>(),
            IsCompleted = true,
            IsCancelled = false,
            IsFailed = false
        };

        // Act
        var dedupRepo = new FakeCommandDedupRepository
        {
            NextFindValid = new CommandDedupRow
            {
                DedupKey = "d1",
                Endpoint = "POST /v1/executions",
                IdempotencyKey = "idem",
                ResponseBody = "{invalid-json",
                StatusCode = 201,
                CreatedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddHours(1)
            }
        };

        var dedupKey = new CommandDedupKey { DedupKey = "d1", Endpoint = "POST /v1/executions", IdempotencyKey = "idem" };
        var dedupService = new FakeCommandDedupService(dedupKey);

        var display = new FakeDisplayIdService
        {
            ResolveResultDefinition = defUuid,
            ResolveResultExecution = executionId,
            AllocateResultWorkflow = "WF-DISP-2",
            GetDisplayIdResult = null
        };

        var compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}"));
        var idGen = new FixedIdGenerator(executionId);
        var engine = new FakeExecutionEngine
        {
            SnapshotToReturn = engineSnapshot,
            GraphJsonToReturn = "{\"nodes\":[{\"nodeId\":\"n1\",\"nodeName\":\"S\",\"startedAt\":\"2020-01-01T00:00:00Z\",\"completedAt\":null,\"fact\":null}]}"
        };

        var executionRepo = new FakeExecutionRepository();

        var definitionsRepo = StubDefinitionRepositoryFactory.ForDefinition(defUuid, TestTenantIds.T1TenantId, "def");

        var eventStore = new FakeEventStoreRepository();

        using var sqlite = new SqliteTestDatabase();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = engine,
                DisplayIds = display,
                Compiler = compiler,
                IdGenerator = idGen,
                DedupService = dedupService,
                Executions = executionRepo,
                Definitions = definitionsRepo,
                Dedup = dedupRepo,
                EventStore = eventStore,
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
            });

        using var inputDoc = JsonDocument.Parse("{\"x\":true}");
        var request = new StartExecutionRequest { DefinitionId = "def-2", Input = inputDoc.RootElement };

        // Act
        var res = await sut.StartAsync(
            request: request,
            idempotencyKey: "idem",
            requestContext: new CommandRequestContext("POST", "/v1/executions"),
            CancellationToken.None);

        // Assert
        Assert.False(engine.StartCalled);
        Assert.Single(executionRepo.Added);
        Assert.Single(dedupRepo.SavedRows);
        Assert.Equal("WF-DISP-2", res.DisplayId);
        Assert.Equal(executionId, res.ResourceId);
        Assert.Equal(ExecutionContractStatuses.Active, res.Status);
        Assert.False(string.IsNullOrWhiteSpace(dedupService.LastRequestHash));
        Assert.Equal(dedupService.LastRequestHash, dedupRepo.SavedRows[0].RequestHash);

        Assert.Single(eventStore.Appended);
        Assert.Equal(EventStoreEventType.WorkflowStarted, eventStore.Appended[0].Type);
    }

    /// <summary>冪等一致でも応答本文が空値のとき通常起動して重複抑止行を保存する。</summary>
    [Fact]
    public async Task StartAsync_WhenDedupHitButCachedResponseBodyNull_ProceedsAndSavesDedupRequestHash()
    {
        // Arrange
        var defUuid = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");
        var executionId = Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee");
        var engineSnapshot = new ExecutionSnapshot
        {
            ExecutionId = executionId.ToString(),
            WorkflowName = "wf",
            ActiveStates = Array.Empty<string>(),
            IsCompleted = true,
            IsCancelled = false,
            IsFailed = false
        };

        var dedupRepo = new FakeCommandDedupRepository
        {
            NextFindValid = new CommandDedupRow
            {
                DedupKey = "d1",
                Endpoint = "POST /v1/executions",
                IdempotencyKey = "idem",
                ResponseBody = null,
                StatusCode = 201,
                CreatedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddHours(1)
            }
        };

        var dedupKey = new CommandDedupKey { DedupKey = "d1", Endpoint = "POST /v1/executions", IdempotencyKey = "idem" };
        var dedupService = new FakeCommandDedupService(dedupKey);

        var display = new FakeDisplayIdService
        {
            ResolveResultDefinition = defUuid,
            ResolveResultExecution = executionId,
            AllocateResultWorkflow = "WF-DISP-3",
            GetDisplayIdResult = null
        };

        var compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}"));
        var idGen = new FixedIdGenerator(executionId);
        var engine = new FakeExecutionEngine
        {
            SnapshotToReturn = engineSnapshot,
            GraphJsonToReturn = "{\"nodes\":[]}"
        };

        var executionRepo = new FakeExecutionRepository();
        var definitionsRepo = StubDefinitionRepositoryFactory.ForDefinition(defUuid, TestTenantIds.T1TenantId, "def");
        var eventStore = new FakeEventStoreRepository();

        using var sqlite = new SqliteTestDatabase();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = engine,
                DisplayIds = display,
                Compiler = compiler,
                IdGenerator = idGen,
                DedupService = dedupService,
                Executions = executionRepo,
                Definitions = definitionsRepo,
                Dedup = dedupRepo,
                EventStore = eventStore,
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
            });

        using var inputDoc = JsonDocument.Parse("{\"x\":true}");
        var request = new StartExecutionRequest { DefinitionId = "def-2", Input = inputDoc.RootElement };

        // Act
        var res = await sut.StartAsync(
            request: request,
            idempotencyKey: "idem",
            requestContext: new CommandRequestContext("POST", "/v1/executions"),
            CancellationToken.None);

        // Assert
        Assert.False(engine.StartCalled);
        Assert.Single(executionRepo.Added);
        Assert.Single(dedupRepo.SavedRows);
        Assert.Equal("WF-DISP-3", res.DisplayId);
        Assert.Equal(executionId, res.ResourceId);
        Assert.Equal(ExecutionContractStatuses.Active, res.Status);
        Assert.False(string.IsNullOrWhiteSpace(dedupService.LastRequestHash));
        Assert.Equal(dedupService.LastRequestHash, dedupRepo.SavedRows[0].RequestHash);

        Assert.Single(eventStore.Appended);
        Assert.Equal(EventStoreEventType.WorkflowStarted, eventStore.Appended[0].Type);
    }

    /// <summary>定義を解決できないとき未検出例外を投げる。</summary>
    [Fact]
    public async Task StartAsync_WhenDefinitionNotFound_ThrowsNotFoundException()
    {
        // Arrange
        var dedupService = new FakeCommandDedupService(null);
        var dedupRepo = new FakeCommandDedupRepository { NextFindValid = null };

        var display = new FakeDisplayIdService { ResolveResultDefinition = null };
        var engine = new FakeExecutionEngine();
        var compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}"));
        var idGen = new FixedIdGenerator(Guid.NewGuid());
        var executionRepo = new FakeExecutionRepository();
        var definitionsRepo = new StubDefinitionRepository();
        var eventStore = new FakeEventStoreRepository();

        using var sqlite = new SqliteTestDatabase();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = engine,
                DisplayIds = display,
                Compiler = compiler,
                IdGenerator = idGen,
                DedupService = dedupService,
                Executions = executionRepo,
                Definitions = definitionsRepo,
                Dedup = dedupRepo,
                EventStore = eventStore,
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
            });

        var request = new StartExecutionRequest { DefinitionId = "missing" };

        // Act & Assert
        await Assert.ThrowsAsync<NotFoundException>(() =>
            sut.StartAsync(request, idempotencyKey: null, new CommandRequestContext("POST", "/v1/executions"), CancellationToken.None));
    }

    /// <summary>親 snapshot を継承し、Worker の PrincipalId null でも子実行を開始できる。</summary>
    [Fact]
    public async Task StartAsync_FromParentExecution_WhenPrincipalIdNull_InheritsSnapshot()
    {
        // Arrange
        var parentExecutionId = Guid.NewGuid();
        var parentDefinitionId = Guid.NewGuid();
        var childDefinitionId = Guid.NewGuid();
        var ownerPrincipalId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var keys = new[] { WellKnownPermissionKeys.ExecutionsWrite };
        var parentSnapshot = new ExecutionSecuritySnapshot
        {
            TenantId = TestTenantIds.T1TenantId,
            StartedByPrincipalId = ownerPrincipalId,
            PrincipalType = "User",
            EffectivePermissionKeys = keys,
            PermissionSetHash = PermissionSetHash.Compute(keys),
            AuthorizationContext = new AuthorizationContextSnapshot
            {
                ProjectId = Guid.NewGuid(),
                ProjectRole = "admin",
                GroupSnapshots = [],
                IsTenantAdmin = false
            },
            EvaluationMode = SecurityEvaluationMode.Snapshot,
            CapturedAt = DateTime.UtcNow
        };
        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = parentExecutionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = parentDefinitionId,
                DefinitionVersionId = Guid.NewGuid(),
                GraphHash = DummyGraphHash,
                Status = ExecutionProjectionStatuses.Running,
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                SecuritySnapshotJson = ExecutionSecuritySnapshotJson.Serialize(parentSnapshot)
            }
        };
        var display = new FakeDisplayIdService { ResolveResultDefinition = childDefinitionId };
        var engine = new FakeExecutionEngine();
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = engine,
                DisplayIds = display,
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("child"), "{}")),
                IdGenerator = new FixedIdGenerator(Guid.NewGuid()),
                DedupService = new FakeCommandDedupService(null),
                Executions = executionRepo,
                Definitions = StubDefinitionRepositoryFactory.ForDefinition(childDefinitionId, TestTenantIds.T1TenantId, "child"),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                Principals = new FixedUserPrincipalDataAccess(ownerPrincipalId, TestTenantIds.T1TenantId),
            });
        sqlite.TenantAccessor.Set(TestTenantIds.T1Context with { PrincipalId = null });

        // Act
        var result = await sut.StartAsync(
            new StartExecutionRequest { DefinitionId = "child-def" },
            idempotencyKey: null,
            new CommandRequestContext("WORKER", "/internal/workflow-action", parentExecutionId),
            CancellationToken.None);

        // Assert
        Assert.False(engine.StartCalled);
        Assert.Single(executionRepo.Added);
        var childSnapshot = ExecutionSecuritySnapshotJson.TryDeserialize(
            executionRepo.Added[0].Execution.SecuritySnapshotJson);
        Assert.NotNull(childSnapshot);
        Assert.Equal(ownerPrincipalId, childSnapshot.StartedByPrincipalId);
        Assert.Contains(parentDefinitionId, childSnapshot.AncestorDefinitionIds);
        Assert.Equal(result.ResourceId, executionRepo.Added[0].Execution.ExecutionId);
    }

    /// <summary>子定義が親と同じなら自己参照として開始しない。</summary>
    [Fact]
    public async Task StartAsync_FromParentExecution_WhenSelfReference_Throws()
    {
        // Arrange
        var parentExecutionId = Guid.NewGuid();
        var definitionId = Guid.NewGuid();
        var keys = new[] { WellKnownPermissionKeys.ExecutionsWrite };
        var parentSnapshot = new ExecutionSecuritySnapshot
        {
            TenantId = TestTenantIds.T1TenantId,
            StartedByPrincipalId = Guid.NewGuid(),
            PrincipalType = "User",
            EffectivePermissionKeys = keys,
            PermissionSetHash = PermissionSetHash.Compute(keys),
            AuthorizationContext = new AuthorizationContextSnapshot
            {
                ProjectId = Guid.NewGuid(),
                ProjectRole = "admin",
                GroupSnapshots = [],
                IsTenantAdmin = false
            },
            EvaluationMode = SecurityEvaluationMode.Snapshot,
            CapturedAt = DateTime.UtcNow
        };
        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = parentExecutionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = definitionId,
                DefinitionVersionId = Guid.NewGuid(),
                GraphHash = DummyGraphHash,
                Status = ExecutionProjectionStatuses.Running,
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                SecuritySnapshotJson = ExecutionSecuritySnapshotJson.Serialize(parentSnapshot)
            }
        };
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = new FakeExecutionEngine(),
                DisplayIds = new FakeDisplayIdService { ResolveResultDefinition = definitionId },
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("same"), "{}")),
                IdGenerator = new FixedIdGenerator(Guid.NewGuid()),
                DedupService = new FakeCommandDedupService(null),
                Executions = executionRepo,
                Definitions = StubDefinitionRepositoryFactory.ForDefinition(definitionId, TestTenantIds.T1TenantId, "same"),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
            });
        sqlite.TenantAccessor.Set(TestTenantIds.T1Context with { PrincipalId = null });

        // Act
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.StartAsync(
                new StartExecutionRequest { DefinitionId = "same-def" },
                idempotencyKey: null,
                new CommandRequestContext("WORKER", "/internal/workflow-action", parentExecutionId),
                CancellationToken.None));

        // Assert
        Assert.Equal(Statevia.Core.Application.Services.ExecutionValidationMessages.ChildWorkflowSelfReference, ex.Message);
        Assert.Empty(executionRepo.Added);
    }

    /// <summary>祖先定義への入れ子循環は開始しない。</summary>
    [Fact]
    public async Task StartAsync_FromParentExecution_WhenAncestorCycle_Throws()
    {
        // Arrange
        var parentExecutionId = Guid.NewGuid();
        var parentDefinitionId = Guid.NewGuid();
        var ancestorDefinitionId = Guid.NewGuid();
        var keys = new[] { WellKnownPermissionKeys.ExecutionsWrite };
        var parentSnapshot = new ExecutionSecuritySnapshot
        {
            TenantId = TestTenantIds.T1TenantId,
            StartedByPrincipalId = Guid.NewGuid(),
            PrincipalType = "User",
            EffectivePermissionKeys = keys,
            PermissionSetHash = PermissionSetHash.Compute(keys),
            AuthorizationContext = new AuthorizationContextSnapshot
            {
                ProjectId = Guid.NewGuid(),
                ProjectRole = "admin",
                GroupSnapshots = [],
                IsTenantAdmin = false
            },
            EvaluationMode = SecurityEvaluationMode.Snapshot,
            CapturedAt = DateTime.UtcNow,
            AncestorDefinitionIds = [ancestorDefinitionId]
        };
        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = parentExecutionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = parentDefinitionId,
                DefinitionVersionId = Guid.NewGuid(),
                GraphHash = DummyGraphHash,
                Status = ExecutionProjectionStatuses.Running,
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                SecuritySnapshotJson = ExecutionSecuritySnapshotJson.Serialize(parentSnapshot)
            }
        };
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = new FakeExecutionEngine(),
                DisplayIds = new FakeDisplayIdService { ResolveResultDefinition = ancestorDefinitionId },
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("cycle"), "{}")),
                IdGenerator = new FixedIdGenerator(Guid.NewGuid()),
                DedupService = new FakeCommandDedupService(null),
                Executions = executionRepo,
                Definitions = StubDefinitionRepositoryFactory.ForDefinition(ancestorDefinitionId, TestTenantIds.T1TenantId, "cycle"),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
            });
        sqlite.TenantAccessor.Set(TestTenantIds.T1Context with { PrincipalId = null });

        // Act
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.StartAsync(
                new StartExecutionRequest { DefinitionId = "ancestor-def" },
                idempotencyKey: null,
                new CommandRequestContext("WORKER", "/internal/workflow-action", parentExecutionId),
                CancellationToken.None));

        // Assert
        Assert.Equal(Statevia.Core.Application.Services.ExecutionValidationMessages.ChildWorkflowSelfReference, ex.Message);
        Assert.Empty(executionRepo.Added);
    }

    /// <summary>最大連番が零でも連番一の表示を返す。</summary>
    [Fact]
    public async Task GetExecutionViewAtSeqAsync_WhenMaxSeqIs0_ReturnsExecutionView()
    {
        // Arrange
        var executionId = Guid.NewGuid();
        var defId = Guid.NewGuid();

        using var sqlite = new SqliteTestDatabase();

        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = defId,
                GraphHash = DummyGraphHash,
                Status = "Running",
                StartedAt = DateTime.UtcNow.AddMinutes(-10),
                UpdatedAt = DateTime.UtcNow.AddMinutes(-5),
                CancelRequested = false,
            },
            SnapshotByExecutionId = new ExecutionGraphSnapshotRow
            {
                ExecutionId = executionId,
                GraphJson =
                    "{\"nodes\":[" +
                    "{\"nodeId\":\"n1\",\"nodeName\":null,\"startedAt\":\"2020-01-01T00:00:00Z\",\"completedAt\":null,\"fact\":null}," +
                    "{\"nodeId\":\"n2\",\"nodeName\":\"S2\",\"startedAt\":\"2020-01-01T00:00:00Z\",\"completedAt\":\"2020-01-01T00:00:00Z\",\"fact\":\"Failed\"}" +
                    "]}",
                UpdatedAt = DateTime.UtcNow
            }
        };

        var engine = new FakeExecutionEngine();
        var display = new FakeDisplayIdService
        {
            ResolveResultExecution = executionId,
            ResolveResultDefinition = defId,
            GetDisplayIdResult = null
        };

        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = engine,
                DisplayIds = display,
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(Guid.NewGuid()),
                DedupService = new FakeCommandDedupService(null),
                Executions = executionRepo,
                Definitions = new StubDefinitionRepository(),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository { MaxSeq = 0 },
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
            });

        // Act
        var view = await sut.GetExecutionViewAtSeqAsync(idOrUuid: "display-or-uuid", atSeq: 1, CancellationToken.None);

        // Assert
        Assert.Equal("ACTIVE", view.Status);
        Assert.Equal(executionId.ToString("D"), view.ResourceId);
        Assert.Equal(2, view.Nodes.Count);
        Assert.Equal("Task", view.Nodes[0].NodeType);
        Assert.Equal("RUNNING", view.Nodes[0].Status);
        Assert.Equal("Task", view.Nodes[1].NodeType);
        Assert.Equal("S2", view.Nodes[1].NodeName);
        Assert.Equal("FAILED", view.Nodes[1].Status);
        Assert.Equal(defId.ToString("D"), view.GraphId);
    }

    /// <summary>実行識別子の解決に失敗したとき未検出例外を投げる。</summary>
    [Fact]
    public async Task GetExecutionViewAtSeqAsync_WhenResolveReturnsNull_ThrowsNotFoundException()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();

        var display = new FakeDisplayIdService { ResolveResultExecution = null };
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = new FakeExecutionEngine(),
                DisplayIds = display,
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(Guid.NewGuid()),
                DedupService = new FakeCommandDedupService(null),
                Executions = new FakeExecutionRepository(),
                Definitions = new StubDefinitionRepository(),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
            });

        // Act & Assert
        await Assert.ThrowsAsync<NotFoundException>(() =>
            sut.GetExecutionViewAtSeqAsync(idOrUuid: "x", atSeq: 1, CancellationToken.None));
    }

    /// <summary>指定連番が最大連番を超えるとき未検出例外を投げる。</summary>
    [Fact]
    public async Task GetExecutionViewAtSeqAsync_WhenAtSeqOutOfRange_ThrowsNotFoundException()
    {
        // Arrange
        var executionId = Guid.NewGuid();
        var defId = Guid.NewGuid();

        using var sqlite = new SqliteTestDatabase();

        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = defId,
                GraphHash = DummyGraphHash,
                Status = "Running",
                StartedAt = DateTime.UtcNow.AddMinutes(-10),
                UpdatedAt = DateTime.UtcNow.AddMinutes(-5),
                CancelRequested = false,
            },
            SnapshotByExecutionId = new ExecutionGraphSnapshotRow
            {
                ExecutionId = executionId,
                GraphJson =
                    "{\"nodes\":[" +
                    "{\"nodeId\":\"n1\",\"nodeName\":null,\"startedAt\":\"2020-01-01T00:00:00Z\",\"completedAt\":null,\"fact\":null}," +
                    "{\"nodeId\":\"n2\",\"nodeName\":\"S2\",\"startedAt\":\"2020-01-01T00:00:00Z\",\"completedAt\":\"2020-01-01T00:00:00Z\",\"fact\":\"Failed\"}" +
                    "]}",
                UpdatedAt = DateTime.UtcNow
            }
        };

        var engine = new FakeExecutionEngine();
        var display = new FakeDisplayIdService
        {
            ResolveResultExecution = executionId,
            ResolveResultDefinition = defId,
            GetDisplayIdResult = null
        };

        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = engine,
                DisplayIds = display,
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(Guid.NewGuid()),
                DedupService = new FakeCommandDedupService(null),
                Executions = executionRepo,
                Definitions = new StubDefinitionRepository(),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository { MaxSeq = 5 },
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
            });

        // Act & Assert
        await Assert.ThrowsAsync<NotFoundException>(() =>
            sut.GetExecutionViewAtSeqAsync(idOrUuid: "display-or-uuid", atSeq: 6, CancellationToken.None));
    }

    /// <summary>指定連番が範囲内で最大連番が正のとき表示を返す。</summary>
    [Fact]
    public async Task GetExecutionViewAtSeqAsync_WhenAtSeqWithinRangeAndMaxSeqNonZero_ReturnsExecutionView()
    {
        // Arrange
        var executionId = Guid.NewGuid();
        var defId = Guid.NewGuid();

        using var sqlite = new SqliteTestDatabase();

        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = defId,
                GraphHash = DummyGraphHash,
                Status = "Running",
                StartedAt = DateTime.UtcNow.AddMinutes(-10),
                UpdatedAt = DateTime.UtcNow.AddMinutes(-5),
                CancelRequested = false,
            },
            SnapshotByExecutionId = new ExecutionGraphSnapshotRow
            {
                ExecutionId = executionId,
                GraphJson =
                    "{\"nodes\":[" +
                    "{\"nodeId\":\"n1\",\"nodeName\":null,\"startedAt\":\"2020-01-01T00:00:00Z\",\"completedAt\":null,\"fact\":null}," +
                    "{\"nodeId\":\"n2\",\"nodeName\":\"S2\",\"startedAt\":\"2020-01-01T00:00:00Z\",\"completedAt\":\"2020-01-01T00:00:00Z\",\"fact\":\"Failed\"}" +
                    "]}",
                UpdatedAt = DateTime.UtcNow
            }
        };

        var engine = new FakeExecutionEngine();
        var display = new FakeDisplayIdService
        {
            ResolveResultExecution = executionId,
            ResolveResultDefinition = defId,
            GetDisplayIdResult = null
        };

        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = engine,
                DisplayIds = display,
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(Guid.NewGuid()),
                DedupService = new FakeCommandDedupService(null),
                Executions = executionRepo,
                Definitions = new StubDefinitionRepository(),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository { MaxSeq = 5 },
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
            });

        // Act
        var view = await sut.GetExecutionViewAtSeqAsync(idOrUuid: "display-or-uuid", atSeq: 2, CancellationToken.None);

        // Assert
        Assert.Equal("ACTIVE", view.Status);
        Assert.Equal(executionId.ToString("D"), view.ResourceId);
        Assert.Equal(2, view.Nodes.Count);
        Assert.Equal("Task", view.Nodes[0].NodeType);
        Assert.Equal("RUNNING", view.Nodes[0].Status);
        Assert.Equal("Task", view.Nodes[1].NodeType);
        Assert.Equal("S2", view.Nodes[1].NodeName);
        Assert.Equal("FAILED", view.Nodes[1].Status);
        Assert.Equal(defId.ToString("D"), view.GraphId);
    }

    /// <summary>イベント記録を時系列へ変換し更新イベントに差分を付ける。</summary>
    [Fact]
    public async Task ListEventsAsync_MapsTimelineEventsAndPublishedGraphPatch()
    {
        // Arrange
        var executionId = Guid.NewGuid();
        var graphJson =
            "{\"nodes\":[" +
            "{\"nodeId\":\"a\",\"nodeName\":null,\"startedAt\":\"2020-01-01T00:00:00Z\",\"completedAt\":null,\"fact\":null}," +
            "{\"nodeId\":\"b\",\"nodeName\":\"Wait\",\"startedAt\":\"2020-01-01T00:00:00Z\",\"completedAt\":\"2020-01-01T00:00:00Z\",\"fact\":\"Cancelled\"}" +
            "]}";

        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = Guid.NewGuid(),
                GraphHash = DummyGraphHash,
                Status = "Running",
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                CancelRequested = false,
            },
            SnapshotByExecutionId = new ExecutionGraphSnapshotRow
            {
                ExecutionId = executionId,
                GraphJson = graphJson,
                UpdatedAt = DateTime.UtcNow
            }
        };

        var display = new FakeDisplayIdService
        {
            ResolveResultExecution = executionId,
            ResolveResultDefinition = executionRepo.ByIdResult.DefinitionId,
            GetDisplayIdResult = null
        };

        var afterSeqItems = new List<EventStoreRow>
        {
            new EventStoreRow { ExecutionId = executionId, Seq = 1, Type = EventStoreEventType.WorkflowStarted.ToPersistedString(), OccurredAt = DateTime.UtcNow },
            new EventStoreRow { ExecutionId = executionId, Seq = 2, Type = EventStoreEventType.WorkflowCancelled.ToPersistedString(), OccurredAt = DateTime.UtcNow },
            new EventStoreRow { ExecutionId = executionId, Seq = 3, Type = EventStoreEventType.EventPublished.ToPersistedString(), OccurredAt = DateTime.UtcNow },
            new EventStoreRow { ExecutionId = executionId, Seq = 4, Type = "Unknown", OccurredAt = DateTime.UtcNow }
        };

        var eventStore = new FakeEventStoreRepository
        {
            AfterSeqItems = afterSeqItems,
            AfterSeqHasMore = false
        };

        using var sqlite = new SqliteTestDatabase();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = new FakeExecutionEngine(),
                DisplayIds = display,
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(Guid.NewGuid()),
                DedupService = new FakeCommandDedupService(null),
                Executions = executionRepo,
                Definitions = new StubDefinitionRepository(),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = eventStore,
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
            });

        // Act
        var res = await sut.ListEventsAsync(idOrUuid: "idOrUuid", afterSeq: 0, limit: 10, CancellationToken.None);

        // Assert
        Assert.False(res.HasMore);
        Assert.Equal(3, res.Events.Count); // Unknown is filtered out

        Assert.Equal("ExecutionStatusChanged", res.Events[0].Type);
        Assert.Equal("ACTIVE", res.Events[0].To);

        Assert.Equal("ExecutionStatusChanged", res.Events[1].Type);
        Assert.Equal("CANCELED", res.Events[1].To);

        Assert.Equal("GraphUpdated", res.Events[2].Type);
        Assert.NotNull(res.Events[2].Patch);
        Assert.NotNull(res.Events[2].Patch!.Nodes);
        Assert.Equal(2, res.Events[2].Patch!.Nodes!.Count);

        var nodeB = Assert.Single(res.Events[2].Patch!.Nodes!, n => n.NodeId == "b");
        Assert.True(nodeB.CanceledByExecution.GetValueOrDefault());
        Assert.Equal("CANCELED", nodeB.Status);
        Assert.Equal("Wait", nodeB.NodeName);
    }

    /// <summary>親 events GET で子孫の EventPublished を合成し、子 WorkflowStarted は落とす。</summary>
    [Fact]
    public async Task ListEventsAsync_ComposesDescendantEvents_AndDropsChildWorkflowStarted()
    {
        // Arrange
        var parentId = Guid.NewGuid();
        var childId = Guid.NewGuid();
        var t0 = new DateTime(2026, 8, 8, 10, 0, 0, DateTimeKind.Utc);
        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = parentId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = Guid.NewGuid(),
                GraphHash = DummyGraphHash,
                Status = "Running",
                StartedAt = t0,
                UpdatedAt = t0,
                CancelRequested = false,
            },
            SnapshotByExecutionId = new ExecutionGraphSnapshotRow
            {
                ExecutionId = parentId,
                GraphJson = """{"nodes":[{"nodeId":"a","nodeName":"A"}],"edges":[]}""",
                UpdatedAt = t0
            }
        };
        var display = new FakeDisplayIdService
        {
            ResolveResultExecution = parentId,
            GetDisplayIdResult = "eidCompose"
        };
        var eventStore = new FakeEventStoreRepository();
        eventStore.ItemsByExecutionId[parentId] =
        [
            new EventStoreRow
            {
                ExecutionId = parentId,
                Seq = 1,
                Type = EventStoreEventType.WorkflowStarted.ToPersistedString(),
                OccurredAt = t0
            }
        ];
        eventStore.ItemsByExecutionId[childId] =
        [
            new EventStoreRow
            {
                ExecutionId = childId,
                Seq = 1,
                Type = EventStoreEventType.WorkflowStarted.ToPersistedString(),
                OccurredAt = t0.AddSeconds(1)
            },
            new EventStoreRow
            {
                ExecutionId = childId,
                Seq = 2,
                Type = EventStoreEventType.EventPublished.ToPersistedString(),
                OccurredAt = t0.AddSeconds(2)
            }
        ];
        var coordinator = new FakeForkChildCoordinator { DescendantIds = [childId] };

        using var sqlite = new SqliteTestDatabase();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = new FakeExecutionEngine(),
                DisplayIds = display,
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(Guid.NewGuid()),
                DedupService = new FakeCommandDedupService(null),
                Executions = executionRepo,
                Definitions = new StubDefinitionRepository(),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = eventStore,
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                ForkChildCoordinator = coordinator,
            });

        // Act
        var res = await sut.ListEventsAsync("eidCompose", afterSeq: 0, limit: 10, CancellationToken.None);

        // Assert
        Assert.False(res.HasMore);
        Assert.Equal(2, res.Events.Count);
        Assert.Equal("ExecutionStatusChanged", res.Events[0].Type);
        Assert.Equal("ACTIVE", res.Events[0].To);
        Assert.Equal("GraphUpdated", res.Events[1].Type);
        Assert.Equal("eidCompose", res.Events[1].ExecutionId);
        Assert.Equal(1, res.Events[0].Seq);
        Assert.Equal(2, res.Events[1].Seq);
    }

    /// <summary>取消要求で冪等一致かつ有効行があるとき副作用なく即時終了する。</summary>
    [Fact]
    public async Task CancelAsync_WhenDedupHitAndExistingNotNull_ReturnsEarly_WithoutSideEffects()
    {
        // Arrange
        var executionId = Guid.NewGuid();

        var dedupKey = new CommandDedupKey
        {
            DedupKey = "k1",
            Endpoint = "POST /v1/executions/cancel",
            IdempotencyKey = "idem"
        };

        var dedupRepo = new FakeCommandDedupRepository
        {
            NextFindValid = new CommandDedupRow
            {
                DedupKey = dedupKey.DedupKey,
                Endpoint = dedupKey.Endpoint,
                IdempotencyKey = dedupKey.IdempotencyKey,
                RequestHash = null,
                StatusCode = 204,
                ResponseBody = null,
                CreatedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddHours(1)
            }
        };

        var engine = new FakeExecutionEngine();
        var display = new FakeDisplayIdService { ResolveResultExecution = executionId };
        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = Guid.NewGuid(),
                GraphHash = DummyGraphHash,
                Status = "Running",
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                CancelRequested = false,
            }
        };
        var eventStore = new FakeEventStoreRepository();

        var sut = MakeSut(
            dedupService: new FakeCommandDedupService(dedupKey),
            dedupRepo: dedupRepo,
            engine: engine,
            display: display,
            executionRepo: executionRepo,
            eventStore: eventStore);

        // Act
        await sut.CancelAsync(idOrUuid: "X", idempotencyKey: "idem", new CommandRequestContext("POST", "/v1/executions/cancel"), CancellationToken.None);

        // Assert
        Assert.False(engine.CancelCalled);
        Assert.Empty(executionRepo.Updates);
        Assert.Empty(eventStore.Appended);
        Assert.Empty(dedupRepo.SavedRows);
    }

    /// <summary>取消時に実行識別子を解決できないとき未検出例外を投げる。</summary>
    [Fact]
    public async Task CancelAsync_WhenExecutionResolveReturnsNull_ThrowsNotFoundException()
    {
        // Arrange
        var engine = new FakeExecutionEngine();
        var display = new FakeDisplayIdService { ResolveResultExecution = null };
        var executionRepo = new FakeExecutionRepository();
        var eventStore = new FakeEventStoreRepository();

        var sut = MakeSut(
            dedupService: new FakeCommandDedupService(null),
            dedupRepo: new FakeCommandDedupRepository(),
            engine: engine,
            display: display,
            executionRepo: executionRepo,
            eventStore: eventStore);

        // Act & Assert
        await Assert.ThrowsAsync<NotFoundException>(() =>
            sut.CancelAsync(idOrUuid: "X", idempotencyKey: null, new CommandRequestContext("POST", "/v1/executions/cancel"), CancellationToken.None));

        Assert.False(engine.CancelCalled);
    }

    /// <summary>解決後に実行行がないとき未検出例外を投げる。</summary>
    [Fact]
    public async Task CancelAsync_WhenExecutionMissingAfterResolve_ThrowsNotFoundException()
    {
        // Arrange
        var executionId = Guid.NewGuid();

        var engine = new FakeExecutionEngine();
        var display = new FakeDisplayIdService { ResolveResultExecution = executionId };
        var executionRepo = new FakeExecutionRepository { ByIdResult = null };
        var eventStore = new FakeEventStoreRepository();

        var sut = MakeSut(
            dedupService: new FakeCommandDedupService(null),
            dedupRepo: new FakeCommandDedupRepository(),
            engine: engine,
            display: display,
            executionRepo: executionRepo,
            eventStore: eventStore);

        // Act & Assert
        await Assert.ThrowsAsync<NotFoundException>(() =>
            sut.CancelAsync(idOrUuid: "X", idempotencyKey: null, new CommandRequestContext("POST", "/v1/executions/cancel"), CancellationToken.None));

        Assert.False(engine.CancelCalled);
    }

    /// <summary>Worker の取消処理が通ると、終端の記録・監査イベント・冪等の記録まで残す。</summary>
    [Fact]
    public async Task CancelAsync_WhenProceeding_RecordsCancelled_AppendsCancelledEvent_AndSavesDedupRow()
    {
        // Arrange
        var executionId = Guid.NewGuid();
        var defId = Guid.NewGuid();

        var dedupKey = new CommandDedupKey
        {
            DedupKey = "k1",
            Endpoint = "POST /v1/executions/cancel",
            IdempotencyKey = "idem"
        };

        var dedupRepo = new FakeCommandDedupRepository { NextFindValid = null };

        var engine = new FakeExecutionEngine
        {
            SnapshotToReturn = new ExecutionSnapshot
            {
                ExecutionId = executionId.ToString(),
                WorkflowName = "wf",
                ActiveStates = Array.Empty<string>(),
                IsCompleted = false,
                IsCancelled = true,
                IsFailed = false
            },
            GraphJsonToReturn = "{\"nodes\":[{\"nodeId\":\"n1\",\"nodeName\":null,\"startedAt\":\"2020-01-01T00:00:00Z\",\"completedAt\":null,\"fact\":null}]}"
        };

        var display = new FakeDisplayIdService
        {
            ResolveResultExecution = executionId
        };

        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = defId,
                GraphHash = DummyGraphHash,
                Status = "Running",
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                CancelRequested = false,
            }
        };

        var eventStore = new FakeEventStoreRepository();

        var sut = MakeSut(
            dedupService: new FakeCommandDedupService(dedupKey),
            dedupRepo: dedupRepo,
            engine: engine,
            display: display,
            executionRepo: executionRepo,
            eventStore: eventStore,
            new MakeSutOptions { OwnershipTracker = OwnedBy(executionId) });

        // Act
        await sut.CancelAsync(idOrUuid: "X", idempotencyKey: "idem", WorkerContext(), CancellationToken.None);

        // Assert
        Assert.True(engine.CancelCalled);
        var expectedCancelClientEventId = ClientEventIdResolver.FromIdempotencyKey("idem", new FixedIdGenerator(Guid.NewGuid()));
        Assert.Equal(expectedCancelClientEventId, engine.CancelAsyncLastClientEventId);
        Assert.Equal(ExecutionProjectionStatuses.Cancelled, Assert.Single(executionRepo.TerminalStatuses).Status);

        Assert.Single(eventStore.Appended);
        Assert.Equal(EventStoreEventType.WorkflowCancelled, eventStore.Appended[0].Type);
        Assert.Equal(executionId, eventStore.Appended[0].ExecutionId);

        var payload = eventStore.Appended[0].Payload;
        Assert.NotNull(payload);
        using var payloadDoc = JsonDocument.Parse(payload);
        Assert.Equal(TestTenantIds.T1TenantId.ToString("D"), payloadDoc.RootElement.GetProperty("tenantId").GetString());

        Assert.Single(dedupRepo.SavedRows);
        Assert.Null(dedupRepo.SavedRows[0].RequestHash);
        Assert.Equal(StatusCodes.Status204NoContent, dedupRepo.SavedRows[0].StatusCode);
        Assert.Null(dedupRepo.SavedRows[0].ResponseBody);
        Assert.Equal(dedupKey.DedupKey, dedupRepo.SavedRows[0].DedupKey);
        Assert.Equal(dedupKey.Endpoint, dedupRepo.SavedRows[0].Endpoint);
        Assert.Equal(dedupKey.IdempotencyKey, dedupRepo.SavedRows[0].IdempotencyKey);
    }

    /// <summary>Worker が work item の Actor と相関 ID を渡して Cancel すると、WorkflowCancelled にそれを残す。</summary>
    [Fact]
    public async Task CancelAsync_WhenWorkerContextCarriesAuditOrigin_RecordsItOnWorkflowCancelled()
    {
        // Arrange
        var executionId = Guid.NewGuid();
        var defId = Guid.NewGuid();

        var dedupKey = new CommandDedupKey
        {
            DedupKey = "k1",
            Endpoint = "POST /v1/executions/cancel",
            IdempotencyKey = "idem"
        };

        var dedupRepo = new FakeCommandDedupRepository { NextFindValid = null };

        var engine = new FakeExecutionEngine
        {
            SnapshotToReturn = new ExecutionSnapshot
            {
                ExecutionId = executionId.ToString(),
                WorkflowName = "wf",
                ActiveStates = Array.Empty<string>(),
                IsCompleted = false,
                IsCancelled = true,
                IsFailed = false
            },
            GraphJsonToReturn = "{\"nodes\":[{\"nodeId\":\"n1\",\"nodeName\":null,\"startedAt\":\"2020-01-01T00:00:00Z\",\"completedAt\":null,\"fact\":null}]}"
        };

        var display = new FakeDisplayIdService
        {
            ResolveResultExecution = executionId
        };

        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = defId,
                GraphHash = DummyGraphHash,
                Status = "Running",
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                CancelRequested = false,
            }
        };

        var eventStore = new FakeEventStoreRepository();
        var acceptedOrigin = new AuditOrigin(
            AuditActor.ForServiceAccount(Guid.Parse("55555555-5555-4555-8555-555555555555")),
            "trace-http-cancel");

        var sut = MakeSut(
            dedupService: new FakeCommandDedupService(dedupKey),
            dedupRepo: dedupRepo,
            engine: engine,
            display: display,
            executionRepo: executionRepo,
            eventStore: eventStore,
            new MakeSutOptions { OwnershipTracker = OwnedBy(executionId) });

        // Act
        await sut.CancelAsync(idOrUuid: "X", idempotencyKey: "idem", new CommandRequestContext(
                "WORKER",
                "/internal/execution-work-items",
                AuditOrigin: acceptedOrigin),
            CancellationToken.None);

        // Assert
        var appended = Assert.Single(eventStore.Appended);
        Assert.Equal(EventStoreEventType.WorkflowCancelled, appended.Type);
        Assert.Equal(acceptedOrigin, appended.Origin);
    }

    /// <summary>イベント追記に失敗したとき巻き戻して例外を再送出する。</summary>
    [Fact]
    public async Task CancelAsync_WhenEventStoreAppendThrows_RollsBackAndRethrows()
    {
        // Arrange
        var executionId = Guid.NewGuid();
        var defId = Guid.NewGuid();

        var dedupRepo = new FakeCommandDedupRepository { NextFindValid = null };

        var engine = new FakeExecutionEngine
        {
            SnapshotToReturn = new ExecutionSnapshot
            {
                ExecutionId = executionId.ToString(),
                WorkflowName = "wf",
                ActiveStates = Array.Empty<string>(),
                IsCompleted = false,
                IsCancelled = true,
                IsFailed = false
            },
            GraphJsonToReturn = "{\"nodes\":[]}"
        };

        var display = new FakeDisplayIdService { ResolveResultExecution = executionId };

        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = defId,
                GraphHash = DummyGraphHash,
                Status = "Running",
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                CancelRequested = false,
            }
        };

        var eventStore = new FakeEventStoreRepository
        {
            ThrowFromAppendWithDb = new InvalidOperationException("append failed")
        };

        var sut = MakeSut(
            dedupService: new FakeCommandDedupService(null),
            dedupRepo: dedupRepo,
            engine: engine,
            display: display,
            executionRepo: executionRepo,
            eventStore: eventStore,
            new MakeSutOptions { OwnershipTracker = OwnedBy(executionId) });

        // Act
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.CancelAsync(idOrUuid: "X", idempotencyKey: null, WorkerContext(), CancellationToken.None));

        // Assert
        Assert.Equal("append failed", ex.Message);
        Assert.True(engine.CancelCalled);
        Assert.Empty(eventStore.Appended);
        Assert.Empty(dedupRepo.SavedRows);
    }

    /// <summary>非 Wait が Running の間は無進捗 watchdog が Unload しない。</summary>
    [Fact]
    public async Task AwaitLocalExecutionLoadAsync_WhenActionRunning_DoesNotWatchdogUnload()
    {
        // Arrange
        var executionId = Guid.NewGuid();
        using var sqlite = new SqliteTestDatabase();
        var engine = new FakeExecutionEngine
        {
            SnapshotToReturn = new ExecutionSnapshot
            {
                ExecutionId = executionId.ToString(),
                WorkflowName = "wf",
                ActiveStates = ["action"],
                IsCompleted = false,
                IsCancelled = false,
                IsFailed = false
            },
            GraphJsonToReturn = """{"nodes":[{"id":"a","nodeType":"Action","startedAt":"2026-01-01T00:00:00Z"}]}"""
        };
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = engine,
                DisplayIds = new FakeDisplayIdService(),
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(Guid.NewGuid()),
                DedupService = new FakeCommandDedupService(null),
                Executions = new FakeExecutionRepository(),
                Definitions = new StubDefinitionRepository(),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
            });
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));

        // Act
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sut.AwaitLocalExecutionLoadAsync(executionId, TimeSpan.FromMilliseconds(50), cts.Token));

        // Assert
        Assert.Equal(0, engine.UnloadCalls);
        Assert.NotNull(engine.SnapshotToReturn);
    }

    /// <summary>非 Wait Running が無い無進捗が timeout を超えたら Unload し投影は Running のまま。</summary>
    [Fact]
    public async Task AwaitLocalExecutionLoadAsync_WhenNoProgressTimeout_UnloadsWithoutCompleting()
    {
        // Arrange
        var executionId = Guid.NewGuid();
        using var sqlite = new SqliteTestDatabase();
        var engine = new FakeExecutionEngine
        {
            SnapshotToReturn = new ExecutionSnapshot
            {
                ExecutionId = executionId.ToString(),
                WorkflowName = "wf",
                ActiveStates = ["stuck"],
                IsCompleted = false,
                IsCancelled = false,
                IsFailed = false
            },
            GraphJsonToReturn = """{"nodes":[{"id":"a","nodeType":"Action"}]}"""
        };
        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = Guid.NewGuid(),
                GraphHash = DummyGraphHash,
                Status = "Running",
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            }
        };
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = engine,
                DisplayIds = new FakeDisplayIdService(),
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(Guid.NewGuid()),
                DedupService = new FakeCommandDedupService(null),
                Executions = executionRepo,
                Definitions = new StubDefinitionRepository(),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
            });

        // Act
        await sut.AwaitLocalExecutionLoadAsync(executionId, TimeSpan.FromMilliseconds(50), CancellationToken.None);

        // Assert
        Assert.True(engine.UnloadCalls >= 1);
        Assert.Null(engine.SnapshotToReturn);
        Assert.Empty(executionRepo.Updates);
    }

    /// <summary>
    /// 分岐の子の終わりを待つ親は、落ち着いたら無進捗の上限を待たずに、打ち切らずに降ろす。
    /// 子を作る処理が動いている間は、Engine の待ち（<see cref="IExecutionEngine.WaitForSettledAsync"/>）が戻らない。
    /// </summary>
    [Fact]
    public async Task AwaitLocalExecutionLoadAsync_WhenParentWaitsForForkChildren_UnloadsWithoutTimeout()
    {
        // Arrange
        var executionId = Guid.NewGuid();
        var engineId = executionId.ToString();
        using var sqlite = new SqliteTestDatabase();
        var engine = new FakeExecutionEngine
        {
            SnapshotToReturn = new ExecutionSnapshot
            {
                ExecutionId = engineId,
                WorkflowName = "wf",
                ActiveStates = [],
                IsCompleted = false,
                IsCancelled = false,
                IsFailed = false
            },
            CheckpointToExport = CreateMinimalCheckpoint(
                engineId, phase: ExecutionPhase.Parked, checkpointSeq: 7)
        };
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = engine,
                DisplayIds = new FakeDisplayIdService(),
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(Guid.NewGuid()),
                DedupService = new FakeCommandDedupService(null),
                Executions = new FakeExecutionRepository(),
                Definitions = new StubDefinitionRepository(),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                CheckpointStore = new FakeExecutionCheckpointStore
                {
                    DocumentById = new ExecutionCheckpointDocument
                    {
                        ExecutionId = executionId,
                        CheckpointJson = JsonSerializer.Serialize(
                            CreateMinimalCheckpoint(engineId, phase: ExecutionPhase.Parked, checkpointSeq: 7),
                            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
                        SchemaVersion = ExecutionRuntimeCheckpoint.CurrentSchemaVersion,
                        UpdatedAt = DateTime.UtcNow
                    }
                },
            });

        // Act
        await sut.AwaitLocalExecutionLoadAsync(executionId, TimeSpan.FromMinutes(10), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Equal(1, engine.UnloadCalls);
        Assert.Equal(0, engine.AbortCalls);
    }

    /// <summary>無進捗の上限がステップの保存の途中に当たったら、打ち切らずに保存の終わりを待ってから、休止として降ろす。</summary>
    [Fact]
    public async Task AwaitLocalExecutionLoadAsync_WhenTimeoutHitsStepSave_WaitsForSaveWithoutAbort()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new TerminalCheckScenario(sqlite, ExecutionProjectionStatuses.Running, owned: true);
        scenario.Engine.SnapshotToReturn = new ExecutionSnapshot
        {
            ExecutionId = "engine",
            WorkflowName = "wf",
            ActiveStates = [],
            IsCompleted = false,
            IsCancelled = false,
            IsFailed = false
        };
        scenario.Engine.GraphJsonToReturn = RunningPersistScenario.WaitingGraph;
        scenario.Engine.IsSavingStep = true;
        scenario.Engine.ParkedUnloadResults.Enqueue(ParkedUnloadResult.Busy);

        // Act
        await scenario.Service.AwaitLocalExecutionLoadAsync(
            scenario.ExecutionId,
            TimeSpan.FromMilliseconds(50),
            CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Equal(1, scenario.Engine.UnloadCalls);
        Assert.Equal(0, scenario.Engine.AbortCalls);
    }

    /// <summary>上限まで待っても保存が終わらなければ、保存に失敗した実行として打ち切る。lease 切れの後に引き継がせるため。</summary>
    [Fact]
    public async Task AwaitLocalExecutionLoadAsync_WhenStepSaveNeverEnds_AbortsAsSaveFailure()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new TerminalCheckScenario(sqlite, ExecutionProjectionStatuses.Running, owned: true);
        scenario.Engine.SnapshotToReturn = new ExecutionSnapshot
        {
            ExecutionId = "engine",
            WorkflowName = "wf",
            ActiveStates = [],
            IsCompleted = false,
            IsCancelled = false,
            IsFailed = false
        };
        scenario.Engine.GraphJsonToReturn = RunningPersistScenario.WaitingGraph;
        scenario.Engine.IsSavingStep = true;
        scenario.Engine.IsStepSaveStuck = true;
        scenario.Engine.ParkedUnloadResults.Enqueue(ParkedUnloadResult.Busy);

        // Act
        await scenario.Service.AwaitLocalExecutionLoadAsync(
            scenario.ExecutionId,
            TimeSpan.FromMilliseconds(50),
            CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Equal(1, scenario.Engine.AbortCalls);
        Assert.True(scenario.Service.HasStepSaveFailure(scenario.ExecutionId));
    }

    /// <summary>降ろす直前に再開が入ってまた進み始めたら、打ち切らずに待ちに戻り、もう一度休止してから降ろす。</summary>
    [Fact]
    public async Task AwaitLocalExecutionLoadAsync_WhenResumedJustBeforeUnload_WaitsAgainWithoutAbort()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new RunningPersistScenario("await");
        scenario.Engine.ParkedUnloadResults.Enqueue(ParkedUnloadResult.Busy);

        // Act
        await scenario.RunAsync(sqlite);

        // Assert
        Assert.Equal(1, scenario.Engine.UnloadCalls);
        Assert.Equal(0, scenario.Engine.AbortCalls);
        Assert.Equal(0, scenario.Checkpoints.GenerationUpsertCalls);
    }

    /// <summary>watchdog Unload 後の WORKER Cancel は Engine Cancel を適用できる。</summary>
    [Fact]
    public async Task CancelAsync_AfterNoProgressWatchdogUnload_AppliesWorkerCancel()
    {
        // Arrange
        var executionId = Guid.NewGuid();
        using var sqlite = new SqliteTestDatabase();
        var ownership = OwnedBy(executionId);
        var engine = new FakeExecutionEngine
        {
            SnapshotToReturn = new ExecutionSnapshot
            {
                ExecutionId = executionId.ToString(),
                WorkflowName = "wf",
                ActiveStates = ["stuck"],
                IsCompleted = false,
                IsCancelled = false,
                IsFailed = false
            },
            GraphJsonToReturn = """{"nodes":[{"id":"a","nodeType":"Action"}]}"""
        };
        var display = new FakeDisplayIdService { ResolveResultExecution = executionId };
        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = Guid.NewGuid(),
                DefinitionVersionId = Guid.NewGuid(),
                GraphHash = DummyGraphHash,
                Status = ExecutionProjectionStatuses.Running,
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            }
        };
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = engine,
                DisplayIds = display,
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(Guid.NewGuid()),
                DedupService = new FakeCommandDedupService(null),
                Executions = executionRepo,
                Definitions = StubDefinitionRepositoryFactory.ForDefinition(
                    Guid.NewGuid(),
                    TestTenantIds.T1TenantId,
                    "def"),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                OwnershipTracker = ownership,
            });
        await sut.AwaitLocalExecutionLoadAsync(executionId, TimeSpan.FromMilliseconds(50), CancellationToken.None);

        // Act
        // watchdog 後はメモリ未ロード。WORKER Cancel は checkpoint が無ければ失敗し得るため、
        // 再ロード可能なスナップショットを戻してから Cancel する（所有 seed 相当）。
        engine.SnapshotToReturn = new ExecutionSnapshot
        {
            ExecutionId = executionId.ToString(),
            WorkflowName = "wf",
            ActiveStates = ["stuck"],
            IsCompleted = false,
            IsCancelled = false,
            IsFailed = false
        };
        await sut.CancelAsync(
            executionId.ToString("D"),
            idempotencyKey: null,
            new CommandRequestContext("WORKER", "/internal/execution-work-items", WorkItemId: Guid.NewGuid()),
            CancellationToken.None);

        // Assert
        Assert.True(engine.CancelCalled);
    }

    /// <summary>
    /// 終端した子の記録では、子が書いた vars のパスと値・完了した状態・終端 output を Fork の子コーディネータへ渡す。引き継いだだけの値は含めない。
    /// </summary>
    [Fact]
    public async Task EndOwnedSessionAsync_WhenTerminal_NotifiesForkChildWithBranchWritesOnly()
    {
        // Arrange
        var executionId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeef2");
        var parent = WorkflowExecutionContext.Create(null, "root-1");
        parent.SetVar("$.vars.customer", "c-1");
        parent.SetStateOutput("Receive", "r-1");
        var branch = WorkflowExecutionContext.CreateForkBranch(
            new ForkBranchStart(null, parent.ExportForkParentContext()),
            "def");
        branch.SetVar("$.vars.order.status", "charged");
        branch.SetStateOutput("Charge", "ok");
        branch.SetWorkflowOutput(new Dictionary<string, object?> { ["done"] = true });
        var checkpointContext = branch.ExportCheckpoint();
        var coordinator = new FakeForkChildCoordinator();
        var engine = new FakeExecutionEngine
        {
            SnapshotToReturn = new ExecutionSnapshot
            {
                ExecutionId = executionId.ToString(),
                WorkflowName = "wf",
                ActiveStates = Array.Empty<string>(),
                IsCompleted = true,
                IsCancelled = false,
                IsFailed = false
            },
            GraphJsonToReturn = "{\"nodes\":[]}",
            CheckpointToExport = new ExecutionRuntimeCheckpoint
            {
                IsCompleted = true,
                ExecutionId = executionId.ToString(),
                DefinitionName = "def",
                ActiveStates = Array.Empty<string>(),
                StateOccurrences = new Dictionary<string, int>(),
                AppliedPublishClientEventIds = Array.Empty<Guid>(),
                AppliedCancelClientEventIds = Array.Empty<Guid>(),
                Context = checkpointContext,
                Graph = new CheckpointGraphData { Nodes = [], Edges = [] },
                Join = new CheckpointJoinData
                {
                    JoinStateResults = new Dictionary<string, IReadOnlyDictionary<string, CheckpointJoinObserved>>(),
                    JoinSourceNodeIds = new Dictionary<string, IReadOnlyDictionary<string, string>>(),
                    StartedJoins = Array.Empty<string>()
                },
                PendingWaits = Array.Empty<CheckpointPendingWait>()
            }
        };
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildTerminalProjectionService(sqlite, engine, coordinator, executionId);

        // Act
        await sut.EndOwnedSessionAsync(executionId, CancellationToken.None);

        // Assert
        var notified = Assert.Single(coordinator.ChildTerminalNotifications);
        Assert.Equal(executionId, notified.ChildExecutionId);
        Assert.Equal(ExecutionProjectionStatuses.Completed, notified.Status);
        Assert.True(JsonDocument.Parse(notified.OutputJson!).RootElement.GetProperty("done").GetBoolean());
        using var states = JsonDocument.Parse(notified.StatesJson!);
        Assert.Equal(["Charge"], states.RootElement.EnumerateObject().Select(prop => prop.Name));
        using var vars = JsonDocument.Parse(notified.VarsJson!);
        var write = Assert.Single(vars.RootElement.EnumerateArray().ToList());
        Assert.Equal(["order", "status"], write.GetProperty("path").EnumerateArray().Select(segment => segment.GetString()));
        Assert.Equal("charged", write.GetProperty("value").GetString());
    }

    /// <summary>
    /// 何も書かずに終端した子の記録では、states / vars / output を null で Fork の子コーディネータへ渡す。
    /// </summary>
    [Fact]
    public async Task EndOwnedSessionAsync_WhenTerminalWithoutWrites_NotifiesForkChildWithNulls()
    {
        // Arrange
        var executionId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeef3");

        var coordinator = new FakeForkChildCoordinator();
        var engine = new FakeExecutionEngine
        {
            SnapshotToReturn = new ExecutionSnapshot
            {
                ExecutionId = executionId.ToString(),
                WorkflowName = "wf",
                ActiveStates = Array.Empty<string>(),
                IsCompleted = true,
                IsCancelled = false,
                IsFailed = false
            },
            GraphJsonToReturn = "{\"nodes\":[]}",
            CheckpointToExport = CreateMinimalCheckpoint(executionId.ToString(), ended: (Completed: true, false, false))
        };
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildTerminalProjectionService(sqlite, engine, coordinator, executionId);

        // Act
        await sut.EndOwnedSessionAsync(executionId, CancellationToken.None);

        // Assert
        var notified = Assert.Single(coordinator.ChildTerminalNotifications);
        Assert.Null(notified.OutputJson);
        Assert.Null(notified.StatesJson);
        Assert.Null(notified.VarsJson);
    }

    /// <summary>終端の記録の Fork 子通知テスト用に、Running の実行行と Fork の子コーディネータを持つ ExecutionService を作る。</summary>
    private static ExecutionService BuildTerminalProjectionService(
        SqliteTestDatabase sqlite,
        FakeExecutionEngine engine,
        FakeForkChildCoordinator coordinator,
        Guid executionId) =>
        BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = engine,
                DisplayIds = new FakeDisplayIdService(),
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(executionId),
                DedupService = new FakeCommandDedupService(null),
                Executions = new FakeExecutionRepository
                {
                    ByIdResult = new ExecutionRow
                    {
                        ExecutionId = executionId,
                        TenantId = TestTenantIds.T1TenantId,
                        DefinitionId = Guid.NewGuid(),
                        GraphHash = DummyGraphHash,
                        Status = "Running",
                        StartedAt = DateTime.UtcNow,
                        UpdatedAt = DateTime.UtcNow,
                        CancelRequested = false,
                    }
                },
                Definitions = new StubDefinitionRepository(),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                ForkChildCoordinator = coordinator,
                OwnershipTracker = OwnedBy(executionId),
            });

    /// <summary>イベント公開で冪等一致かつ有効行があるとき副作用なく即時終了する。</summary>
    [Fact]
    public async Task PublishEventAsync_WhenDedupHitAndExistingNotNull_ReturnsEarly_WithoutSideEffects()
    {
        // Arrange
        var executionId = Guid.NewGuid();

        var dedupKey = new CommandDedupKey
        {
            DedupKey = "k1",
            Endpoint = "POST /v1/executions/events",
            IdempotencyKey = "idem"
        };

        var dedupRepo = new FakeCommandDedupRepository
        {
            NextFindValid = new CommandDedupRow
            {
                DedupKey = dedupKey.DedupKey,
                Endpoint = dedupKey.Endpoint,
                IdempotencyKey = dedupKey.IdempotencyKey,
                RequestHash = null,
                StatusCode = 204,
                ResponseBody = null,
                CreatedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddHours(1)
            }
        };

        var engine = new FakeExecutionEngine();
        var display = new FakeDisplayIdService { ResolveResultExecution = executionId };
        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = Guid.NewGuid(),
                GraphHash = DummyGraphHash,
                Status = "Running",
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                CancelRequested = false,
            }
        };
        var eventStore = new FakeEventStoreRepository();

        var sut = MakeSut(
            dedupService: new FakeCommandDedupService(dedupKey),
            dedupRepo: dedupRepo,
            engine: engine,
            display: display,
            executionRepo: executionRepo,
            eventStore: eventStore);

        // Act
        await sut.PublishEventAsync(idOrUuid: "X", eventName: "Approve", idempotencyKey: "idem", new CommandRequestContext("POST", "/v1/executions/events"), CancellationToken.None);

        // Assert
        Assert.Null(engine.PublishEventLastName);
        Assert.Empty(executionRepo.Updates);
        Assert.Empty(eventStore.Appended);
        Assert.Empty(dedupRepo.SavedRows);
    }

    /// <summary>解決後に実行行がないとき未検出例外を投げる。</summary>
    [Fact]
    public async Task PublishEventAsync_WhenExecutionMissingAfterResolve_ThrowsNotFoundException()
    {
        // Arrange
        var executionId = Guid.NewGuid();

        var engine = new FakeExecutionEngine();
        var display = new FakeDisplayIdService { ResolveResultExecution = executionId };
        var executionRepo = new FakeExecutionRepository { ByIdResult = null };
        var eventStore = new FakeEventStoreRepository();

        var sut = MakeSut(
            dedupService: new FakeCommandDedupService(null),
            dedupRepo: new FakeCommandDedupRepository(),
            engine: engine,
            display: display,
            executionRepo: executionRepo,
            eventStore: eventStore);

        // Act & Assert
        await Assert.ThrowsAsync<NotFoundException>(() =>
            sut.PublishEventAsync(idOrUuid: "X", eventName: "Approve", idempotencyKey: null, new CommandRequestContext("POST", "/v1/executions/events"), CancellationToken.None));

        Assert.Null(engine.PublishEventLastExecutionId);
        Assert.Null(engine.PublishEventLastName);
    }

    /// <summary>ResumeWaitNode の InvalidOperationException は 422（ApiValidationException）に写像する。</summary>
    [Fact]
    public async Task ResumeNodeAsync_WhenEngineRejects_ThrowsApiValidationException()
    {
        // Arrange
        var executionId = Guid.NewGuid();
        var defId = Guid.NewGuid();
        const string engineMessage = "Event 'reject' is not allowed for Wait state 'flow.approve.wait'.";
        var engine = new FakeExecutionEngine
        {
            SnapshotToReturn = new ExecutionSnapshot
            {
                ExecutionId = executionId.ToString(),
                WorkflowName = "wf",
                ActiveStates = ["flow.approve.wait"],
                IsCompleted = false,
                IsCancelled = false,
                IsFailed = false
            },
            GraphJsonToReturn =
                """
                {"nodes":[
                  {"nodeId":"wait-1","nodeName":"flow.approve.wait","nodeType":"Wait","startedAt":"2026-05-26T00:00:00Z","allowedEvents":["approve","reject"]}
                ]}
                """,
            ResumeWaitNodeExceptionToThrow = new InvalidOperationException(engineMessage)
        };

        var ownership = new ExecutionOwnershipTracker();
        ownership.Set(executionId, "worker-1", 1);
        var sut = MakeSut(
            dedupService: new FakeCommandDedupService(null),
            dedupRepo: new FakeCommandDedupRepository { NextFindValid = null },
            engine: engine,
            display: new FakeDisplayIdService { ResolveResultExecution = executionId },
            executionRepo: new FakeExecutionRepository
            {
                ByIdResult = new ExecutionRow
                {
                    ExecutionId = executionId,
                    TenantId = TestTenantIds.T1TenantId,
                    DefinitionId = defId,
                    GraphHash = DummyGraphHash,
                    Status = "Running",
                    StartedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow,
                    CancelRequested = false,
                }
            },
            eventStore: new FakeEventStoreRepository(),
            // 実行グラフの待機は reject を許すが、Engine が拒む（照合を通った後の Engine の拒否を 422 に写す）。
            options: new MakeSutOptions { WaitRepo = new FakeExecutionWaitRepository(), OwnershipTracker = ownership });

        // Act
        var ex = await Assert.ThrowsAsync<ApiValidationException>(() =>
            sut.ResumeNodeAsync(
                idOrUuid: "X",
                nodeId: "wait-1",
                resumeKey: "reject",
                idempotencyKey: null,
                new CommandRequestContext("WORKER", "/internal", WorkItemId: Guid.NewGuid()),
                CancellationToken.None));

        // Assert
        Assert.Equal(engineMessage, ex.Message);
        Assert.IsType<InvalidOperationException>(ex.InnerException);
    }

    /// <summary>取消で Engine が AlreadyApplied のときも終端を記録し、冪等 event_store 追記が 1 回だけ行われる。</summary>
    [Fact]
    public async Task CancelAsync_WhenEngineAlreadyApplied_RecordsTerminal_AndSingleDedupAppend()
    {
        // Arrange
        var executionId = Guid.NewGuid();
        var defId = Guid.NewGuid();
        var dedupKey = new CommandDedupKey
        {
            DedupKey = "k1",
            Endpoint = "POST /v1/executions/cancel",
            IdempotencyKey = "idem"
        };

        var expectedClientEventId = ClientEventIdResolver.FromIdempotencyKey("idem", new FixedIdGenerator(Guid.NewGuid()));

        var engine = new FakeExecutionEngine
        {
            CancelAlreadyAppliedWhenClientEventIdEquals = expectedClientEventId,
            SnapshotToReturn = new ExecutionSnapshot
            {
                ExecutionId = executionId.ToString(),
                WorkflowName = "wf",
                ActiveStates = Array.Empty<string>(),
                IsCompleted = false,
                IsCancelled = true,
                IsFailed = false
            },
            GraphJsonToReturn = "{\"nodes\":[]}"
        };

        var display = new FakeDisplayIdService { ResolveResultExecution = executionId };
        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = defId,
                GraphHash = DummyGraphHash,
                Status = "Running",
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                CancelRequested = false,
            }
        };

        var eventStore = new FakeEventStoreRepository();
        var sut = MakeSut(
            dedupService: new FakeCommandDedupService(dedupKey),
            dedupRepo: new FakeCommandDedupRepository { NextFindValid = null },
            engine: engine,
            display: display,
            executionRepo: executionRepo,
            eventStore: eventStore,
            new MakeSutOptions { OwnershipTracker = OwnedBy(executionId) });

        // Act
        await sut.CancelAsync(idOrUuid: "X", idempotencyKey: "idem", WorkerContext(), CancellationToken.None);

        // Assert
        Assert.Equal(expectedClientEventId, engine.CancelAsyncLastClientEventId);
        Assert.True(engine.CancelCalled);
        Assert.Single(executionRepo.TerminalStatuses);
        Assert.Single(eventStore.Appended);
        Assert.Equal(EventStoreEventType.WorkflowCancelled, eventStore.Appended[0].Type);
        Assert.Equal(executionId, eventStore.Appended[0].ExecutionId);
    }

    /// <summary>応答取得で実行識別子を解決できないとき未検出例外を投げる。</summary>
    [Fact]
    public async Task GetExecutionResponseAsync_WhenResolveReturnsNull_ThrowsNotFoundException()
    {
        // Arrange
        var engine = new FakeExecutionEngine();
        var display = new FakeDisplayIdService { ResolveResultExecution = null };
        var executionRepo = new FakeExecutionRepository();
        var eventStore = new FakeEventStoreRepository();

        var sut = MakeSut(
            dedupService: new FakeCommandDedupService(null),
            dedupRepo: new FakeCommandDedupRepository(),
            engine: engine,
            display: display,
            executionRepo: executionRepo,
            eventStore: eventStore);

        // Act & Assert
        await Assert.ThrowsAsync<NotFoundException>(() =>
            sut.GetExecutionResponseAsync(idOrUuid: "X", CancellationToken.None));
    }

    /// <summary>応答取得で実行行がないとき未検出例外を投げる。</summary>
    [Fact]
    public async Task GetExecutionResponseAsync_WhenExecutionMissing_ThrowsNotFoundException()
    {
        // Arrange
        var engine = new FakeExecutionEngine();
        var uuid = Guid.NewGuid();
        var display = new FakeDisplayIdService { ResolveResultExecution = uuid };
        var executionRepo = new FakeExecutionRepository { ByIdResult = null };
        var eventStore = new FakeEventStoreRepository();

        var sut = MakeSut(
            dedupService: new FakeCommandDedupService(null),
            dedupRepo: new FakeCommandDedupRepository(),
            engine: engine,
            display: display,
            executionRepo: executionRepo,
            eventStore: eventStore);

        // Act & Assert
        await Assert.ThrowsAsync<NotFoundException>(() =>
            sut.GetExecutionResponseAsync(idOrUuid: "X", CancellationToken.None));
    }

    /// <summary>表示用識別子がないとき識別子文字列へフォールバックする。</summary>
    [Fact]
    public async Task GetExecutionResponseAsync_WhenDisplayIdMissing_FallsBackToUuidString()
    {
        // Arrange
        var engine = new FakeExecutionEngine();
        var uuid = Guid.NewGuid();
        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = uuid,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = Guid.NewGuid(),
                GraphHash = DummyGraphHash,
                Status = "Running",
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                CancelRequested = false,
            }
        };

        var display = new FakeDisplayIdService
        {
            ResolveResultExecution = uuid,
            GetDisplayIdResult = null
        };
        var eventStore = new FakeEventStoreRepository();

        var sut = MakeSut(
            dedupService: new FakeCommandDedupService(null),
            dedupRepo: new FakeCommandDedupRepository(),
            engine: engine,
            display: display,
            executionRepo: executionRepo,
            eventStore: eventStore);

        // Act
        var res = await sut.GetExecutionResponseAsync(idOrUuid: "X", CancellationToken.None);

        // Assert
        Assert.Equal(uuid.ToString("D"), res.DisplayId);
        Assert.Equal(uuid, res.ResourceId);
        Assert.Equal("ACTIVE", res.Status);
    }

    /// <summary>スナップショットがないときグラフ取得で未検出例外を投げる。</summary>
    [Fact]
    public async Task GetGraphJsonAsync_WhenSnapshotMissing_ThrowsNotFoundException()
    {
        // Arrange
        var engine = new FakeExecutionEngine();
        var uuid = Guid.NewGuid();
        var display = new FakeDisplayIdService { ResolveResultExecution = uuid };
        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = uuid,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = Guid.NewGuid(),
                GraphHash = DummyGraphHash,
                Status = "Running",
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                CancelRequested = false,
            }
        };
        var eventStore = new FakeEventStoreRepository();

        var sut = MakeSut(
            dedupService: new FakeCommandDedupService(null),
            dedupRepo: new FakeCommandDedupRepository(),
            engine: engine,
            display: display,
            executionRepo: executionRepo,
            eventStore: eventStore);

        // Act & Assert
        await Assert.ThrowsAsync<NotFoundException>(() =>
            sut.GetGraphJsonAsync(idOrUuid: "X", CancellationToken.None));
    }

    /// <summary>グラフ取得時に識別子を解決できないとき未検出例外を投げる。</summary>
    [Fact]
    public async Task GetGraphJsonAsync_WhenResolveReturnsNull_ThrowsNotFoundException()
    {
        // Arrange
        var engine = new FakeExecutionEngine();
        var display = new FakeDisplayIdService { ResolveResultExecution = null };
        var executionRepo = new FakeExecutionRepository();
        var eventStore = new FakeEventStoreRepository();

        var sut = MakeSut(
            dedupService: new FakeCommandDedupService(null),
            dedupRepo: new FakeCommandDedupRepository(),
            engine: engine,
            display: display,
            executionRepo: executionRepo,
            eventStore: eventStore);

        // Act & Assert
        await Assert.ThrowsAsync<NotFoundException>(() =>
            sut.GetGraphJsonAsync(idOrUuid: "X", CancellationToken.None));
    }

    /// <summary>グラフ取得時に実行行がないとき未検出例外を投げる。</summary>
    [Fact]
    public async Task GetGraphJsonAsync_WhenExecutionMissing_ThrowsNotFoundException()
    {
        // Arrange
        var engine = new FakeExecutionEngine();
        var uuid = Guid.NewGuid();
        var display = new FakeDisplayIdService { ResolveResultExecution = uuid };
        var executionRepo = new FakeExecutionRepository { ByIdResult = null };
        var eventStore = new FakeEventStoreRepository();

        var sut = MakeSut(
            dedupService: new FakeCommandDedupService(null),
            dedupRepo: new FakeCommandDedupRepository(),
            engine: engine,
            display: display,
            executionRepo: executionRepo,
            eventStore: eventStore);

        // Act & Assert
        await Assert.ThrowsAsync<NotFoundException>(() =>
            sut.GetGraphJsonAsync(idOrUuid: "X", CancellationToken.None));
    }

    /// <summary>グラフ取得時、スナップショットの graphJson をそのまま返す。</summary>
    [Fact]
    public async Task GetGraphJsonAsync_ReturnsGraphJsonAsIs()
    {
        // Arrange
        var uuid = Guid.NewGuid();
        var display = new FakeDisplayIdService { ResolveResultExecution = uuid };
        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = uuid,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = Guid.NewGuid(),
                GraphHash = DummyGraphHash,
                Status = "Running",
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                CancelRequested = false,
            },
            SnapshotByExecutionId = new ExecutionGraphSnapshotRow
            {
                ExecutionId = uuid,
                GraphJson = "{\"nodes\":[],\"edges\":[{\"from\":\"a1\",\"to\":\"b1\",\"type\":0}]}"
            }
        };

        var sut = MakeSut(
            dedupService: new FakeCommandDedupService(null),
            dedupRepo: new FakeCommandDedupRepository(),
            engine: new FakeExecutionEngine(),
            display: display,
            executionRepo: executionRepo,
            eventStore: new FakeEventStoreRepository());

        // Act
        var graphJson = await sut.GetGraphJsonAsync(idOrUuid: "X", CancellationToken.None);

        // Assert
        Assert.Equal("{\"nodes\":[],\"edges\":[{\"from\":\"a1\",\"to\":\"b1\",\"type\":0}]}", graphJson);
    }

    /// <summary>Wait 一覧は graph と同じ未検出条件で例外を投げる。</summary>
    [Fact]
    public async Task GetExecutionWaitsAsync_WhenSnapshotMissing_ThrowsNotFoundException()
    {
        // Arrange
        var engine = new FakeExecutionEngine();
        var uuid = Guid.NewGuid();
        var display = new FakeDisplayIdService { ResolveResultExecution = uuid };
        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = uuid,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = Guid.NewGuid(),
                GraphHash = DummyGraphHash,
                Status = "Running",
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                CancelRequested = false,
            }
        };

        var sut = MakeSut(
            dedupService: new FakeCommandDedupService(null),
            dedupRepo: new FakeCommandDedupRepository(),
            engine: engine,
            display: display,
            executionRepo: executionRepo,
            eventStore: new FakeEventStoreRepository());

        // Act / Assert
        await Assert.ThrowsAsync<NotFoundException>(() =>
            sut.GetExecutionWaitsAsync(idOrUuid: "X", CancellationToken.None));
    }

    /// <summary>Wait 一覧は graph JSON から未完了 Wait だけを射影する。</summary>
    [Fact]
    public async Task GetExecutionWaitsAsync_MapsActiveWaitsFromGraphJson()
    {
        // Arrange
        var uuid = Guid.NewGuid();
        var display = new FakeDisplayIdService { ResolveResultExecution = uuid };
        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = uuid,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = Guid.NewGuid(),
                GraphHash = DummyGraphHash,
                Status = "Waiting",
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                CancelRequested = false,
            },
            SnapshotByExecutionId = new ExecutionGraphSnapshotRow
            {
                ExecutionId = uuid,
                GraphJson =
                    """
                    {
                      "nodes": [
                        {
                          "nodeId": "wait-1",
                          "nodeName": "Hold",
                          "nodeType": "Wait",
                          "startedAt": "2020-01-01T00:00:00Z",
                          "completedAt": null,
                          "fact": null,
                          "allowedEvents": ["go"]
                        }
                      ]
                    }
                    """
            }
        };

        var sut = MakeSut(
            dedupService: new FakeCommandDedupService(null),
            dedupRepo: new FakeCommandDedupRepository(),
            engine: new FakeExecutionEngine(),
            display: display,
            executionRepo: executionRepo,
            eventStore: new FakeEventStoreRepository());

        // Act
        var response = await sut.GetExecutionWaitsAsync(idOrUuid: "X", CancellationToken.None);

        // Assert
        Assert.Single(response.Waits);
        Assert.Equal("wait-1", response.Waits[0].NodeId);
        Assert.Equal(["go"], response.Waits[0].AllowedEvents);
    }

    /// <summary>投影がすでに Completed の遅い Resume は 204 相当で終わり、Engine を呼ばない。</summary>
    [Fact]
    public async Task ResumeNodeAsync_WhenAlreadyCompleted_DoesNotCallResumeWaitNode()
    {
        var executionId = Guid.NewGuid();
        using var sqlite = new SqliteTestDatabase();
        var engine = new FakeExecutionEngine { SnapshotToReturn = null };
        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = Guid.NewGuid(),
                GraphHash = DummyGraphHash,
                Status = "Completed",
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                CancelRequested = false,
            }
        };

        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = engine,
                DisplayIds = new FakeDisplayIdService { ResolveResultExecution = executionId },
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(Guid.NewGuid()),
                DedupService = new FakeCommandDedupService(null),
                Executions = executionRepo,
                Definitions = new StubDefinitionRepository(),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
            });

        await sut.ResumeNodeAsync(
            idOrUuid: "X",
            nodeId: "node-1",
            resumeKey: "go",
            idempotencyKey: null,
            new CommandRequestContext("POST", "/v1/executions"),
            CancellationToken.None);

        Assert.Null(engine.ResumeWaitNodeLastExecutionId);
        Assert.Empty(executionRepo.Updates);
    }

    /// <summary>Drain 後に Completed になった遅い Resume も hydrate せず終わる。</summary>
    [Fact]
    public async Task ResumeNodeAsync_WhenCompletedAfterDrain_DoesNotCallResumeWaitNode()
    {
        var executionId = Guid.NewGuid();
        using var sqlite = new SqliteTestDatabase();
        var engine = new FakeExecutionEngine { SnapshotToReturn = null };
        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = Guid.NewGuid(),
                GraphHash = DummyGraphHash,
                Status = "Running",
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                CancelRequested = false,
            },
            OnGetById = static (row, call) =>
            {
                if (call >= 2)
                    row.Status = "Completed";
            }
        };

        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = engine,
                DisplayIds = new FakeDisplayIdService { ResolveResultExecution = executionId },
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(Guid.NewGuid()),
                DedupService = new FakeCommandDedupService(null),
                Executions = executionRepo,
                Definitions = new StubDefinitionRepository(),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
            });

        await sut.ResumeNodeAsync(
            idOrUuid: "X",
            nodeId: "node-1",
            resumeKey: "go",
            idempotencyKey: null,
            new CommandRequestContext("WORKER", "/internal", WorkItemId: Guid.NewGuid()),
            CancellationToken.None);

        Assert.Null(engine.ResumeWaitNodeLastExecutionId);
        Assert.Empty(executionRepo.Updates);
    }

    /// <summary>一覧で表示用識別子が空値の行は識別子文字列を表示値に使う。</summary>
    [Fact]
    public async Task ListPagedAsync_WhenDisplayIdMissing_FallsBackToExecutionIdString()
    {
        // Arrange
        var w1 = new ExecutionRow
        {
            ExecutionId = Guid.NewGuid(),
            TenantId = TestTenantIds.T1TenantId,
            DefinitionId = Guid.NewGuid(),
            GraphHash = DummyGraphHash,
            Status = "Running",
            StartedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            CancelRequested = false,
        };
        var w2 = new ExecutionRow
        {
            ExecutionId = Guid.NewGuid(),
            TenantId = TestTenantIds.T1TenantId,
            DefinitionId = Guid.NewGuid(),
            GraphHash = DummyGraphHash,
            Status = "Completed",
            StartedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            CancelRequested = true,
        };

        var executionRepo = new FakeExecutionRepository
        {
            ListWithDisplayIdsPageResult = (2, new List<(ExecutionRow Execution, string? DisplayId, bool Waiting)>
            {
                (w1, null, false),
                (w2, "WF-DISP-2", true)
            })
        };

        var sut = MakeSut(
            dedupService: new FakeCommandDedupService(null),
            dedupRepo: new FakeCommandDedupRepository(),
            engine: new FakeExecutionEngine(),
            display: new FakeDisplayIdService(),
            executionRepo: executionRepo,
            eventStore: new FakeEventStoreRepository());

        // Act
        var page = await sut.ListPagedAsync(new ExecutionListPageQuery(new PageQuery(0, 10), new SortQuery(null, null), null, null, null), CancellationToken.None);

        // Assert
        Assert.Equal(1, executionRepo.ListWithDisplayIdsPageCalls);
        Assert.Equal(2, page.Items.Count);
        Assert.Equal(w1.ExecutionId.ToString("D"), page.Items[0].DisplayId);
        Assert.Equal(w1.ExecutionId, page.Items[0].ResourceId);
        Assert.Equal("ACTIVE", page.Items[0].Status);
        Assert.Equal(w2.ExecutionId, page.Items[1].ResourceId);
        Assert.Equal("WF-DISP-2", page.Items[1].DisplayId);
        Assert.True(page.Items[1].CancelRequested);
    }

    /// <summary>ページングで総件数と件数上限から続き有無を切り替える。</summary>
    [Fact]
    public async Task ListPagedAsync_HasMore_AndHasNotMore()
    {
        // Arrange
        var w1 = new ExecutionRow
        {
            ExecutionId = Guid.NewGuid(),
            TenantId = TestTenantIds.T1TenantId,
            DefinitionId = Guid.NewGuid(),
            GraphHash = DummyGraphHash,
            Status = "Running",
            StartedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        var w2 = new ExecutionRow
        {
            ExecutionId = Guid.NewGuid(),
            TenantId = TestTenantIds.T1TenantId,
            DefinitionId = Guid.NewGuid(),
            GraphHash = DummyGraphHash,
            Status = "Running",
            StartedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        var executionRepo = new FakeExecutionRepository
        {
            ListWithDisplayIdsPageResult = (3, new List<(ExecutionRow Execution, string? DisplayId, bool Waiting)> { (w1, null, false), (w2, null, false) })
        };

        var sut = MakeSut(
            dedupService: new FakeCommandDedupService(null),
            dedupRepo: new FakeCommandDedupRepository(),
            engine: new FakeExecutionEngine(),
            display: new FakeDisplayIdService(),
            executionRepo: executionRepo,
            eventStore: new FakeEventStoreRepository());

        // Act
        var page = await sut.ListPagedAsync(new ExecutionListPageQuery(new PageQuery(0, 2), new SortQuery(null, null), null, null, null), CancellationToken.None);

        // Assert
        Assert.Equal(3, page.TotalCount);
        Assert.True(page.HasMore);
        Assert.Equal(2, page.Items.Count);

        executionRepo.ListWithDisplayIdsPageResult = (2, new List<(ExecutionRow Execution, string? DisplayId, bool Waiting)> { (w1, null, false), (w2, null, false) });

        // Act
        var page2 = await sut.ListPagedAsync(new ExecutionListPageQuery(new PageQuery(0, 2), new SortQuery(null, null), null, null, null), CancellationToken.None);

        // Assert
        Assert.Equal(2, page2.TotalCount);
        Assert.False(page2.HasMore);
    }

    /// <summary>定義 ID フィルタに一致しない場合は件数 0（リポジトリが空結果を返す）。</summary>
    [Fact]
    public async Task ListPagedAsync_DefinitionIdFilter_NoMatches_ReturnsEmptyPage()
    {
        // Arrange
        var unknownDefId = Guid.NewGuid();
        var executionRepo = new FakeExecutionRepository
        {
            ListWithDisplayIdsPageResult = (0, new List<(ExecutionRow Execution, string? DisplayId, bool Waiting)>())
        };
        var sut = MakeSut(
            dedupService: new FakeCommandDedupService(null),
            dedupRepo: new FakeCommandDedupRepository(),
            engine: new FakeExecutionEngine(),
            display: new FakeDisplayIdService(),
            executionRepo: executionRepo,
            eventStore: new FakeEventStoreRepository());

        // Act
        var page = await sut.ListPagedAsync(new ExecutionListPageQuery(new PageQuery(0, 10), new SortQuery(null, null), null, unknownDefId, null), CancellationToken.None);

        // Assert
        Assert.Equal(0, page.TotalCount);
        Assert.Empty(page.Items);
        Assert.False(page.HasMore);
    }

    /// <summary>グラフ文字列からノード種別と状態と補完識別子を組み立てる。</summary>
    [Fact]
    public async Task GetExecutionViewAsync_Success_BuildsNodesAndGraphIdFallbacks()
    {
        // Arrange
        var executionId = Guid.NewGuid();
        var defId = Guid.NewGuid();

        var graphJson =
            "{\"nodes\":[" +
            "{\"nodeId\":\"n1\",\"nodeName\":null,\"nodeType\":\"Task\",\"startedAt\":\"2020-01-01T00:00:00Z\",\"completedAt\":null,\"fact\":null,\"input\":{\"seed\":1},\"output\":{\"next\":2},\"occurrence\":2,\"workerId\":\"wk-1\",\"waitKey\":\"resume-1\",\"canceledByExecution\":false}," +
            "{\"nodeId\":null,\"nodeName\":\"S2\",\"nodeType\":\"Wait\",\"startedAt\":\"2020-01-01T00:00:00Z\",\"completedAt\":\"2020-01-01T00:00:00Z\",\"fact\":\"Cancelled\"}" +
            ",{\"nodeId\":\"n3\",\"nodeName\":\"S3\",\"nodeType\":\"Task\",\"startedAt\":\"2020-01-01T00:00:00Z\",\"completedAt\":\"2020-01-01T00:00:00Z\",\"fact\":\"SomeOtherFact\"}," +
            "{\"nodeId\":\"n4\",\"nodeName\":\"S4\",\"nodeType\":\"End\",\"startedAt\":\"2020-01-01T00:00:00Z\",\"completedAt\":\"2020-01-01T00:00:00Z\",\"fact\":\"Completed\"}," +
            "{\"nodeId\":\"n5\",\"nodeName\":\"S5\",\"nodeType\":\"Join\",\"startedAt\":\"2020-01-01T00:00:00Z\",\"completedAt\":\"2020-01-01T00:00:00Z\",\"fact\":\"Joined\"}" +
            "]}";

        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = defId,
                GraphHash = DummyGraphHash,
                Status = "Running",
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                CancelRequested = false,
            },
            SnapshotByExecutionId = new ExecutionGraphSnapshotRow
            {
                ExecutionId = executionId,
                GraphJson = graphJson,
                UpdatedAt = DateTime.UtcNow
            }
        };

        var display = new FakeDisplayIdService
        {
            ResolveResultExecution = executionId,
            GetDisplayIdResult = null
        };

        var sut = MakeSut(
            dedupService: new FakeCommandDedupService(null),
            dedupRepo: new FakeCommandDedupRepository(),
            engine: new FakeExecutionEngine(),
            display: display,
            executionRepo: executionRepo,
            eventStore: new FakeEventStoreRepository());

        // Act
        var view = await sut.GetExecutionViewAsync(idOrUuid: "X", CancellationToken.None);

        // Assert
        Assert.Equal(executionId.ToString("D"), view.ResourceId);
        Assert.Equal(executionId.ToString("D"), view.DisplayId); // displayId fallback
        Assert.Equal(defId.ToString("D"), view.GraphId); // graphId fallback

        Assert.Equal(5, view.Nodes.Count);
        Assert.Equal("n1", view.Nodes[0].NodeId);
        Assert.Equal("Task", view.Nodes[0].NodeType);
        Assert.Equal("RUNNING", view.Nodes[0].Status);
        Assert.Equal(2, view.Nodes[0].Occurrence);
        Assert.Equal("wk-1", view.Nodes[0].WorkerId);
        Assert.Equal("resume-1", view.Nodes[0].WaitKey);
        Assert.False(view.Nodes[0].CanceledByExecution);

        Assert.Equal(string.Empty, view.Nodes[1].NodeId);
        Assert.Equal("Wait", view.Nodes[1].NodeType);
        Assert.Equal("CANCELED", view.Nodes[1].Status);
        Assert.True(view.Nodes[1].CanceledByExecution);

        Assert.Equal("n3", view.Nodes[2].NodeId);
        Assert.Equal("Task", view.Nodes[2].NodeType);
        Assert.Equal("SUCCEEDED", view.Nodes[2].Status); // default branch of MapNodeStatus
        Assert.False(view.Nodes[2].CanceledByExecution);

        Assert.Equal("n4", view.Nodes[3].NodeId);
        Assert.Equal("End", view.Nodes[3].NodeType);
        Assert.Equal("SUCCEEDED", view.Nodes[3].Status); // Completed -> SUCCEEDED
        Assert.False(view.Nodes[3].CanceledByExecution);

        Assert.Equal("n5", view.Nodes[4].NodeId);
        Assert.Equal("Join", view.Nodes[4].NodeType);
        Assert.Equal("SUCCEEDED", view.Nodes[4].Status); // Joined -> SUCCEEDED
        Assert.False(view.Nodes[4].CanceledByExecution);
    }

    /// <summary>グラフ文字列が空白のみのときノード一覧は空になる。</summary>
    [Theory]
    [InlineData("   ")]
    [InlineData("\t")]
    public async Task GetExecutionViewAsync_WhenGraphJsonIsWhitespace_ReturnsEmptyNodes(string graphJson)
    {
        // Arrange
        var executionId = Guid.NewGuid();
        var defId = Guid.NewGuid();

        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = defId,
                GraphHash = DummyGraphHash,
                Status = "Running",
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                CancelRequested = false,
            },
            SnapshotByExecutionId = new ExecutionGraphSnapshotRow
            {
                ExecutionId = executionId,
                GraphJson = graphJson,
                UpdatedAt = DateTime.UtcNow
            }
        };

        var display = new FakeDisplayIdService { ResolveResultExecution = executionId, GetDisplayIdResult = null };

        var sut = MakeSut(
            dedupService: new FakeCommandDedupService(null),
            dedupRepo: new FakeCommandDedupRepository(),
            engine: new FakeExecutionEngine(),
            display: display,
            executionRepo: executionRepo,
            eventStore: new FakeEventStoreRepository());

        // Act
        var view = await sut.GetExecutionViewAsync(idOrUuid: "X", CancellationToken.None);

        // Assert
        Assert.Empty(view.Nodes);
    }

    /// <summary>グラフ文字列が不正なとき例外にせずノード一覧を空にする。</summary>
    [Fact]
    public async Task GetExecutionViewAsync_WhenGraphJsonInvalid_ReturnsEmptyNodes()
    {
        // Arrange
        var executionId = Guid.NewGuid();
        var defId = Guid.NewGuid();

        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = defId,
                GraphHash = DummyGraphHash,
                Status = "Running",
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                CancelRequested = false,
            },
            SnapshotByExecutionId = new ExecutionGraphSnapshotRow
            {
                ExecutionId = executionId,
                GraphJson = "{not-json",
                UpdatedAt = DateTime.UtcNow
            }
        };

        var display = new FakeDisplayIdService { ResolveResultExecution = executionId, GetDisplayIdResult = null };

        var sut = MakeSut(
            dedupService: new FakeCommandDedupService(null),
            dedupRepo: new FakeCommandDedupRepository(),
            engine: new FakeExecutionEngine(),
            display: display,
            executionRepo: executionRepo,
            eventStore: new FakeEventStoreRepository());

        // Act
        var view = await sut.GetExecutionViewAsync(idOrUuid: "X", CancellationToken.None);

        // Assert
        Assert.Empty(view.Nodes);
    }

    /// <summary>ノード属性が空値のときノード一覧は空になる。</summary>
    [Fact]
    public async Task GetExecutionViewAsync_WhenNodesPropertyIsNull_ReturnsEmptyNodes()
    {
        // Arrange
        var executionId = Guid.NewGuid();
        var defId = Guid.NewGuid();

        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = defId,
                GraphHash = DummyGraphHash,
                Status = "Running",
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                CancelRequested = false,
            },
            SnapshotByExecutionId = new ExecutionGraphSnapshotRow
            {
                ExecutionId = executionId,
                GraphJson = "{\"nodes\":null}",
                UpdatedAt = DateTime.UtcNow
            }
        };

        var display = new FakeDisplayIdService { ResolveResultExecution = executionId, GetDisplayIdResult = null };

        var sut = MakeSut(
            dedupService: new FakeCommandDedupService(null),
            dedupRepo: new FakeCommandDedupRepository(),
            engine: new FakeExecutionEngine(),
            display: display,
            executionRepo: executionRepo,
            eventStore: new FakeEventStoreRepository());

        // Act
        var view = await sut.GetExecutionViewAsync(idOrUuid: "X", CancellationToken.None);

        // Assert
        Assert.Empty(view.Nodes);
    }

    /// <summary>ノード属性が空配列のときノード一覧は空になる。</summary>
    [Fact]
    public async Task GetExecutionViewAsync_WhenNodesArrayEmpty_ReturnsEmptyNodes()
    {
        // Arrange
        var executionId = Guid.NewGuid();
        var defId = Guid.NewGuid();

        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = defId,
                GraphHash = DummyGraphHash,
                Status = "Running",
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                CancelRequested = false,
            },
            SnapshotByExecutionId = new ExecutionGraphSnapshotRow
            {
                ExecutionId = executionId,
                GraphJson = "{\"nodes\":[]}",
                UpdatedAt = DateTime.UtcNow
            }
        };

        var display = new FakeDisplayIdService { ResolveResultExecution = executionId, GetDisplayIdResult = null };

        var sut = MakeSut(
            dedupService: new FakeCommandDedupService(null),
            dedupRepo: new FakeCommandDedupRepository(),
            engine: new FakeExecutionEngine(),
            display: display,
            executionRepo: executionRepo,
            eventStore: new FakeEventStoreRepository());

        // Act
        var view = await sut.GetExecutionViewAsync(idOrUuid: "X", CancellationToken.None);

        // Assert
        Assert.Empty(view.Nodes);
    }

    /// <summary>スナップショット行がないとき表示取得で未検出例外を投げる。</summary>
    [Fact]
    public async Task GetExecutionViewAsync_WhenSnapshotMissing_ThrowsNotFoundException()
    {
        // Arrange
        var executionId = Guid.NewGuid();
        var defId = Guid.NewGuid();

        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = defId,
                GraphHash = DummyGraphHash,
                Status = "Running",
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                CancelRequested = false,
            },
            SnapshotByExecutionId = null
        };

        var display = new FakeDisplayIdService { ResolveResultExecution = executionId };

        var sut = MakeSut(
            dedupService: new FakeCommandDedupService(null),
            dedupRepo: new FakeCommandDedupRepository(),
            engine: new FakeExecutionEngine(),
            display: display,
            executionRepo: executionRepo,
            eventStore: new FakeEventStoreRepository());

        // Act & Assert
        await Assert.ThrowsAsync<NotFoundException>(() => sut.GetExecutionViewAsync(idOrUuid: "X", CancellationToken.None));
    }

    /// <summary>実行識別子を解決できないとき表示取得で未検出例外を投げる。</summary>
    [Fact]
    public async Task GetExecutionViewAsync_WhenResolveReturnsNull_ThrowsNotFoundException()
    {
        // Arrange
        var executionId = Guid.NewGuid();
        var defId = Guid.NewGuid();

        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = defId,
                GraphHash = DummyGraphHash,
                Status = "Running",
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                CancelRequested = false,
            }
        };

        var display = new FakeDisplayIdService { ResolveResultExecution = null };

        var sut = MakeSut(
            dedupService: new FakeCommandDedupService(null),
            dedupRepo: new FakeCommandDedupRepository(),
            engine: new FakeExecutionEngine(),
            display: display,
            executionRepo: executionRepo,
            eventStore: new FakeEventStoreRepository());

        // Act & Assert
        await Assert.ThrowsAsync<NotFoundException>(() => sut.GetExecutionViewAsync(idOrUuid: "X", CancellationToken.None));
    }

    /// <summary>解決後に実行行がないとき表示取得で未検出例外を投げる。</summary>
    [Fact]
    public async Task GetExecutionViewAsync_WhenExecutionMissing_ThrowsNotFoundException()
    {
        // Arrange
        var executionId = Guid.NewGuid();
        var defId = Guid.NewGuid();

        var executionRepo = new FakeExecutionRepository { ByIdResult = null };

        var display = new FakeDisplayIdService
        {
            ResolveResultExecution = executionId,
            ResolveResultDefinition = defId,
            GetDisplayIdResult = null
        };

        var sut = MakeSut(
            dedupService: new FakeCommandDedupService(null),
            dedupRepo: new FakeCommandDedupRepository(),
            engine: new FakeExecutionEngine(),
            display: display,
            executionRepo: executionRepo,
            eventStore: new FakeEventStoreRepository());

        // Act & Assert
        await Assert.ThrowsAsync<NotFoundException>(() => sut.GetExecutionViewAsync(idOrUuid: "X", CancellationToken.None));
    }

    /// <summary>
    /// エンジン未載荷かつ checkpoint が seed `{}` の Running は、未 Start として hydrate せず Cancelled 終端する。
    /// </summary>
    [Fact]
    public async Task CancelAsync_WhenEngineRuntimeMissing_AndExecutionRunning_TerminatesUnstarted()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = BuildUnstartedCancelScenario(sqlite, coordinator: null);

        // Act
        await CancelUnstartedAsWorkerAsync(scenario);

        // Assert
        Assert.False(scenario.Engine.CancelCalled);
        Assert.Equal(0, scenario.Engine.RestoreCalls);
        Assert.Equal(ExecutionProjectionStatuses.Cancelled, scenario.Executions.Updates[^1].Status);
        Assert.Contains(scenario.EventStore.Appended, e => e.Type == EventStoreEventType.WorkflowCancelled);
        Assert.Contains(scenario.ExecutionId, scenario.WorkQueue.CompletedStartExecutionIds);
        Assert.DoesNotContain(scenario.WorkQueue.Items, item => item.Kind == ExecutionWorkItemKinds.Start);
    }

    /// <summary>
    /// 開始前の分岐の子を Cancel すると、同じトランザクションで枝を Cancelled にして親へ知らせる
    /// （枝が Running のまま残り、親の合流が待ち続けることを防ぐ）。
    /// 下の子への Cancel は開始前の判定より前に 1 回だけ積み、終端のトランザクションでは積み直さない。
    /// </summary>
    [Fact]
    public async Task CancelAsync_WhenUnstartedForkChild_NotifiesParentInTransactionAndCascadesOnce()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var coordinator = new FakeForkChildCoordinator();
        var scenario = BuildUnstartedCancelScenario(sqlite, coordinator);

        // Act
        await CancelUnstartedAsWorkerAsync(scenario);

        // Assert
        Assert.Equal(
            [(scenario.ExecutionId, ExecutionProjectionStatuses.Cancelled)],
            coordinator.NotifiedChildStatuses);
        Assert.Equal([scenario.ExecutionId], coordinator.CascadeCancelParentIds);
        Assert.Empty(coordinator.InTransactionCascadeCancelParentIds);
    }

    /// <summary>所有を持ったままの開始前の Cancel は、書く前に所有を確かめてから Cancelled にする。</summary>
    [Fact]
    public async Task CancelAsync_WhenUnstartedAndOwnershipHeld_TerminatesAfterOwnershipCheck()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = BuildUnstartedCancelScenario(sqlite, coordinator: null);

        // Act
        await CancelUnstartedAsWorkerAsync(scenario);

        // Assert
        Assert.Equal(1, scenario.Checkpoints.LockOwnershipCalls);
        Assert.Equal(ExecutionProjectionStatuses.Cancelled, Assert.Single(scenario.Executions.Updates).Status);
    }

    /// <summary>
    /// 開始前と判定したあとに所有を失っていたら、別の Worker が進めた実行を上書きせず、
    /// 実行の状態・監査イベント・checkpoint・枝のどれも書かずに例外を投げる。
    /// </summary>
    [Fact]
    public async Task CancelAsync_WhenUnstartedButOwnershipLost_ThrowsWithoutWriting()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var coordinator = new FakeForkChildCoordinator();
        var scenario = BuildUnstartedCancelScenario(sqlite, coordinator);
        scenario.Checkpoints.LockOwnershipResult = false;

        // Act
        await Assert.ThrowsAsync<ExecutionOwnershipLostException>(() => CancelUnstartedAsWorkerAsync(scenario));

        // Assert
        AssertNothingWrittenAsUnstarted(scenario);
        Assert.Empty(coordinator.NotifiedChildStatuses);
    }

    /// <summary>
    /// 開始前と判定したあとに実行が終端になっていたら、終端を上書きせず、Engine にも載せずに例外なく終える（要件1.4）。
    /// Checkpoint には触れず（グラフが追いついていれば、所有を手放すときに消える）、Completed なので WorkflowCancelled は足さない。
    /// </summary>
    [Fact]
    public async Task CancelAsync_WhenCompletedAfterUnstartedCheck_DoesNotOverwriteTerminal()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var coordinator = new FakeForkChildCoordinator();
        var scenario = BuildUnstartedCancelScenario(sqlite, coordinator);
        // 入口で読んだ実行行（Running）を古いまま残し、DB の実行行だけが終端になった場面にする。
        scenario.Executions.BeforeLock = row => scenario.Executions.ByIdResult = new ExecutionRow
        {
            ExecutionId = row.ExecutionId,
            TenantId = row.TenantId,
            DefinitionId = row.DefinitionId,
            GraphHash = DummyGraphHash,
            Status = ExecutionProjectionStatuses.Completed,
            StartedAt = row.StartedAt,
            UpdatedAt = row.UpdatedAt
        };

        // Act
        await CancelUnstartedAsWorkerAsync(scenario);

        // Assert
        Assert.Equal(ExecutionProjectionStatuses.Completed, scenario.Executions.ByIdResult!.Status);
        Assert.Empty(scenario.Executions.Updates);
        Assert.Empty(scenario.EventStore.Appended);
        Assert.Empty(scenario.WorkQueue.CompletedStartExecutionIds);
        Assert.False(scenario.Engine.CancelCalled);
        Assert.Equal(0, scenario.Engine.RestoreCalls);
        Assert.Equal(0, scenario.Checkpoints.DeleteCalls);
        Assert.Empty(coordinator.NotifiedChildStatuses);
    }

    /// <summary>
    /// 開始前と判定したあとに正当な checkpoint が保存されていたら、開始前として終端にせず、Engine に載せて Cancel する。
    /// </summary>
    [Fact]
    public async Task CancelAsync_WhenCheckpointSavedAfterUnstartedCheck_CancelsThroughEngine()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var coordinator = new FakeForkChildCoordinator();
        var scenario = BuildUnstartedCancelScenario(sqlite, coordinator);
        scenario.Executions.BeforeLock = row => scenario.Checkpoints.DocumentById = new ExecutionCheckpointDocument
        {
            ExecutionId = row.ExecutionId,
            CheckpointJson = JsonSerializer.Serialize(
                CreateMinimalCheckpoint(row.ExecutionId.ToString("D")),
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
            CheckpointSeq = 1,
            SchemaVersion = ExecutionRuntimeCheckpoint.CurrentSchemaVersion,
            UpdatedAt = DateTime.UtcNow
        };

        // Act
        await CancelUnstartedAsWorkerAsync(scenario);

        // Assert
        Assert.Equal(1, scenario.Engine.RestoreCalls);
        Assert.True(scenario.Engine.CancelCalled);
        Assert.Equal(0, scenario.Checkpoints.DeleteCalls);
        Assert.Empty(scenario.WorkQueue.CompletedStartExecutionIds);
        Assert.Equal([ExecutionProjectionStatuses.Cancelled], coordinator.NotifiedChildStatuses.Select(x => x.Status));
    }

    /// <summary>ほかの処理が保存のゲート（再開の適用にも使う）を持つ間は、Engine に復元しない。復元と Run の間に再開を割り込ませないため。</summary>
    [Fact]
    public async Task CancelAsync_WhenSaveGateHeld_RestoresOnlyAfterGateReleased()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = BuildUnstartedCancelScenario(sqlite, new FakeForkChildCoordinator());
        var executionId = scenario.Executions.ByIdResult!.ExecutionId;
        scenario.Checkpoints.DocumentById = new ExecutionCheckpointDocument
        {
            ExecutionId = executionId,
            CheckpointJson = JsonSerializer.Serialize(
                CreateMinimalCheckpoint(executionId.ToString("D")),
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
            CheckpointSeq = 1,
            SchemaVersion = ExecutionRuntimeCheckpoint.CurrentSchemaVersion,
            UpdatedAt = DateTime.UtcNow
        };
        var gate = await ExecutionCheckpointService.EnterSaveGateAsync(executionId, CancellationToken.None);

        // Act
        var cancelling = CancelUnstartedAsWorkerAsync(scenario);
        await Task.WhenAny(cancelling, Task.Delay(TimeSpan.FromMilliseconds(300)));
        var restoresWhileHeld = scenario.Engine.RestoreCalls;
        gate.Dispose();
        await cancelling.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Equal(0, restoresWhileHeld);
        Assert.Equal(1, scenario.Engine.RestoreCalls);
    }

    /// <summary>開始前の終端として、実行の状態・監査イベント・開始の work item・checkpoint のどれも書いていないことを確かめる。</summary>
    /// <param name="scenario">対象の場面。</param>
    private static void AssertNothingWrittenAsUnstarted(UnstartedCancelScenario scenario)
    {
        Assert.Empty(scenario.Executions.Updates);
        Assert.Empty(scenario.EventStore.Appended);
        Assert.Empty(scenario.WorkQueue.CompletedStartExecutionIds);
        Assert.Equal(0, scenario.Checkpoints.DeleteCalls);
    }

    /// <summary>
    /// Engine に載った実行の Cancel で、終端を記録したのと同じトランザクションで親へ知らせる。取り消す前に Engine が完了していれば、Completed として知らせる。
    /// </summary>
    [Theory]
    [InlineData(ExecutionProjectionStatuses.Cancelled)]
    [InlineData(ExecutionProjectionStatuses.Completed)]
    public async Task CancelAsync_WhenEngineLoaded_NotifiesParentInTransaction(string status)
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var executionId = Guid.NewGuid();
        var coordinator = new FakeForkChildCoordinator();
        var engine = new FakeExecutionEngine
        {
            SnapshotToReturn = new ExecutionSnapshot
            {
                ExecutionId = executionId.ToString(),
                WorkflowName = "wf",
                ActiveStates = [],
                IsCompleted = status == ExecutionProjectionStatuses.Completed,
                IsCancelled = status == ExecutionProjectionStatuses.Cancelled,
                IsFailed = false
            }
        };
        var sut = BuildChildCompletedService(
            sqlite, executionId, engine, CreateRunningExecutionRepository(executionId), coordinator);

        // Act
        await sut.CancelAsync(
            executionId.ToString("D"),
            idempotencyKey: null,
            new CommandRequestContext("WORKER", "/internal/execution-work-items", WorkItemId: Guid.NewGuid()),
            CancellationToken.None);

        // Assert
        Assert.Equal([(executionId, status)], coordinator.NotifiedChildStatuses);
    }

    /// <summary>定義 ID は解決できるが行が無いとき未検出例外を投げる。</summary>
    [Fact]
    public async Task StartAsync_WhenDefinitionRowMissingAfterResolve_ThrowsNotFound()
    {
        // Arrange
        var defUuid = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");
        var display = new FakeDisplayIdService { ResolveResultDefinition = defUuid };
        var sut = MakeSut(
            new FakeCommandDedupService(null),
            new FakeCommandDedupRepository(),
            new FakeExecutionEngine(),
            display,
            new FakeExecutionRepository(),
            new FakeEventStoreRepository());

        // Act & Assert
        await Assert.ThrowsAsync<NotFoundException>(() =>
            sut.StartAsync(
                new StartExecutionRequest { DefinitionId = "DEF-1" },
                idempotencyKey: null,
                new CommandRequestContext("POST", "/v1/executions"),
                CancellationToken.None));
    }

    /// <summary>永続化失敗時はトランザクションをロールバックして再送出する。</summary>
    [Fact]
    public async Task StartAsync_WhenEventStoreAppendFails_RethrowsAfterRollback()
    {
        // Arrange
        var defUuid = Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee");
        var display = new FakeDisplayIdService { ResolveResultDefinition = defUuid };
        var eventStore = new FakeEventStoreRepository { ThrowFromAppendWithDb = new InvalidOperationException("db fail") };
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = new FakeExecutionEngine(),
                DisplayIds = display,
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(Guid.NewGuid()),
                DedupService = new FakeCommandDedupService(null),
                Executions = new FakeExecutionRepository(),
                Definitions = StubDefinitionRepositoryFactory.ForDefinition(defUuid, TestTenantIds.T1TenantId, "def"),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = eventStore,
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
            });

        // Act & Assert
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.StartAsync(
                new StartExecutionRequest { DefinitionId = "DEF-1" },
                idempotencyKey: null,
                new CommandRequestContext("POST", "/v1/executions"),
                CancellationToken.None));
    }

    /// <summary>存在確認でワークフローが無いとき未検出例外を投げる。</summary>
    [Fact]
    public async Task EnsureExecutionExistsAsync_Throws_WhenExecutionMissing()
    {
        // Arrange
        var sut = MakeSut(
            new FakeCommandDedupService(null),
            new FakeCommandDedupRepository(),
            new FakeExecutionEngine(),
            new FakeDisplayIdService(),
            new FakeExecutionRepository { ByIdResult = null },
            new FakeEventStoreRepository());

        // Act & Assert
        await Assert.ThrowsAsync<NotFoundException>(() =>
            sut.EnsureExecutionExistsAsync(Guid.NewGuid(), CancellationToken.None));
    }

    /// <summary>スナップショット JSON を execution ID で取得できる。</summary>
    [Fact]
    public async Task TryGetSnapshotGraphJsonByExecutionIdAsync_ReturnsGraphJson()
    {
        // Arrange
        var executionId = Guid.NewGuid();
        var executionRepo = new FakeExecutionRepository
        {
            SnapshotByExecutionId = new ExecutionGraphSnapshotRow
            {
                ExecutionId = executionId,
                GraphJson = """{"nodes":[]}""",
                UpdatedAt = DateTime.UtcNow
            }
        };
        var sut = MakeSut(
            new FakeCommandDedupService(null),
            new FakeCommandDedupRepository(),
            new FakeExecutionEngine(),
            new FakeDisplayIdService(),
            executionRepo,
            new FakeEventStoreRepository());

        // Act
        var json = await sut.TryGetSnapshotGraphJsonByExecutionIdAsync(executionId, CancellationToken.None);

        // Assert
        Assert.Equal("""{"nodes":[]}""", json);
    }

    /// <summary>スナップショット行が無いとき null を返す。</summary>
    [Fact]
    public async Task TryGetSnapshotGraphJsonByExecutionIdAsync_ReturnsNull_WhenMissing()
    {
        // Arrange
        var sut = MakeSut(
            new FakeCommandDedupService(null),
            new FakeCommandDedupRepository(),
            new FakeExecutionEngine(),
            new FakeDisplayIdService(),
            new FakeExecutionRepository { SnapshotByExecutionId = null },
            new FakeEventStoreRepository());

        // Act
        var json = await sut.TryGetSnapshotGraphJsonByExecutionIdAsync(Guid.NewGuid(), CancellationToken.None);

        // Assert
        Assert.Null(json);
    }

    /// <summary>実行行の status を execution ID で取得できる。</summary>
    [Fact]
    public async Task TryGetExecutionStatusByExecutionIdAsync_ReturnsStatus()
    {
        // Arrange
        var executionRepo = new FakeExecutionRepository
        {
            ExecutionStatus = "Running"
        };
        var sut = MakeSut(
            new FakeCommandDedupService(null),
            new FakeCommandDedupRepository(),
            new FakeExecutionEngine(),
            new FakeDisplayIdService(),
            executionRepo,
            new FakeEventStoreRepository());

        // Act
        var status = await sut.TryGetExecutionStatusByExecutionIdAsync(Guid.NewGuid(), CancellationToken.None);

        // Assert
        Assert.Equal("Running", status);
    }

    /// <summary>実行行が無いとき status は null。</summary>
    [Fact]
    public async Task TryGetExecutionStatusByExecutionIdAsync_ReturnsNull_WhenMissing()
    {
        // Arrange
        var sut = MakeSut(
            new FakeCommandDedupService(null),
            new FakeCommandDedupRepository(),
            new FakeExecutionEngine(),
            new FakeDisplayIdService(),
            new FakeExecutionRepository(),
            new FakeEventStoreRepository());

        // Act
        var status = await sut.TryGetExecutionStatusByExecutionIdAsync(Guid.NewGuid(), CancellationToken.None);

        // Assert
        Assert.Null(status);
    }

    private static ExecutionService MakeSut(
        FakeCommandDedupService dedupService,
        FakeCommandDedupRepository dedupRepo,
        FakeExecutionEngine engine,
        FakeDisplayIdService display,
        FakeExecutionRepository executionRepo,
        FakeEventStoreRepository eventStore,
        MakeSutOptions? options = null)
    {
        var sqlite = new SqliteTestDatabase();
        return BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = engine,
                DisplayIds = display,
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(Guid.NewGuid()),
                DedupService = dedupService,
                Executions = executionRepo,
                Definitions = new StubDefinitionRepository(),
                Dedup = dedupRepo,
                EventStore = eventStore,
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                ProjectionUpdateQueue = options?.ProjectionQueue,
                WaitRepo = options?.WaitRepo,
                OwnershipTracker = options?.OwnershipTracker,
            });
    }

    /// <summary>Worker として実行の所有を持つトラッカーを作る（Worker の Cancel は所有を必須にする）。</summary>
    /// <param name="executionId">所有する実行。</param>
    private static ExecutionOwnershipTracker OwnedBy(Guid executionId)
    {
        var ownership = new ExecutionOwnershipTracker();
        ownership.Set(executionId, "worker-1", 1);
        return ownership;
    }

    /// <summary><see cref="MakeSut"/> の任意依存。</summary>
    private sealed class MakeSutOptions
    {
        /// <summary>所有のトラッカー。Worker の Cancel では所有を持たせる。</summary>
        public ExecutionOwnershipTracker? OwnershipTracker { get; init; }

        public IExecutionProjectionUpdateQueue? ProjectionQueue { get; init; }
        public FakeExecutionWaitRepository? WaitRepo { get; init; }
    }

    private sealed class FakeForkChildCoordinator : IForkChildExecutionCoordinator
    {
        public List<Guid> DescendantIds { get; init; } = [];
        public ForkJoinEvaluation EvaluateJoinResult { get; set; } =
            new(ForkJoinEvaluationKind.Waiting, "Join1");
        public int EvaluateJoinCalls { get; private set; }

        public Task<ForkExpansionResult> ExpandForkAsync(ForkExpansionRequest request, CancellationToken ct) =>
            throw new NotSupportedException();

        /// <summary><see cref="NotifyChildTerminalAsync"/> に渡された引数（呼び出し順）。</summary>
        public List<(Guid ChildExecutionId, string Status, string? OutputJson, string? StatesJson, string? VarsJson)> ChildTerminalNotifications { get; } = [];

        /// <summary><see cref="ChildTerminalNotifications"/> の子と状態だけを取り出したもの。</summary>
        public IReadOnlyList<(Guid ChildExecutionId, string Status)> NotifiedChildStatuses =>
            [.. ChildTerminalNotifications.Select(x => (x.ChildExecutionId, x.Status))];

        public Task<bool> NotifyChildTerminalAsync(
            ICoreUnitOfWork uow,
            Guid childExecutionId,
            string status,
            string? outputJson,
            string? statesJson,
            string? varsJson,
            CancellationToken ct)
        {
            ChildTerminalNotifications.Add((childExecutionId, status, outputJson, statesJson, varsJson));
            return Task.FromResult(true);
        }

        /// <summary>設定時、<see cref="EvaluateJoinAsync"/> の始めに呼ぶ（合流の前に割り込む動きを作る）。</summary>
        public Action? OnEvaluateJoin { get; set; }

        public Task<ForkJoinEvaluation> EvaluateJoinAsync(
            Guid parentExecutionId,
            string forkNodeId,
            CancellationToken ct)
        {
            EvaluateJoinCalls++;
            OnEvaluateJoin?.Invoke();
            return EvaluateJoinDelay is { } delay
                ? DelayedEvaluateJoinAsync(delay, ct)
                : Task.FromResult(EvaluateJoinResult);
        }

        /// <summary>設定時、<see cref="EvaluateJoinAsync"/> はこの時間だけ待ってから返す（同時に処理される状況を作る）。</summary>
        public TimeSpan? EvaluateJoinDelay { get; init; }

        /// <summary><see cref="EvaluateJoinDelay"/> だけ待ってから <see cref="EvaluateJoinResult"/> を返す。</summary>
        private async Task<ForkJoinEvaluation> DelayedEvaluateJoinAsync(TimeSpan delay, CancellationToken ct)
        {
            await Task.Delay(delay, ct);
            return EvaluateJoinResult;
        }

        /// <summary><see cref="CascadeCancelToRunningChildrenAsync"/> に渡された親 execution ID（呼び出し順）。</summary>
        public List<Guid> CascadeCancelParentIds { get; } = [];

        public Task CascadeCancelToRunningChildrenAsync(Guid parentExecutionId, CancellationToken ct)
        {
            CascadeCancelParentIds.Add(parentExecutionId);
            return Task.CompletedTask;
        }

        /// <summary>参加中のトランザクションで呼ばれた <see cref="CascadeCancelToRunningChildrenAsync(ICoreUnitOfWork, Guid, CancellationToken)"/> の親 execution ID（呼び出し順）。</summary>
        public List<Guid> InTransactionCascadeCancelParentIds { get; } = [];

        public Task CascadeCancelToRunningChildrenAsync(ICoreUnitOfWork uow, Guid parentExecutionId, CancellationToken ct)
        {
            InTransactionCascadeCancelParentIds.Add(parentExecutionId);
            return Task.CompletedTask;
        }

        /// <summary><see cref="TryResolveChildWaitDeliveryAsync"/> の呼び出し回数。</summary>
        public int TryResolveChildWaitDeliveryCalls { get; private set; }

        public Task<ForkWaitDeliveryTarget?> TryResolveChildWaitDeliveryAsync(
            Guid requestedExecutionId,
            string? nodeId,
            string eventName,
            CancellationToken ct)
        {
            TryResolveChildWaitDeliveryCalls++;
            return Task.FromResult<ForkWaitDeliveryTarget?>(null);
        }

        public Task<string> ComposeReadModelGraphJsonAsync(
            Guid executionId,
            string baseGraphJson,
            CancellationToken ct) =>
            Task.FromResult(baseGraphJson);

        public Task<IReadOnlyList<Guid>> ListDescendantExecutionIdsAsync(
            Guid parentExecutionId,
            CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<Guid>>(DescendantIds);
    }

    /// <summary><see cref="BuildExecutionService"/> へ渡すテスト用依存。</summary>
    private sealed record ExecutionServiceTestDeps
    {
        /// <summary>設定時、組み立てた「動いている実行への再開」の入口を受け取る。</summary>
        public Action<ILoadedExecutionResumer>? OnResumerBuilt { get; init; }

        /// <summary>設定時、実行の記録（終端でない記録と終端の記録）のログの出力先にする。</summary>
        public ILoggerFactory? RecorderLoggers { get; init; }

        public required IExecutionEngine Engine { get; init; }
        public required IDisplayIdService DisplayIds { get; init; }
        public required IDefinitionCompilerService Compiler { get; init; }
        public required IIdGenerator IdGenerator { get; init; }
        public required ICommandDedupService DedupService { get; init; }
        public required IExecutionRepository Executions { get; init; }
        public required IDefinitionRepository Definitions { get; init; }
        public required ICommandDedupRepository Dedup { get; init; }
        public required IEventStoreRepository EventStore { get; init; }
        public required IEventDeliveryDedupRepository EventDeliveryDedup { get; init; }
        public IExecutionProjectionUpdateQueue? ProjectionUpdateQueue { get; init; }
        public IOptions<EventDeliveryRetryOptions>? EventDeliveryRetryOptions { get; init; }
        public IProjectAuthorizationService? ProjectAuthorization { get; init; }
        public FakeExecutionWaitRepository? WaitRepo { get; init; }
        public IForkChildExecutionCoordinator? ForkChildCoordinator { get; init; }
        public IExecutionWorkQueue? WorkQueue { get; init; }
        public IExecutionCheckpointStore? CheckpointStore { get; init; }
        public ExecutionOwnershipTracker? OwnershipTracker { get; init; }
        public IPrincipalResourceGrantStore? ResourceGrants { get; init; }
        public IPrincipalDataAccess? Principals { get; init; }
        public IAuditContext? AuditContext { get; init; }
        public IActionDeliveryPolicyResolver? DeliveryPolicies { get; init; }
    }

    /// <summary>組み立てる <see cref="ExecutionService"/> の、進まない復元の連続回数の上限。</summary>
    private const int MaxConsecutiveRestores = 3;

    /// <summary>テスト用の <see cref="ExecutionService"/> を組み立てる。</summary>
    private static ExecutionService BuildExecutionService(SqliteTestDatabase sqlite, ExecutionServiceTestDeps deps)
    {
        ArgumentNullException.ThrowIfNull(deps);
        var engine = deps.Engine;
        var displayIds = deps.DisplayIds;
        var compiler = deps.Compiler;
        var idGenerator = deps.IdGenerator;
        var dedupService = deps.DedupService;
        var executions = deps.Executions;
        var definitions = deps.Definitions;
        var dedup = deps.Dedup;
        var eventStore = deps.EventStore;
        var eventDeliveryDedup = deps.EventDeliveryDedup;
        var projectionUpdateQueue = deps.ProjectionUpdateQueue;
        var eventDeliveryRetryOptions = deps.EventDeliveryRetryOptions;
        var projectAuthorization = deps.ProjectAuthorization;
        var waitRepo = deps.WaitRepo;
        var forkChildCoordinator = deps.ForkChildCoordinator;
        var workQueue = deps.WorkQueue ?? new CapturingWorkQueue();
        var checkpointStore = deps.CheckpointStore;
        var ownershipTracker = deps.OwnershipTracker;

        if (displayIds is not IDisplayIdWriteService displayIdWrites)
            throw new InvalidOperationException("Test display id service must implement IDisplayIdWriteService.");

        var uowFactory = new TestCoreUnitOfWorkFactory(sqlite.Factory);
        var executor = new TestCoreTransactionExecutor(uowFactory);
        var retryOptions = eventDeliveryRetryOptions ?? DefaultEventDeliveryRetryOptions;
        var mutationPersistence = new ExecutionMutationPersistence(
            uowFactory,
            eventDeliveryDedup,
            retryOptions,
            UnitTestHttpContextAccessor(),
            NullLogger<ExecutionMutationPersistence>.Instance);

        if (sqlite.TenantAccessor.TenantId == TestTenantIds.DefaultTenantId)
        {
            // 一覧・読取の Project メンバー判定用に Principal を載せる（System 経路は呼び出し側で null に戻す）。
            sqlite.TenantAccessor.Set(TestTenantIds.T1Context with
            {
                PrincipalId = Guid.Parse("11111111-1111-4111-8111-111111111111")
            });
        }

        var runtimeAuth = new AllowAllRuntimePermissionAuthorization();
        var projectAuth = projectAuthorization ?? new AllowAllProjectAuthorizationService();
        var mutationAuth = new AllowAllExecutionMutationAuthorization();
        var authorization = new ExecutionAuthorizationGuard(
            runtimeAuth,
            mutationAuth,
            projectAuth,
            definitions,
            executor,
            new PrincipalResourceGrantAuthorization(
                deps.ResourceGrants ?? new EmptyPrincipalResourceGrantStore(),
                sqlite.TenantAccessor,
                deps.Principals ?? new MissingPrincipalDataAccess()),
            sqlite.TenantAccessor,
            deps.Principals ?? new MissingPrincipalDataAccess());
        var checkpointStoreResolved = checkpointStore ?? new FakeExecutionCheckpointStore();
        var ownership = ownershipTracker ?? new ExecutionOwnershipTracker();
        var engineSession = new ExecutionEngineSession(
            engine,
            compiler,
            definitions,
            checkpointStoreResolved,
            executor,
            deps.DeliveryPolicies ?? new StubDeliveryPolicyResolver(),
            ownership,
            Options.Create(new ExecutionRestoreOptions { MaxConsecutiveRestores = MaxConsecutiveRestores }),
            NullLogger<ExecutionEngineSession>.Instance);
        var query = new ExecutionQueryService(
            displayIds,
            executions,
            new ExecutionSummaryRepository(),
            new ExecutionGraphProjectionRepository(executions),
            authorization,
            sqlite.TenantAccessor,
            eventStore,
            executor,
            forkChildCoordinator);
        var idempotency = new ExecutionIdempotencyService(
            dedupService,
            dedup,
            eventDeliveryDedup,
            sqlite.TenantAccessor,
            executor,
            retryOptions,
            new FixedCorrelationIdAccessor(),
            NullLogger<ExecutionIdempotencyService>.Instance);
        var waits = waitRepo ?? new FakeExecutionWaitRepository();
        var terminalWriteGuard = new ExecutionTerminalWriteGuard(executions, checkpointStoreResolved);
        var resumeRecorder = new ExecutionResumeRecorder(ownership, eventDeliveryDedup, eventStore);
        var recorderLoggers = deps.RecorderLoggers ?? NullLoggerFactory.Instance;
        var terminalRecorder = new ExecutionTerminalRecorder(
            engine, executions, waits, checkpointStoreResolved, terminalWriteGuard, resumeRecorder, recorderLoggers.CreateLogger<ExecutionTerminalRecorder>(), forkChildCoordinator);
        var progressRecorder = new ExecutionProgressRecorder(
            engine,
            ownership,
            executions,
            waits,
            checkpointStoreResolved,
            resumeRecorder,
            terminalRecorder,
            recorderLoggers.CreateLogger<ExecutionProgressRecorder>());
        var graphs = new ExecutionGraphProjectionRepository(executions);
        var checkpointProjector = new ExecutionCheckpointProjector(
            checkpointStoreResolved,
            graphs,
            executor,
            NullLogger<ExecutionCheckpointProjector>.Instance);
        var projection = new ExecutionProjectionOrchestrator(
            NullLogger<ExecutionProjectionOrchestrator>.Instance,
            checkpointProjector,
            projectionUpdateQueue);
        var snapshotFactory = new FakeExecutionSecuritySnapshotFactory(sqlite.TenantAccessor);
        var auditContext = deps.AuditContext ?? new FixedAuditContext();
        var lifecycle = new ExecutionLifecycleCommandService(
            engine,
            displayIds,
            compiler,
            idGenerator,
            executions,
            definitions,
            authorization,
            engineSession,
            snapshotFactory,
            sqlite.TenantAccessor,
            dedup,
            eventStore,
            eventDeliveryDedup,
            displayIdWrites,
            executor,
            mutationPersistence,
            NullLogger<ExecutionLifecycleCommandService>.Instance,
            checkpointStoreResolved,
            ownership,
            idempotency,
            auditContext,
            terminalWriteGuard,
            terminalRecorder,
            workQueue,
            forkChildCoordinator);
        var checkpointService = new ExecutionCheckpointService(
            engine,
            checkpointStoreResolved,
            ownership,
            executor,
            projection,
            NullLogger<ExecutionCheckpointService>.Instance,
            progressRecorder,
            terminalRecorder,
            sqlite.TenantAccessor);
        var forkJoin = new ExecutionForkJoinCoordinator(
            engine,
            executions,
            checkpointStoreResolved,
            executor,
            engineSession,
            projection,
            progressRecorder,
            terminalRecorder,
            checkpointProjector,
            NullLogger<ExecutionForkJoinCoordinator>.Instance,
            terminalWriteGuard,
            ownership,
            forkChildCoordinator);
        var waitEvents = new ExecutionWaitEventService(
            engine,
            displayIds,
            idGenerator,
            executions,
            waits,
            authorization,
            sqlite.TenantAccessor,
            dedup,
            executor,
            NullLogger<ExecutionWaitEventService>.Instance,
            idempotency,
            engineSession,
            ownership,
            resumeRecorder,
            forkJoin,
            auditContext,
            forkChildCoordinator,
            workQueue);
        deps.OnResumerBuilt?.Invoke(waitEvents);
        var ownershipSessions = new ExecutionOwnershipService(
            engine,
            checkpointStoreResolved,
            ownership,
            executor,
            projection,
            terminalRecorder,
            new LeftoverEngineCleaner(engine, ownership, NullLogger<LeftoverEngineCleaner>.Instance),
            sqlite.TenantAccessor,
            NullLogger<ExecutionOwnershipService>.Instance);
        var recovery = new ExecutionRecoveryService(
            executions,
            authorization,
            sqlite.TenantAccessor,
            executor,
            engineSession,
            NullLogger<ExecutionRecoveryService>.Instance);

        return new ExecutionService(
            query,
            projection,
            lifecycle,
            waitEvents,
            checkpointService,
            ownershipSessions,
            recovery);
    }

    /// <summary>Reader 付与テナントは Start（Executor）が 403。</summary>
    [Fact]
    public async Task StartAsync_ReaderGrant_ReturnsForbidden()
    {
        // Arrange
        var (sqlite, defId) = await SeedSharedDefinitionForStartAsync(ProjectAccessRole.Reader);
        var display = new FakeDisplayIdService { ResolveResultDefinition = defId };
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = new FakeExecutionEngine(),
                DisplayIds = display,
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(Guid.NewGuid()),
                DedupService = new FakeCommandDedupService(null),
                Executions = new FakeExecutionRepository(),
                Definitions = TestRepositoryFactory.CreateDefinitionRepository(),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                ProjectAuthorization = new ProjectAuthorizationService(
                    new ProjectRepository(new DefaultIdGenerator()),
                    sqlite.TenantAccessor,
                    new DenyTenantAdminAuthorization()),
            });

        // Act & Assert
        var ex = await Assert.ThrowsAsync<ForbiddenException>(() =>
            sut.StartAsync(
                new StartExecutionRequest { DefinitionId = defId.ToString("D") },
                idempotencyKey: null,
                new CommandRequestContext("POST", "/v1/executions"),
                CancellationToken.None));

        Assert.Equal("PROJECT_ACCESS_DENIED", ex.Code);
    }

    /// <summary>Executor 付与テナントは Start できる。</summary>
    [Fact]
    public async Task StartAsync_ExecutorGrant_Succeeds()
    {
        // Arrange
        var (sqlite, defId) = await SeedSharedDefinitionForStartAsync(ProjectAccessRole.Executor);
        var display = new FakeDisplayIdService { ResolveResultDefinition = defId };
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = new FakeExecutionEngine(),
                DisplayIds = display,
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(Guid.NewGuid()),
                DedupService = new FakeCommandDedupService(null),
                Executions = new FakeExecutionRepository(),
                Definitions = TestRepositoryFactory.CreateDefinitionRepository(),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                ProjectAuthorization = new ProjectAuthorizationService(
                    new ProjectRepository(new DefaultIdGenerator()),
                    sqlite.TenantAccessor,
                    new DenyTenantAdminAuthorization()),
            });

        // Act
        var response = await sut.StartAsync(
            new StartExecutionRequest { DefinitionId = defId.ToString("D") },
            idempotencyKey: null,
            new CommandRequestContext("POST", "/v1/executions"),
            CancellationToken.None);

        // Assert
        Assert.NotEqual(Guid.Empty, response.ResourceId);
    }

    /// <summary>
    /// テナント文脈に Principal の無い Worker からの子の開始は、親の開始者が子の定義の Project で Executor なら受理し、
    /// 子の実行は親の開始者を引き継ぐ。
    /// </summary>
    [Fact]
    public async Task StartAsync_FromParentExecution_WhenStarterIsProjectExecutor_AcceptsChild()
    {
        // Arrange
        var (sqlite, childDefinitionId) = await SeedSharedDefinitionForStartAsync(ProjectAccessRole.Executor);
        using var database = sqlite;
        var starterPrincipalId = sqlite.TenantAccessor.PrincipalId!.Value;
        var child = CreateChildStartSut(sqlite, childDefinitionId, starterPrincipalId);

        // Act
        await child.StartAsync();

        // Assert
        var added = Assert.Single(child.Executions.Added);
        var snapshot = ExecutionSecuritySnapshotJson.TryDeserialize(added.Execution.SecuritySnapshotJson);
        Assert.Equal(starterPrincipalId, snapshot?.StartedByPrincipalId);
    }

    /// <summary>親の開始者が子の定義の Project で Reader のみなら、子の開始は 403 で、子の実行を作らない。</summary>
    [Fact]
    public async Task StartAsync_FromParentExecution_WhenStarterIsProjectReader_ThrowsForbidden()
    {
        // Arrange
        var (sqlite, childDefinitionId) = await SeedSharedDefinitionForStartAsync(ProjectAccessRole.Reader);
        using var database = sqlite;
        var child = CreateChildStartSut(sqlite, childDefinitionId, sqlite.TenantAccessor.PrincipalId!.Value);

        // Act
        var ex = await Assert.ThrowsAsync<ForbiddenException>(child.StartAsync);

        // Assert
        Assert.Equal("PROJECT_ACCESS_DENIED", ex.Code);
        Assert.Empty(child.Executions.Added);
    }

    /// <summary>親の開始者が子の定義の Project に所属していなければ、子の開始は 404 で、子の実行を作らない。</summary>
    [Fact]
    public async Task StartAsync_FromParentExecution_WhenStarterIsNotProjectMember_ThrowsNotFound()
    {
        // Arrange
        var (sqlite, childDefinitionId) = await SeedSharedDefinitionForStartAsync(ProjectAccessRole.Executor);
        using var database = sqlite;
        var child = CreateChildStartSut(sqlite, childDefinitionId, starterPrincipalId: Guid.NewGuid());

        // Act
        await Assert.ThrowsAsync<NotFoundException>(child.StartAsync);

        // Assert
        Assert.Empty(child.Executions.Added);
    }

    /// <summary>親の開始者が無効化されていれば、所属が残っていても子の開始は 403 で、子の実行を作らない。</summary>
    [Fact]
    public async Task StartAsync_FromParentExecution_WhenStarterIsDisabled_ThrowsPrincipalInactive()
    {
        // Arrange
        var (sqlite, childDefinitionId) = await SeedSharedDefinitionForStartAsync(ProjectAccessRole.Executor);
        using var database = sqlite;
        var child = CreateChildStartSut(
            sqlite,
            childDefinitionId,
            sqlite.TenantAccessor.PrincipalId!.Value,
            starterDisabledAt: DateTime.UtcNow);

        // Act
        var ex = await Assert.ThrowsAsync<ForbiddenException>(child.StartAsync);

        // Assert
        Assert.Equal("PRINCIPAL_INACTIVE", ex.Code);
        Assert.Empty(child.Executions.Added);
    }

    /// <summary>子の定義が親の開始者の実行リソース許可の外なら、所属があっても子の開始は 403 で、子の実行を作らない。</summary>
    [Fact]
    public async Task StartAsync_FromParentExecution_WhenChildIsOutsideStarterGrant_ThrowsResourceGrantDenied()
    {
        // Arrange
        var (sqlite, childDefinitionId) = await SeedSharedDefinitionForStartAsync(ProjectAccessRole.Executor);
        using var database = sqlite;
        var child = CreateChildStartSut(
            sqlite,
            childDefinitionId,
            sqlite.TenantAccessor.PrincipalId!.Value,
            grantedDefinitionId: Guid.NewGuid());

        // Act
        var ex = await Assert.ThrowsAsync<ForbiddenException>(child.StartAsync);

        // Assert
        Assert.Equal("RESOURCE_GRANT_DENIED", ex.Code);
        Assert.Empty(child.Executions.Added);
    }

    /// <summary>実 Project 認可で、Principal の無いテナント文脈から子を開始するテスト対象を作る。</summary>
    /// <param name="sqlite">子の定義と所属を投入済みの DB。テナント文脈の Principal は外す。</param>
    /// <param name="childDefinitionId">子の定義。</param>
    /// <param name="starterPrincipalId">親の security snapshot に入れる開始者。</param>
    /// <param name="starterDisabledAt">開始者の無効化日時。省略時は有効。</param>
    /// <param name="grantedDefinitionId">開始者に許可する唯一の定義。省略時は許可を絞らない。</param>
    /// <returns>子の開始と、作られた実行の記録。</returns>
    private static ChildStartSut CreateChildStartSut(
        SqliteTestDatabase sqlite,
        Guid childDefinitionId,
        Guid starterPrincipalId,
        DateTime? starterDisabledAt = null,
        Guid? grantedDefinitionId = null)
    {
        var tenantId = sqlite.TenantAccessor.TenantId!.Value;
        var parentExecutionId = Guid.NewGuid();
        var keys = new[] { WellKnownPermissionKeys.ExecutionsWrite };
        var parentSnapshot = new ExecutionSecuritySnapshot
        {
            TenantId = tenantId,
            StartedByPrincipalId = starterPrincipalId,
            PrincipalType = "User",
            EffectivePermissionKeys = keys,
            PermissionSetHash = PermissionSetHash.Compute(keys),
            AuthorizationContext = new AuthorizationContextSnapshot
            {
                ProjectId = Guid.NewGuid(),
                ProjectRole = "admin",
                GroupSnapshots = [],
                IsTenantAdmin = false
            },
            EvaluationMode = SecurityEvaluationMode.Snapshot,
            CapturedAt = DateTime.UtcNow
        };
        var executions = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = parentExecutionId,
                TenantId = tenantId,
                DefinitionId = Guid.NewGuid(),
                DefinitionVersionId = Guid.NewGuid(),
                GraphHash = DummyGraphHash,
                Status = ExecutionProjectionStatuses.Running,
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                SecuritySnapshotJson = ExecutionSecuritySnapshotJson.Serialize(parentSnapshot)
            }
        };
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = new FakeExecutionEngine(),
                DisplayIds = new FakeDisplayIdService { ResolveResultDefinition = childDefinitionId },
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("child"), "{}")),
                IdGenerator = new FixedIdGenerator(Guid.NewGuid()),
                DedupService = new FakeCommandDedupService(null),
                Executions = executions,
                Definitions = TestRepositoryFactory.CreateDefinitionRepository(),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                ProjectAuthorization = new ProjectAuthorizationService(
                    new ProjectRepository(new DefaultIdGenerator()),
                    sqlite.TenantAccessor,
                    new DenyTenantAdminAuthorization()),
                Principals = new FixedUserPrincipalDataAccess(starterPrincipalId, tenantId, starterDisabledAt),
                ResourceGrants = grantedDefinitionId is { } granted
                    ? new FixedPrincipalResourceGrantStore(
                    [
                        new PrincipalResourceGrantRow
                        {
                            TenantId = tenantId,
                            PrincipalId = starterPrincipalId,
                            ResourceKind = PrincipalResourceGrantKinds.Definition,
                            ResourceId = granted,
                            CreatedAt = DateTime.UtcNow
                        }
                    ])
                    : null,
            });
        sqlite.TenantAccessor.Set(new TenantContextState(tenantId, "worker", null, TenantLifecycle.Active));

        return new ChildStartSut(
            () => sut.StartAsync(
                new StartExecutionRequest { DefinitionId = "child-def" },
                idempotencyKey: null,
                new CommandRequestContext("POST", "/internal/workflow-action", parentExecutionId),
                CancellationToken.None),
            executions);
    }

    /// <summary><see cref="CreateChildStartSut"/> の結果。</summary>
    /// <param name="StartAsync">子を開始する。</param>
    /// <param name="Executions">作られた実行の記録。</param>
    private sealed record ChildStartSut(Func<Task<ExecutionResponse>> StartAsync, FakeExecutionRepository Executions);

    /// <summary>
    /// Reader のイベント送信は、子の待機の届け先を解決する前に 403 で止まる。
    /// 届け先の解決は子の待機の件数を 422 に出すので、認可より前に走らせない。
    /// </summary>
    [Fact]
    public async Task PublishEventAsync_ReaderGrant_ReturnsForbiddenBeforeResolvingChildWait()
    {
        // Arrange
        var (sqlite, defId) = await SeedSharedDefinitionForStartAsync(ProjectAccessRole.Reader);
        var executionId = Guid.NewGuid();
        var coordinator = new FakeForkChildCoordinator();
        var sut = BuildExecutionService(sqlite, CreateWaitEventDepsForProjectAuthorization(sqlite, defId, executionId, coordinator));

        // Act
        var ex = await Assert.ThrowsAsync<ForbiddenException>(() =>
            sut.PublishEventAsync(
                idOrUuid: "X",
                eventName: "Go",
                idempotencyKey: null,
                new CommandRequestContext("POST", "/v1/executions/X/events"),
                CancellationToken.None));

        // Assert
        Assert.Equal("PROJECT_ACCESS_DENIED", ex.Code);
        Assert.Equal(0, coordinator.TryResolveChildWaitDeliveryCalls);
    }

    /// <summary>
    /// Reader のノード再開は、子の待機の届け先を解決する前に 403 で止まる。
    /// </summary>
    [Fact]
    public async Task ResumeNodeAsync_ReaderGrant_ReturnsForbiddenBeforeResolvingChildWait()
    {
        // Arrange
        var (sqlite, defId) = await SeedSharedDefinitionForStartAsync(ProjectAccessRole.Reader);
        var executionId = Guid.NewGuid();
        var coordinator = new FakeForkChildCoordinator();
        var sut = BuildExecutionService(sqlite, CreateWaitEventDepsForProjectAuthorization(sqlite, defId, executionId, coordinator));

        // Act
        var ex = await Assert.ThrowsAsync<ForbiddenException>(() =>
            sut.ResumeNodeAsync(
                idOrUuid: "X",
                nodeId: "wait-1",
                resumeKey: "Go",
                idempotencyKey: null,
                new CommandRequestContext("POST", "/v1/executions/X/nodes/wait-1/resume"),
                CancellationToken.None));

        // Assert
        Assert.Equal("PROJECT_ACCESS_DENIED", ex.Code);
        Assert.Equal(0, coordinator.TryResolveChildWaitDeliveryCalls);
    }

    /// <summary>
    /// Executor でも実行リソース許可の外なら、イベント送信は子の待機の届け先を解決する前に 403 で止まる。
    /// イベント送信は再開の互換シムなので、再開と同じ名簿を見る。
    /// </summary>
    [Fact]
    public async Task PublishEventAsync_ExecutorOutsideResourceGrant_ReturnsResourceGrantDeniedBeforeResolvingChildWait()
    {
        // Arrange
        var (sqlite, defId) = await SeedSharedDefinitionForStartAsync(ProjectAccessRole.Executor);
        var executionId = Guid.NewGuid();
        var coordinator = new FakeForkChildCoordinator();
        var sut = BuildExecutionService(
            sqlite,
            CreateWaitEventDepsOutsideResourceGrant(sqlite, defId, executionId, coordinator));

        // Act
        var ex = await Assert.ThrowsAsync<ForbiddenException>(() =>
            sut.PublishEventAsync(
                idOrUuid: "X",
                eventName: "Go",
                idempotencyKey: null,
                new CommandRequestContext("POST", "/v1/executions/X/events"),
                CancellationToken.None));

        // Assert
        Assert.Equal("RESOURCE_GRANT_DENIED", ex.Code);
        Assert.Equal(0, coordinator.TryResolveChildWaitDeliveryCalls);
    }

    /// <summary>
    /// Executor でも実行リソース許可の外なら、ノード再開は子の待機の届け先を解決する前に 403 で止まる。
    /// </summary>
    [Fact]
    public async Task ResumeNodeAsync_ExecutorOutsideResourceGrant_ReturnsResourceGrantDeniedBeforeResolvingChildWait()
    {
        // Arrange
        var (sqlite, defId) = await SeedSharedDefinitionForStartAsync(ProjectAccessRole.Executor);
        var executionId = Guid.NewGuid();
        var coordinator = new FakeForkChildCoordinator();
        var sut = BuildExecutionService(
            sqlite,
            CreateWaitEventDepsOutsideResourceGrant(sqlite, defId, executionId, coordinator));

        // Act
        var ex = await Assert.ThrowsAsync<ForbiddenException>(() =>
            sut.ResumeNodeAsync(
                idOrUuid: "X",
                nodeId: "wait-1",
                resumeKey: "Go",
                idempotencyKey: null,
                new CommandRequestContext("POST", "/v1/executions/X/nodes/wait-1/resume"),
                CancellationToken.None));

        // Assert
        Assert.Equal("RESOURCE_GRANT_DENIED", ex.Code);
        Assert.Equal(0, coordinator.TryResolveChildWaitDeliveryCalls);
    }

    /// <summary>
    /// 実 Project 認可に加え、呼び出し元の User の実行リソース許可を別の定義 1 件だけに絞った依存を作る。
    /// </summary>
    private static ExecutionServiceTestDeps CreateWaitEventDepsOutsideResourceGrant(
        SqliteTestDatabase sqlite,
        Guid definitionId,
        Guid executionId,
        FakeForkChildCoordinator coordinator)
    {
        var principalId = sqlite.TenantAccessor.PrincipalId!.Value;
        var tenantId = sqlite.TenantAccessor.TenantId!.Value;
        var otherDefinitionGrant = new PrincipalResourceGrantRow
        {
            TenantId = tenantId,
            PrincipalId = principalId,
            ResourceKind = PrincipalResourceGrantKinds.Definition,
            ResourceId = Guid.NewGuid(),
            CreatedAt = DateTime.UtcNow
        };
        return CreateWaitEventDepsForProjectAuthorization(sqlite, definitionId, executionId, coordinator) with
        {
            ResourceGrants = new FixedPrincipalResourceGrantStore([otherDefinitionGrant]),
            Principals = new FixedUserPrincipalDataAccess(principalId, tenantId)
        };
    }

    /// <summary>実 Project 認可で、実行中の 1 実行に対するイベント送信・再開を試すための依存を作る。</summary>
    private static ExecutionServiceTestDeps CreateWaitEventDepsForProjectAuthorization(
        SqliteTestDatabase sqlite,
        Guid definitionId,
        Guid executionId,
        FakeForkChildCoordinator coordinator) =>
        new()
        {
            Engine = new FakeExecutionEngine(),
            DisplayIds = new FakeDisplayIdService { ResolveResultExecution = executionId },
            Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
            IdGenerator = new FixedIdGenerator(Guid.NewGuid()),
            DedupService = new FakeCommandDedupService(null),
            Executions = new FakeExecutionRepository
            {
                ByIdResult = new ExecutionRow
                {
                    ExecutionId = executionId,
                    TenantId = TestTenantIds.T1TenantId,
                    DefinitionId = definitionId,
                    GraphHash = DummyGraphHash,
                    Status = "Running",
                    StartedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow,
                    CancelRequested = false,
                }
            },
            Definitions = TestRepositoryFactory.CreateDefinitionRepository(),
            Dedup = new FakeCommandDedupRepository(),
            EventStore = new FakeEventStoreRepository(),
            EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
            ProjectAuthorization = new ProjectAuthorizationService(
                new ProjectRepository(new DefaultIdGenerator()),
                sqlite.TenantAccessor,
                new DenyTenantAdminAuthorization()),
            ForkChildCoordinator = coordinator,
        };

    /// <summary>ChildCompleted Resume で Join Waiting なら親投影を変更しない。</summary>
    [Fact]
    public async Task ResumeNodeAsync_ChildCompleted_WhenJoinWaiting_DoesNotUpdateParent()
    {
        // Arrange
        var executionId = Guid.Parse("a1a1a1a1-a1a1-a1a1-a1a1-a1a1a1a1a1a1");
        var coordinator = new FakeForkChildCoordinator
        {
            EvaluateJoinResult = new ForkJoinEvaluation(ForkJoinEvaluationKind.Waiting, "Join1")
        };
        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = Guid.NewGuid(),
                DefinitionVersionId = Guid.NewGuid(),
                GraphHash = DummyGraphHash,
                Status = ExecutionProjectionStatuses.Running,
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            }
        };
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = new FakeExecutionEngine(),
                DisplayIds = new FakeDisplayIdService { ResolveResultExecution = executionId },
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(Guid.NewGuid()),
                DedupService = new FakeCommandDedupService(null),
                Executions = executionRepo,
                Definitions = StubDefinitionRepositoryFactory.ForDefinition(Guid.NewGuid(), TestTenantIds.T1TenantId, "def"),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                ForkChildCoordinator = coordinator,
            });

        // Act
        await sut.ResumeNodeAsync(
            executionId.ToString("D"),
            "fork-1",
            ExecutionWaitEventNames.ChildCompleted,
            idempotencyKey: null,
            new CommandRequestContext("WORKER", "/internal", WorkItemId: Guid.NewGuid()),
            CancellationToken.None);

        // Assert
        Assert.Equal(1, coordinator.EvaluateJoinCalls);
        Assert.Empty(executionRepo.Updates);
    }

    /// <summary>ChildCompleted Resume で Join Failed なら親を Failed に更新する。</summary>
    [Fact]
    public async Task ResumeNodeAsync_ChildCompleted_WhenJoinFailed_MarksParentFailed()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new TerminalCheckScenario(sqlite, ExecutionProjectionStatuses.Running, owned: true);
        scenario.Coordinator.EvaluateJoinResult = new ForkJoinEvaluation(
            ForkJoinEvaluationKind.Failed,
            "Join1",
            FailureStatus: ExecutionProjectionStatuses.Failed);

        // Act
        await scenario.Service.ResumeNodeAsync(
            scenario.ExecutionId.ToString("D"),
            "fork-1",
            ExecutionWaitEventNames.ChildCompleted,
            idempotencyKey: null,
            new CommandRequestContext("WORKER", "/internal", WorkItemId: Guid.NewGuid()),
            CancellationToken.None);

        // Assert
        Assert.Equal(1, scenario.Coordinator.EvaluateJoinCalls);
        Assert.Equal([(scenario.ExecutionId, ExecutionProjectionStatuses.Failed)], scenario.Executions.TerminalStatuses);
        Assert.Equal(1, scenario.Checkpoints.DeleteCalls);
        Assert.Equal(1, scenario.Engine.UnloadCalls);
    }

    /// <summary>
    /// ChildCompleted Resume で Join Failed でも、親の所有を失っていたら（別の世代）、親を Failed にせず、外側の親へも知らせずに例外になる（U6）。
    /// </summary>
    [Fact]
    public async Task ResumeNodeAsync_ChildCompleted_WhenJoinFailedAfterOwnershipLost_WritesNothing()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new TerminalCheckScenario(sqlite, ExecutionProjectionStatuses.Running, owned: true);
        scenario.Checkpoints.LockOwnershipOutcome = ExecutionOwnershipLockResult.OtherGeneration;
        scenario.Coordinator.EvaluateJoinResult = new ForkJoinEvaluation(
            ForkJoinEvaluationKind.Failed,
            "Join1",
            FailureStatus: ExecutionProjectionStatuses.Failed);

        // Act
        await Assert.ThrowsAsync<ExecutionOwnershipLostException>(() => scenario.Service.ResumeNodeAsync(
            scenario.ExecutionId.ToString("D"),
            "fork-1",
            ExecutionWaitEventNames.ChildCompleted,
            idempotencyKey: null,
            new CommandRequestContext("WORKER", "/internal", WorkItemId: Guid.NewGuid()),
            CancellationToken.None));

        // Assert
        Assert.Equal(1, scenario.Coordinator.EvaluateJoinCalls);
        Assert.Empty(scenario.Executions.Updates);
        Assert.Empty(scenario.Coordinator.NotifiedChildStatuses);
        Assert.Equal(0, scenario.Checkpoints.DeleteCalls);
    }

    /// <summary>ChildCompleted Resume で Join Failed でも、親が既に終端なら状態を変えない。</summary>
    [Fact]
    public async Task ResumeNodeAsync_ChildCompleted_WhenJoinFailedButParentTerminal_KeepsStatus()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new TerminalCheckScenario(sqlite, ExecutionProjectionStatuses.Cancelled, owned: true);
        scenario.Checkpoints.LockOwnershipOutcome = ExecutionOwnershipLockResult.Missing;
        scenario.Coordinator.EvaluateJoinResult = new ForkJoinEvaluation(
            ForkJoinEvaluationKind.Failed,
            "Join1",
            FailureStatus: ExecutionProjectionStatuses.Failed);

        // Act
        await scenario.Service.ResumeNodeAsync(
            scenario.ExecutionId.ToString("D"),
            "fork-1",
            ExecutionWaitEventNames.ChildCompleted,
            idempotencyKey: null,
            new CommandRequestContext("WORKER", "/internal", WorkItemId: Guid.NewGuid()),
            CancellationToken.None);

        // Assert
        Assert.Empty(scenario.Executions.Updates);
        Assert.Empty(scenario.Coordinator.NotifiedChildStatuses);
    }

    /// <summary>
    /// ChildCompleted Resume で Join Failed なら、未終端の兄弟の子実行へ Cancel をカスケードし、
    /// 親は Failed（cancel_requested = false）のまま更新する。
    /// </summary>
    [Fact]
    public async Task ResumeNodeAsync_ChildCompleted_WhenJoinFailed_CascadesCancelToRunningSiblings()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new TerminalCheckScenario(sqlite, ExecutionProjectionStatuses.Running, owned: true);
        scenario.Coordinator.EvaluateJoinResult = new ForkJoinEvaluation(
            ForkJoinEvaluationKind.Failed,
            "Join1",
            FailureStatus: ExecutionProjectionStatuses.Failed);

        // Act
        await scenario.Service.ResumeNodeAsync(
            scenario.ExecutionId.ToString("D"),
            "fork-1",
            ExecutionWaitEventNames.ChildCompleted,
            idempotencyKey: null,
            new CommandRequestContext("WORKER", "/internal", WorkItemId: Guid.NewGuid()),
            CancellationToken.None);

        // Assert
        Assert.Equal([scenario.ExecutionId], scenario.Coordinator.CascadeCancelParentIds);
        Assert.Equal([(scenario.ExecutionId, ExecutionProjectionStatuses.Failed)], scenario.Executions.TerminalStatuses);
    }

    /// <summary>
    /// 合流の失敗で終端になった親が外側の Fork の子でもありうるので（ネストした Fork）、親を終端にする同じトランザクションで、外側の親へ失敗の状態を知らせる。
    /// </summary>
    [Theory]
    [InlineData(ExecutionProjectionStatuses.Failed)]
    [InlineData(ExecutionProjectionStatuses.Cancelled)]
    public async Task ResumeNodeAsync_ChildCompleted_WhenJoinFailed_NotifiesOuterParentInTransaction(string failureStatus)
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var executionId = Guid.NewGuid();
        var coordinator = new FakeForkChildCoordinator
        {
            EvaluateJoinResult = new ForkJoinEvaluation(
                ForkJoinEvaluationKind.Failed,
                "Join1",
                FailureStatus: failureStatus)
        };
        var sut = BuildChildCompletedService(
            sqlite, executionId, new FakeExecutionEngine(), CreateRunningExecutionRepository(executionId), coordinator);

        // Act
        await ResumeChildCompletedAsync(sut, executionId);

        // Assert
        Assert.Equal([(executionId, failureStatus)], coordinator.NotifiedChildStatuses);
    }

    /// <summary>ChildCompleted Resume で Join Satisfied なら物理 Join 完了を呼ぶ。</summary>
    [Fact]
    public async Task ResumeNodeAsync_ChildCompleted_WhenJoinSatisfied_CompletesPhysicalJoin()
    {
        // Arrange
        var executionId = Guid.Parse("c3c3c3c3-c3c3-c3c3-c3c3-c3c3c3c3c3c3");
        var coordinator = new FakeForkChildCoordinator
        {
            EvaluateJoinResult = new ForkJoinEvaluation(
                ForkJoinEvaluationKind.Satisfied,
                "Join1",
                CandidateInputs: new Dictionary<string, object?> { ["branchA"] = new { ok = true } })
        };
        var engine = new FakeExecutionEngine
        {
            SnapshotToReturn = new ExecutionSnapshot
            {
                ExecutionId = executionId.ToString(),
                WorkflowName = "def",
                ActiveStates = Array.Empty<string>(),
                IsCompleted = true,
                IsCancelled = false,
                IsFailed = false
            },
            GraphJsonToReturn = """{"nodes":[],"edges":[]}"""
        };
        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = Guid.NewGuid(),
                DefinitionVersionId = Guid.NewGuid(),
                GraphHash = DummyGraphHash,
                Status = ExecutionProjectionStatuses.Running,
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            }
        };
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = engine,
                DisplayIds = new FakeDisplayIdService { ResolveResultExecution = executionId },
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(Guid.NewGuid()),
                DedupService = new FakeCommandDedupService(null),
                Executions = executionRepo,
                Definitions = StubDefinitionRepositoryFactory.ForDefinition(Guid.NewGuid(), TestTenantIds.T1TenantId, "def"),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                ForkChildCoordinator = coordinator,
                OwnershipTracker = OwnedBy(executionId),
            });

        // Act
        await sut.ResumeNodeAsync(
            executionId.ToString("D"),
            "fork-1",
            ExecutionWaitEventNames.ChildCompleted,
            idempotencyKey: null,
            new CommandRequestContext("WORKER", "/internal", WorkItemId: Guid.NewGuid()),
            CancellationToken.None);

        // Assert
        Assert.Equal(1, coordinator.EvaluateJoinCalls);
        Assert.NotEmpty(executionRepo.TerminalStatuses);
    }

    /// <summary>
    /// 投影では合流済みでも、Checkpoint から載せた Engine のグラフで合流の前なら、合流からやり直す。
    /// 合流の後の Action の途中で止まった Worker を引き継いだ場面（投影だけが先に進み、Checkpoint は合流の前の断面のまま）。
    /// </summary>
    [Fact]
    public async Task ResumeNodeAsync_ChildCompleted_WhenProjectionJoinedButEngineGraphNotJoined_RedoesJoin()
    {
        // Arrange
        var executionId = Guid.Parse("c5c5c5c5-c5c5-c5c5-c5c5-c5c5c5c5c5c5");
        var engine = CreateRunningForkParentEngine(executionId, ForkParentGraphBeforeJoin);
        var executionRepo = CreateRunningExecutionRepository(executionId);
        executionRepo.SnapshotByExecutionId = new ExecutionGraphSnapshotRow
        {
            ExecutionId = executionId,
            GraphJson = ForkParentGraphJoined,
            UpdatedAt = DateTime.UtcNow
        };
        var coordinator = CreateJoinSatisfiedCoordinator();
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildChildCompletedService(sqlite, executionId, engine, executionRepo, coordinator);

        // Act
        await sut.ResumeNodeAsync(
            executionId.ToString("D"),
            "fork1",
            ExecutionWaitEventNames.ChildCompleted,
            idempotencyKey: null,
            new CommandRequestContext("WORKER", "/internal", WorkItemId: Guid.NewGuid()),
            CancellationToken.None);

        // Assert
        Assert.Equal(1, engine.CompletePhysicalJoinCalls);
        Assert.NotEmpty(executionRepo.Updates);
    }

    /// <summary>Engine のグラフで当該 Fork 訪問の合流が済んでいれば、合流をやり直さず、投影も書かない（child.completed 再送の冪等）。</summary>
    [Fact]
    public async Task ResumeNodeAsync_ChildCompleted_WhenEngineGraphJoined_SkipsJoin()
    {
        // Arrange
        var executionId = Guid.Parse("c6c6c6c6-c6c6-c6c6-c6c6-c6c6c6c6c6c6");
        var engine = CreateRunningForkParentEngine(executionId, ForkParentGraphJoined);
        var executionRepo = CreateRunningExecutionRepository(executionId);
        var coordinator = CreateJoinSatisfiedCoordinator();
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildChildCompletedService(sqlite, executionId, engine, executionRepo, coordinator);

        // Act
        await sut.ResumeNodeAsync(
            executionId.ToString("D"),
            "fork1",
            ExecutionWaitEventNames.ChildCompleted,
            idempotencyKey: null,
            new CommandRequestContext("WORKER", "/internal", WorkItemId: Guid.NewGuid()),
            CancellationToken.None);

        // Assert
        Assert.Equal(1, coordinator.EvaluateJoinCalls);
        Assert.Equal(0, engine.CompletePhysicalJoinCalls);
        Assert.Empty(executionRepo.Updates);
    }

    /// <summary>受け付け済みの Cancel を反映して載った親は、子がそろっていても合流を進めない。</summary>
    [Fact]
    public async Task ResumeNodeAsync_ChildCompleted_WhenParentIsCancelled_SkipsJoin()
    {
        // Arrange
        var executionId = Guid.Parse("c9c9c9c9-c9c9-c9c9-c9c9-c9c9c9c9c9c9");
        var engine = CreateRunningForkParentEngine(executionId, ForkParentGraphBeforeJoin);
        await engine.CancelAsync(executionId.ToString());
        var executionRepo = CreateRunningExecutionRepository(executionId);
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildChildCompletedService(sqlite, executionId, engine, executionRepo, CreateJoinSatisfiedCoordinator());

        // Act
        await ResumeChildCompletedAsync(sut, executionId);

        // Assert
        Assert.Equal(0, engine.CompletePhysicalJoinCalls);
        Assert.Empty(executionRepo.Updates);
    }

    /// <summary>発行済みの Action の結果不明で、Failed として載った親は、子がそろっていても合流を進めない（Completed で上書きしない）。</summary>
    [Fact]
    public async Task ResumeNodeAsync_ChildCompleted_WhenParentIsFailed_SkipsJoin()
    {
        // Arrange
        var executionId = Guid.Parse("c8c8c8c8-c8c8-c8c8-c8c8-c8c8c8c8c8c8");
        var engine = CreateRunningForkParentEngine(executionId, ForkParentGraphBeforeJoin);
        engine.SnapshotToReturn = new ExecutionSnapshot
        {
            ExecutionId = executionId.ToString(),
            WorkflowName = "def",
            ActiveStates = [],
            IsCompleted = false,
            IsCancelled = false,
            IsFailed = true
        };
        var executionRepo = CreateRunningExecutionRepository(executionId);
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildChildCompletedService(sqlite, executionId, engine, executionRepo, CreateJoinSatisfiedCoordinator());

        // Act
        await ResumeChildCompletedAsync(sut, executionId);

        // Assert
        Assert.Equal(0, engine.CompletePhysicalJoinCalls);
        Assert.Empty(executionRepo.Updates);
    }

    /// <summary>
    /// 同じ親の child.completed が同時に 2 件処理されても、合流は 1 回だけ進め、後の 1 件は合流済みと判断して何もしない。
    /// </summary>
    [Fact]
    public async Task ResumeNodeAsync_ChildCompleted_WhenTwoArriveConcurrently_JoinsOnce()
    {
        // Arrange
        var executionId = Guid.Parse("c7c7c7c7-c7c7-c7c7-c7c7-c7c7c7c7c7c7");
        var engine = CreateRunningForkParentEngine(executionId, ForkParentGraphBeforeJoin);
        engine.GraphJsonAfterPhysicalJoin = ForkParentGraphJoined;
        var coordinator = new FakeForkChildCoordinator
        {
            EvaluateJoinResult = CreateJoinSatisfiedCoordinator().EvaluateJoinResult,
            EvaluateJoinDelay = TimeSpan.FromMilliseconds(100)
        };
        using var firstSqlite = new SqliteTestDatabase();
        using var secondSqlite = new SqliteTestDatabase();
        var first = BuildChildCompletedService(firstSqlite, executionId, engine, CreateRunningExecutionRepository(executionId), coordinator);
        var second = BuildChildCompletedService(secondSqlite, executionId, engine, CreateRunningExecutionRepository(executionId), coordinator);

        // Act
        await Task.WhenAll(
            Task.Run(() => ResumeChildCompletedAsync(first, executionId)),
            Task.Run(() => ResumeChildCompletedAsync(second, executionId)));

        // Assert
        Assert.Equal(1, engine.CompletePhysicalJoinCalls);
    }

    /// <summary>
    /// 同じ親の child.completed が同時に 2 件処理され、先の 1 件の合流で親が終端になったら、
    /// 後の 1 件はゲートに入った後に親を読み直して終端と知り、合流を評価も実行もしない。
    /// </summary>
    [Fact]
    public async Task ResumeNodeAsync_ChildCompleted_WhenParentBecameTerminalWhileWaitingOnGate_DoesNothing()
    {
        // Arrange
        var executionId = Guid.Parse("c8c8c8c8-c8c8-c8c8-c8c8-c8c8c8c8c8c8");
        var engine = CreateRunningForkParentEngine(executionId, ForkParentGraphBeforeJoin);
        var executionRepo = CreateRunningExecutionRepository(executionId);
        engine.OnCompletePhysicalJoin = () => engine.SnapshotToReturn = new ExecutionSnapshot
        {
            ExecutionId = executionId.ToString(),
            WorkflowName = "def",
            ActiveStates = Array.Empty<string>(),
            IsCompleted = true,
            IsCancelled = false,
            IsFailed = false
        };
        var coordinator = new FakeForkChildCoordinator
        {
            EvaluateJoinResult = CreateJoinSatisfiedCoordinator().EvaluateJoinResult,
            EvaluateJoinDelay = TimeSpan.FromMilliseconds(100)
        };
        using var firstSqlite = new SqliteTestDatabase();
        using var secondSqlite = new SqliteTestDatabase();
        var first = BuildChildCompletedService(firstSqlite, executionId, engine, executionRepo, coordinator);
        var second = BuildChildCompletedService(secondSqlite, executionId, engine, executionRepo, coordinator);

        // Act
        await Task.WhenAll(
            Task.Run(() => ResumeChildCompletedAsync(first, executionId)),
            Task.Run(() => ResumeChildCompletedAsync(second, executionId)));

        // Assert
        Assert.Equal(1, coordinator.EvaluateJoinCalls);
        Assert.Equal(1, engine.CompletePhysicalJoinCalls);
    }

    /// <summary>親に child.completed の Resume を送る。</summary>
    private static Task ResumeChildCompletedAsync(ExecutionService sut, Guid executionId) =>
        sut.ResumeNodeAsync(
            executionId.ToString("D"),
            "fork1",
            ExecutionWaitEventNames.ChildCompleted,
            idempotencyKey: null,
            new CommandRequestContext("WORKER", "/internal", WorkItemId: Guid.NewGuid()),
            CancellationToken.None);

    /// <summary>合流の前の親のグラフ（Fork だけがあり、Join のノードが無い）。</summary>
    private const string ForkParentGraphBeforeJoin = """
        {"nodes":[{"nodeId":"fork1","nodeName":"Fork1","nodeType":"Fork","fact":"Completed"}],"edges":[]}
        """;

    /// <summary>合流済みの親のグラフ（Fork の訪問に対応する Join が Joined）。</summary>
    private const string ForkParentGraphJoined = """
        {"nodes":[{"nodeId":"fork1","nodeName":"Fork1","nodeType":"Fork","fact":"Completed"},{"nodeId":"join1","nodeName":"Join1","nodeType":"Join","fact":"Joined"}],"edges":[]}
        """;

    /// <summary>載ったままの親（実行中）として、指定のグラフを書き出すフェイクのエンジンを作る。</summary>
    private static FakeExecutionEngine CreateRunningForkParentEngine(Guid executionId, string graphJson) =>
        new()
        {
            SnapshotToReturn = new ExecutionSnapshot
            {
                ExecutionId = executionId.ToString(),
                WorkflowName = "def",
                ActiveStates = Array.Empty<string>(),
                IsCompleted = false,
                IsCancelled = false,
                IsFailed = false
            },
            GraphJsonToReturn = graphJson
        };

    /// <summary>子が全部終わり、Join1 の合流の条件を満たしたと返すフェイクの協調を作る。</summary>
    private static FakeForkChildCoordinator CreateJoinSatisfiedCoordinator() =>
        new()
        {
            EvaluateJoinResult = new ForkJoinEvaluation(
                ForkJoinEvaluationKind.Satisfied,
                "Join1",
                CandidateInputs: new Dictionary<string, object?> { ["branchA"] = new { ok = true } })
        };

    /// <summary>child.completed の Resume を確かめるための <see cref="ExecutionService"/> を組み立てる。</summary>
    private static ExecutionService BuildChildCompletedService(
        SqliteTestDatabase sqlite,
        Guid executionId,
        FakeExecutionEngine engine,
        FakeExecutionRepository executionRepo,
        FakeForkChildCoordinator coordinator) =>
        BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = engine,
                DisplayIds = new FakeDisplayIdService { ResolveResultExecution = executionId },
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(Guid.NewGuid()),
                DedupService = new FakeCommandDedupService(null),
                Executions = executionRepo,
                Definitions = StubDefinitionRepositoryFactory.ForDefinition(Guid.NewGuid(), TestTenantIds.T1TenantId, "def"),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                ForkChildCoordinator = coordinator,
                OwnershipTracker = OwnedBy(executionId),
            });

    /// <summary>
    /// checkpoint がある Recover は Engine に載せるだけで、実行の状態を書かない（続きのステップの保存が書く）。受け付け済みの Cancel は、Action を再発行する Run より前に Engine へ渡す。
    /// </summary>
    /// <param name="cancelRequested">Cancel を受け付け済みか。</param>
    /// <param name="expectedCalls">Engine の呼び出しの順（カンマ区切り）。</param>
    [Theory]
    [InlineData(false, "Restore,Run")]
    [InlineData(true, "Restore,Cancel,Run")]
    public async Task RecoverExecutionAsync_WhenCheckpointExists_RestoresWithoutWritingState(
        bool cancelRequested,
        string expectedCalls)
    {
        // Arrange
        var defUuid = Guid.Parse("d4d4d4d4-d4d4-d4d4-d4d4-d4d4d4d4d4d4");
        var versionId = Guid.Parse("e5e5e5e5-e5e5-e5e5-e5e5-e5e5e5e5e5e5");
        var executionId = Guid.Parse("f6f6f6f6-f6f6-f6f6-f6f6-f6f6f6f6f6f6");
        var now = DateTime.UtcNow;
        var version = new DefinitionVersionRow
        {
            DefinitionVersionId = versionId,
            DefinitionId = defUuid,
            Version = 1,
            SourceYaml = "yaml",
            CompiledJson = "{}",
            CreatedAt = now
        };
        var definitionsRepo = new StubDefinitionRepository
        {
            LatestDetail = new DefinitionDetail
            {
                Definition = new DefinitionRow
                {
                    DefinitionId = defUuid,
                    TenantId = TestTenantIds.T1TenantId,
                    ProjectId = Guid.NewGuid(),
                    Slug = "def",
                    Name = "def",
                    LatestVersion = 1,
                    CreatedAt = now,
                    UpdatedAt = now
                },
                Version = version
            },
            VersionById = version,
            VersionByNumber = version
        };
        var checkpoint = CreateMinimalCheckpoint(executionId.ToString());
        var checkpointJson = System.Text.Json.JsonSerializer.Serialize(
            checkpoint,
            new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase });
        var checkpointStore = new FakeExecutionCheckpointStore
        {
            DocumentById = new ExecutionCheckpointDocument
            {
                ExecutionId = executionId,
                CheckpointJson = checkpointJson,
                CheckpointSeq = 1,
                SchemaVersion = ExecutionRuntimeCheckpoint.CurrentSchemaVersion,
                UpdatedAt = now
            }
        };
        var engine = new FakeExecutionEngine
        {
            SnapshotToReturn = null,
            GraphJsonToReturn = """{"nodes":[],"edges":[]}"""
        };
        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = defUuid,
                DefinitionVersionId = versionId,
                GraphHash = DummyGraphHash,
                Status = ExecutionProjectionStatuses.Running,
                StartedAt = now,
                CancelRequested = cancelRequested,
                UpdatedAt = now
            }
        };
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = engine,
                DisplayIds = new FakeDisplayIdService(),
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(executionId),
                DedupService = new FakeCommandDedupService(null),
                Executions = executionRepo,
                Definitions = definitionsRepo,
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                CheckpointStore = checkpointStore,
                OwnershipTracker = OwnedBy(executionId),
            });

        // Act
        await sut.RecoverExecutionAsync(
            executionId,
            new CommandRequestContext("WORKER", "/internal/execution-work-items", WorkItemId: Guid.NewGuid()),
            CancellationToken.None);

        // Assert
        Assert.Equal(expectedCalls, string.Join(',', engine.RuntimeCallOrder));
        Assert.Empty(executionRepo.Updates);
    }

    /// <summary>発行済みのまま残った Action の配送ポリシーを Run に渡す。待機と完了済みのノードの分は確かめない。</summary>
    [Fact]
    public async Task RecoverExecutionAsync_WhenActionWasDispatched_PassesDeclaredDeliveryPolicyToRun()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var engine = new FakeExecutionEngine { GraphJsonToReturn = """{"nodes":[],"edges":[]}""" };
        var policies = new StubDeliveryPolicyResolver { Policy = ActionDeliveryPolicy.NoRedeliver };
        var sut = BuildDispatchedRecoverService(sqlite, engine, policies, cancelRequested: false);

        // Act
        await sut.RecoverExecutionAsync(
            DispatchedRecoverExecutionId,
            new CommandRequestContext("WORKER", "/internal/execution-work-items", WorkItemId: Guid.NewGuid()),
            CancellationToken.None);

        // Assert
        Assert.Equal(["Charge"], policies.ResolvedStates);
        Assert.Equal(ActionDeliveryPolicy.NoRedeliver, engine.LastDeliveryPolicy!("Charge"));
    }

    /// <summary>
    /// 発行済みのまま止まった no-redeliver の Action は、回復しても呼ばれず、ノードは結果不明（action.outcome_unknown）の Failed、
    /// 実行は Failed になる。本物の Engine で確かめる。
    /// </summary>
    [Fact]
    public async Task RecoverExecutionAsync_WhenNoRedeliverActionWasDispatched_FailsWithoutInvokingAction()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        using var engine = new Statevia.Core.Engine.Engine.ExecutionEngine(
            new Statevia.Core.Engine.Scheduler.DefaultScheduler(2),
            new Statevia.Core.Engine.Engine.DefaultExecutionInstanceFactory(),
            new Statevia.Core.Engine.Infrastructure.UuidV7ExecutionIdGenerator(),
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);
        var action = new CountingExecutorFactory();
        var baseline = DummyCompiledDefinition("def");
        var definition = new CompiledWorkflowDefinition
        {
            Name = baseline.Name,
            Transitions = baseline.Transitions,
            ForkTable = baseline.ForkTable,
            JoinTable = baseline.JoinTable,
            WaitEventRouteTable = baseline.WaitEventRouteTable,
            InitialState = "Charge",
            StateExecutorFactory = action
        };
        var sut = BuildDispatchedRecoverService(
            sqlite,
            engine,
            new StubDeliveryPolicyResolver { Policy = ActionDeliveryPolicy.NoRedeliver },
            cancelRequested: false,
            definition);

        // Act
        await sut.RecoverExecutionAsync(
            DispatchedRecoverExecutionId,
            new CommandRequestContext("WORKER", "/internal/execution-work-items", WorkItemId: Guid.NewGuid()),
            CancellationToken.None);

        // Assert
        Assert.Equal(0, action.Calls);
        var engineId = DispatchedRecoverExecutionId.ToString();
        Assert.True(engine.GetSnapshot(engineId)!.IsFailed);
        Assert.Contains(NodeFailureCodes.ActionOutcomeUnknown, engine.ExportExecutionGraph(engineId), StringComparison.Ordinal);
    }

    /// <summary>呼ばれた回数を数える executor を、どの State にも返す。</summary>
    private sealed class CountingExecutorFactory : IStateExecutorFactory, IStateExecutor
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public IStateExecutor? GetExecutor(string stateName) => this;

        public Task<object?> ExecuteAsync(StateContext ctx, object? input, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult<object?>(null);
        }
    }

    /// <summary>配送ポリシーを確かめられなければ、Engine に何も載せずに例外にする（後で試し直せる）。</summary>
    [Fact]
    public async Task RecoverExecutionAsync_WhenDeliveryPolicyUnavailable_ThrowsBeforeRestore()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var engine = new FakeExecutionEngine();
        var sut = BuildDispatchedRecoverService(sqlite, engine, new StubDeliveryPolicyResolver { Policy = null }, cancelRequested: false);

        // Act
        var act = () => sut.RecoverExecutionAsync(
            DispatchedRecoverExecutionId,
            new CommandRequestContext("WORKER", "/internal/execution-work-items", WorkItemId: Guid.NewGuid()),
            CancellationToken.None);

        // Assert
        await Assert.ThrowsAsync<ActionDeliveryPolicyUnavailableException>(act);
        Assert.Empty(engine.RuntimeCallOrder);
    }

    /// <summary>Cancel を受け付け済みの実行は、配送ポリシーを確かめられなくても取り消せる。</summary>
    [Fact]
    public async Task RecoverExecutionAsync_WhenCancelRequested_DoesNotNeedDeliveryPolicy()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var engine = new FakeExecutionEngine { GraphJsonToReturn = """{"nodes":[],"edges":[]}""" };
        var sut = BuildDispatchedRecoverService(sqlite, engine, new StubDeliveryPolicyResolver { Policy = null }, cancelRequested: true);

        // Act
        await sut.RecoverExecutionAsync(
            DispatchedRecoverExecutionId,
            new CommandRequestContext("WORKER", "/internal/execution-work-items", WorkItemId: Guid.NewGuid()),
            CancellationToken.None);

        // Assert
        Assert.Equal(["Restore", "Cancel", "Run"], engine.RuntimeCallOrder);
    }

    /// <summary>
    /// GraphHash が、受け付けた実行・Checkpoint・コンパイル結果の 3 つでそろわなければ、配送ポリシーも確かめず、Engine に何も載せずに、
    /// 直らない失敗（復元の失敗）にする。
    /// </summary>
    /// <param name="executionDiffers">実行の GraphHash が違うか。</param>
    /// <param name="checkpointDiffers">Checkpoint の GraphHash が違うか。両方なら、コンパイル結果だけが違う。</param>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task RecoverExecutionAsync_WhenAnyGraphHashDiffers_FailsPermanentlyBeforeRestore(
        bool executionDiffers,
        bool checkpointDiffers)
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var engine = new FakeExecutionEngine();
        var policies = new StubDeliveryPolicyResolver();
        var sut = BuildDispatchedRecoverService(
            sqlite,
            engine,
            policies,
            cancelRequested: false,
            executionGraphHash: executionDiffers ? OtherGraphHash : null,
            checkpointGraphHash: checkpointDiffers ? OtherGraphHash : null);

        // Act
        var act = () => sut.RecoverExecutionAsync(
            DispatchedRecoverExecutionId,
            new CommandRequestContext("WORKER", "/internal/execution-work-items", WorkItemId: Guid.NewGuid()),
            CancellationToken.None);

        // Assert
        var exception = await Assert.ThrowsAnyAsync<InvalidOperationException>(act);
        Assert.True(WorkItemFailureClassifier.IsPermanent(exception));
        Assert.Equal(NodeFailureCodes.ExecutionRestoreFailed, WorkItemFailureClassifier.GetFailureCode(exception));
        Assert.Empty(engine.RuntimeCallOrder);
        Assert.Empty(policies.ResolvedStates);
    }

    private static readonly string OtherGraphHash = new('0', 64);

    private static readonly Guid DispatchedRecoverExecutionId = Guid.Parse("f7f7f7f7-f7f7-f7f7-f7f7-f7f7f7f7f7f7");

    /// <summary>完了済みの Prepare、発行済みの Charge、待機中の Approve を持つ Checkpoint から回復する場面を組み立てる。</summary>
    private static ExecutionService BuildDispatchedRecoverService(
        SqliteTestDatabase sqlite,
        IExecutionEngine engine,
        IActionDeliveryPolicyResolver policies,
        bool cancelRequested,
        CompiledWorkflowDefinition? definition = null,
        string? executionGraphHash = null,
        string? checkpointGraphHash = null)
    {
        var now = DateTime.UtcNow;
        var definitionId = Guid.NewGuid();
        var graphHash = definition is null ? DummyGraphHash : Statevia.Core.Engine.Definition.GraphHasher.Compute(definition);
        var version = new DefinitionVersionRow
        {
            DefinitionVersionId = Guid.NewGuid(),
            DefinitionId = definitionId,
            Version = 1,
            SourceYaml = "yaml",
            CompiledJson = "{}",
            CreatedAt = now
        };
        var baseline = CreateMinimalCheckpoint(DispatchedRecoverExecutionId.ToString());
        var checkpoint = new ExecutionRuntimeCheckpoint
        {
            ExecutionId = baseline.ExecutionId,
            CheckpointSeq = baseline.CheckpointSeq,
            DefinitionName = baseline.DefinitionName,
            GraphHash = checkpointGraphHash ?? graphHash,
            ActiveStates = ["Charge"],
            StateOccurrences = new Dictionary<string, int> { ["Prepare"] = 1, ["Charge"] = 1, ["Approve"] = 1 },
            AppliedPublishClientEventIds = baseline.AppliedPublishClientEventIds,
            AppliedCancelClientEventIds = baseline.AppliedCancelClientEventIds,
            Context = baseline.Context,
            Join = baseline.Join,
            PendingWaits = baseline.PendingWaits,
            Graph = new CheckpointGraphData
            {
                Nodes =
                [
                    new CheckpointGraphNode { NodeId = "n1", NodeName = "Prepare", NodeType = "Task", StartedAt = now, CompletedAt = now, Fact = "Completed", Occurrence = 1, DeliveryCount = 1 },
                    new CheckpointGraphNode { NodeId = "n2", NodeName = "Charge", NodeType = "Task", StartedAt = now, Occurrence = 1, DeliveryCount = 1 },
                    new CheckpointGraphNode { NodeId = "n3", NodeName = "Approve", NodeType = "Wait", StartedAt = now, Occurrence = 1 },
                ],
                Edges = [new CheckpointGraphEdge { From = "n1", To = "n2", Type = "Next" }],
            },
        };
        var executions = new FakeExecutionRepository();
        executions.ByIdResult = new ExecutionRow
        {
            ExecutionId = DispatchedRecoverExecutionId,
            TenantId = TestTenantIds.T1TenantId,
            DefinitionId = definitionId,
            DefinitionVersionId = version.DefinitionVersionId,
            GraphHash = executionGraphHash ?? graphHash,
            Status = ExecutionProjectionStatuses.Running,
            StartedAt = now,
            CancelRequested = cancelRequested,
            UpdatedAt = now
        };
        return BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = engine,
                DisplayIds = new FakeDisplayIdService(),
                Compiler = new StubDefinitionCompilerService((definition ?? DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(DispatchedRecoverExecutionId),
                DedupService = new FakeCommandDedupService(null),
                Executions = executions,
                Definitions = new StubDefinitionRepository
                {
                    LatestDetail = new DefinitionDetail
                    {
                        Definition = new DefinitionRow
                        {
                            DefinitionId = definitionId,
                            TenantId = TestTenantIds.T1TenantId,
                            ProjectId = Guid.NewGuid(),
                            Slug = "def",
                            Name = "def",
                            LatestVersion = 1,
                            CreatedAt = now,
                            UpdatedAt = now
                        },
                        Version = version
                    },
                    VersionById = version,
                    VersionByNumber = version
                },
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                CheckpointStore = new FakeExecutionCheckpointStore
                {
                    DocumentById = new ExecutionCheckpointDocument
                    {
                        ExecutionId = DispatchedRecoverExecutionId,
                        CheckpointJson = JsonSerializer.Serialize(
                            checkpoint,
                            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
                        CheckpointSeq = 1,
                        SchemaVersion = ExecutionRuntimeCheckpoint.CurrentSchemaVersion,
                        UpdatedAt = now
                    }
                },
                DeliveryPolicies = policies,
                OwnershipTracker = OwnedBy(DispatchedRecoverExecutionId),
            });
    }

    /// <summary>決めた配送ポリシーを返し、確かめた State を記録する。</summary>
    private sealed class StubDeliveryPolicyResolver : IActionDeliveryPolicyResolver
    {
        /// <summary>返す配送ポリシー。null のときは、確かめられない例外にする。</summary>
        public ActionDeliveryPolicy? Policy { get; init; } = ActionDeliveryPolicy.Redeliver;

        public List<string> ResolvedStates { get; } = [];

        public ActionDeliveryPolicy Resolve(Guid tenantId, CompiledWorkflowDefinition definition, string stateName)
        {
            ResolvedStates.Add(stateName);
            return Policy ?? throw new ActionDeliveryPolicyUnavailableException(stateName);
        }
    }

    /// <summary>
    /// 同じ冪等キーの開始が同時に届いて一意制約に当たったら、先に受け付けた実行の応答を返す。先の応答が読めなければ例外のままにする。
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartAsync_WhenConcurrentStartCommittedFirst_ReturnsAcceptedExecution(bool acceptedIsReadable)
    {
        // Arrange
        var defUuid = Guid.NewGuid();
        var accepted = new ExecutionResponse { DisplayId = "WF-FIRST", ResourceId = Guid.NewGuid(), Status = "Running", StartedAt = DateTime.UtcNow };
        var dedupRepo = new FakeCommandDedupRepository
        {
            SaveException = new Microsoft.EntityFrameworkCore.DbUpdateException(
                "duplicate",
                new Microsoft.Data.Sqlite.SqliteException("UNIQUE constraint failed", 19)),
        };
        dedupRepo.OnSave = () => dedupRepo.NextFindValid = acceptedIsReadable
            ? new CommandDedupRow
            {
                DedupKey = "start-dedup",
                Endpoint = "POST /internal/workflow-action",
                IdempotencyKey = "v1:child",
                StatusCode = 201,
                ResponseBody = JsonSerializer.Serialize(accepted, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
                CreatedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddHours(24)
            }
            : null;
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildChildStartService(sqlite, defUuid, dedupRepo, new FakeCommandDedupService(new CommandDedupKey
        {
            DedupKey = "start-dedup",
            Endpoint = "POST /internal/workflow-action",
            IdempotencyKey = "v1:child"
        }));

        // Act
        var act = () => sut.StartAsync(
            new StartExecutionRequest { DefinitionId = "def" },
            "v1:child",
            new CommandRequestContext("POST", "/internal/workflow-action"),
            CancellationToken.None);

        // Assert
        if (acceptedIsReadable)
            Assert.Equal(accepted.ResourceId, (await act()).ResourceId);
        else
            await Assert.ThrowsAsync<Microsoft.EntityFrameworkCore.DbUpdateException>(act);
    }

    /// <summary>
    /// workflow Action のやり直しで入力が前と変わっても、本文の違いを競合にせず、先に開始した子を返す。二つ目は開始しない。
    /// </summary>
    [Fact]
    public async Task StartAsync_WhenWorkflowActionRetriesWithDifferentInput_ReturnsFirstChild()
    {
        // Arrange
        const string key = "v1:child";
        var dedupService = new Statevia.Core.Application.Services.CommandDedupService();
        var context = new CommandRequestContext("POST", "/internal/workflow-action", Guid.NewGuid());
        var first = new ExecutionResponse { DisplayId = "WF-FIRST", ResourceId = Guid.NewGuid(), Status = "Running", StartedAt = DateTime.UtcNow };
        var recorded = new CommandDedupRow
        {
            DedupKey = dedupService.Create("t1", key, context.Method, context.Path)!.Value.DedupKey,
            Endpoint = "POST /internal/workflow-action",
            IdempotencyKey = key,
            StatusCode = 201,
            ResponseBody = JsonSerializer.Serialize(first, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddHours(24)
        };
        var dedupRepo = new FakeCommandDedupRepository { FindValidByKey = dedupKey => dedupKey == recorded.DedupKey ? recorded : null, NextConflictingRow = recorded };
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildChildStartService(sqlite, Guid.NewGuid(), dedupRepo, dedupService);

        // Act
        var response = await sut.StartAsync(
            new StartExecutionRequest { DefinitionId = "def", Input = JsonSerializer.SerializeToElement(new { now = "2026-12-31T00:00:01Z" }) },
            key,
            context,
            CancellationToken.None);

        // Assert
        Assert.Equal(first.ResourceId, response.ResourceId);
        Assert.Empty(dedupRepo.SavedRows);
    }

    private static ExecutionService BuildChildStartService(
        SqliteTestDatabase sqlite,
        Guid definitionId,
        FakeCommandDedupRepository dedup,
        ICommandDedupService dedupService) =>
        BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = new FakeExecutionEngine(),
                DisplayIds = new FakeDisplayIdService
                {
                    ResolveResultDefinition = definitionId,
                    AllocateResultWorkflow = "WF-CHILD",
                    GetDisplayIdResult = "def-disp"
                },
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(Guid.NewGuid()),
                DedupService = dedupService,
                Executions = new FakeExecutionRepository(),
                Definitions = StubDefinitionRepositoryFactory.ForDefinition(definitionId, TestTenantIds.T1TenantId, "def"),
                Dedup = dedup,
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                WorkQueue = new CapturingWorkQueue(),
            });

    /// <summary>HTTP の再開・イベント送信の受け付けを確かめる場面（実行 1 つ、待機の行、work queue、command_dedup）。</summary>
    private sealed record WaitAcceptScenario(
        IExecutionService Sut,
        Guid ExecutionId,
        FakeExecutionEngine Engine,
        CapturingWorkQueue WorkQueue,
        FakeCommandDedupRepository Dedup,
        FakeEventStoreRepository EventStore);

    /// <summary>受け付けの場面を組み立てる。</summary>
    private static WaitAcceptScenario BuildWaitAcceptScenario(
        SqliteTestDatabase sqlite,
        IReadOnlyList<ExecutionWaitRow> waits,
        string status = ExecutionProjectionStatuses.Running,
        CommandDedupKey? dedupKey = null,
        Action<ExecutionRow, int>? onGetById = null)
    {
        var executionId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var engine = new FakeExecutionEngine();
        var workQueue = new CapturingWorkQueue();
        var dedupRepo = new FakeCommandDedupRepository();
        var eventStore = new FakeEventStoreRepository();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = engine,
                DisplayIds = new FakeDisplayIdService { ResolveResultExecution = executionId },
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(Guid.Parse("33333333-3333-3333-3333-333333333333")),
                DedupService = new FakeCommandDedupService(dedupKey),
                Executions = new FakeExecutionRepository
                {
                    ByIdResult = new ExecutionRow
                    {
                        ExecutionId = executionId,
                        TenantId = TestTenantIds.T1TenantId,
                        DefinitionId = Guid.NewGuid(),
                        DefinitionVersionId = Guid.NewGuid(),
                        GraphHash = DummyGraphHash,
                        Status = status,
                        StartedAt = DateTime.UtcNow,
                        UpdatedAt = DateTime.UtcNow
                    },
                    OnGetById = onGetById
                },
                Definitions = StubDefinitionRepositoryFactory.ForDefinition(Guid.NewGuid(), TestTenantIds.T1TenantId, "def"),
                Dedup = dedupRepo,
                EventStore = eventStore,
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                WorkQueue = workQueue,
                WaitRepo = new FakeExecutionWaitRepository { ListByExecutionIdResult = waits }
            });
        return new WaitAcceptScenario(sut, executionId, engine, workQueue, dedupRepo, eventStore);
    }

    /// <summary>受け付けの場面で使う待機の行。</summary>
    private static ExecutionWaitRow AcceptWait(string nodeId, params string[] allowedEvents) => new()
    {
        ExecutionId = Guid.Parse("22222222-2222-2222-2222-222222222222"),
        NodeId = nodeId,
        WaitKind = ExecutionWaitKind.EventWait,
        AllowedEvents = allowedEvents
    };

    /// <summary>積んだ Resume の work item の payload を読む。</summary>
    private static ExecutionResumeWorkItemPayload ReadResumePayload(ExecutionWorkItemRow item) =>
        JsonSerializer.Deserialize<ExecutionResumeWorkItemPayload>(item.Payload, ExecutionWorkItemPayloadJson.Options)!;

    /// <summary>HTTP の再開は、Engine を載せずに Resume の work item を積み、受け付けた Actor を写す。</summary>
    [Fact]
    public async Task ResumeNodeAsync_WhenHttpAndWaitMatches_EnqueuesResumeWithoutEngine()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = BuildWaitAcceptScenario(sqlite, [AcceptWait("wait-1", "Approve")]);

        // Act
        await scenario.Sut.ResumeNodeAsync(
            "X",
            "wait-1",
            "approve",
            idempotencyKey: "idem-1",
            new CommandRequestContext("POST", "/v1/executions/X/nodes/wait-1/resume"),
            CancellationToken.None);

        // Assert
        var item = Assert.Single(scenario.WorkQueue.Items);
        Assert.Equal(ExecutionWorkItemKinds.Resume, item.Kind);
        Assert.Equal(scenario.ExecutionId, item.ExecutionId);
        Assert.Equal(
            new ExecutionResumeWorkItemPayload(ExecutionResumeWorkItemModes.Event, "wait-1", "Approve"),
            ReadResumePayload(item));
        Assert.Equal(FixedAuditContext.DefaultOrigin.Actor.Id, item.ActorId);
        Assert.Equal(FixedAuditContext.DefaultOrigin.CorrelationId, item.CorrelationId);
        Assert.Null(scenario.Engine.ResumeWaitNodeLastNodeId);
        Assert.Equal(0, scenario.Engine.RestoreCalls);
        Assert.Empty(scenario.EventStore.Appended);
    }

    /// <summary>HTTP の再開で待機が無いときは 422 にし、積まず、冪等キーも記録しない。</summary>
    [Fact]
    public async Task ResumeNodeAsync_WhenHttpAndWaitIsMissing_ThrowsValidationWithoutEnqueue()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var dedupKey = new CommandDedupKey { DedupKey = "k", Endpoint = "POST /resume", IdempotencyKey = "idem" };
        var scenario = BuildWaitAcceptScenario(sqlite, [AcceptWait("wait-2", "Approve")], dedupKey: dedupKey);

        // Act
        var ex = await Assert.ThrowsAsync<ApiValidationException>(() => scenario.Sut.ResumeNodeAsync(
            "X",
            "wait-1",
            "Approve",
            idempotencyKey: "idem",
            new CommandRequestContext("POST", "/v1/executions/X/nodes/wait-1/resume"),
            CancellationToken.None));

        // Assert
        Assert.Contains("wait-1", ex.Message, StringComparison.Ordinal);
        Assert.Empty(scenario.WorkQueue.Items);
        Assert.Empty(scenario.Dedup.SavedRows);
    }

    /// <summary>終端の確認の後、照合までのあいだに実行が終端して待機が消えたら、遅い再開と同じく例外にせず、積まない。</summary>
    [Fact]
    public async Task ResumeNodeAsync_WhenHttpAndExecutionBecomesTerminalBeforeMatch_ReturnsWithoutEnqueue()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = BuildWaitAcceptScenario(
            sqlite,
            [],
            onGetById: (row, calls) =>
            {
                if (calls >= 2)
                    row.Status = ExecutionProjectionStatuses.Completed;
            });

        // Act
        await scenario.Sut.ResumeNodeAsync(
            "X",
            "wait-1",
            "Approve",
            idempotencyKey: null,
            new CommandRequestContext("POST", "/v1/executions/X/nodes/wait-1/resume"),
            CancellationToken.None);

        // Assert
        Assert.Empty(scenario.WorkQueue.Items);
    }

    /// <summary>同じ冪等キーの要求が同時に届き、command_dedup の一意制約に当たったら、受け付け済みとして例外にしない。</summary>
    [Fact]
    public async Task ResumeNodeAsync_WhenHttpDedupInsertConflicts_ReturnsAsAccepted()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var dedupKey = new CommandDedupKey { DedupKey = "k", Endpoint = "POST /resume", IdempotencyKey = "idem" };
        var scenario = BuildWaitAcceptScenario(sqlite, [AcceptWait("wait-1", "Approve")], dedupKey: dedupKey);
        scenario.Dedup.SaveException = new DbUpdateException(
            "dup",
            new Npgsql.PostgresException(
                messageText: "duplicate key",
                severity: "ERROR",
                invariantSeverity: "ERROR",
                sqlState: "23505"));

        // Act
        var exception = await Record.ExceptionAsync(() => scenario.Sut.ResumeNodeAsync(
            "X",
            "wait-1",
            "Approve",
            idempotencyKey: "idem",
            new CommandRequestContext("POST", "/v1/executions/X/nodes/wait-1/resume"),
            CancellationToken.None));

        // Assert
        Assert.Null(exception);
        Assert.Empty(scenario.WorkQueue.Items);
    }

    /// <summary>HTTP の再開で冪等キーがあれば、work item と同じトランザクションで command_dedup を記録する。</summary>
    [Fact]
    public async Task ResumeNodeAsync_WhenHttpWithIdempotencyKey_SavesDedupAndEnqueues()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var dedupKey = new CommandDedupKey { DedupKey = "k", Endpoint = "POST /resume", IdempotencyKey = "idem" };
        var scenario = BuildWaitAcceptScenario(sqlite, [AcceptWait("wait-1", "Approve")], dedupKey: dedupKey);

        // Act
        await scenario.Sut.ResumeNodeAsync(
            "X",
            "wait-1",
            "Approve",
            idempotencyKey: "idem",
            new CommandRequestContext("POST", "/v1/executions/X/nodes/wait-1/resume"),
            CancellationToken.None);

        // Assert
        Assert.Single(scenario.WorkQueue.Items);
        var saved = Assert.Single(scenario.Dedup.SavedRows);
        Assert.Equal("k", saved.DedupKey);
    }

    /// <summary>HTTP のイベント送信は、唯一の待機と許可イベントに照合して Resume の work item を積む。</summary>
    [Fact]
    public async Task PublishEventAsync_WhenHttpAndSoleWaitMatches_EnqueuesResumeForThatWait()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = BuildWaitAcceptScenario(sqlite, [AcceptWait("wait-1", "Go")]);

        // Act
        await scenario.Sut.PublishEventAsync(
            "X",
            " go ",
            idempotencyKey: null,
            new CommandRequestContext("POST", "/v1/executions/X/events"),
            CancellationToken.None);

        // Assert
        var item = Assert.Single(scenario.WorkQueue.Items);
        Assert.Equal(
            new ExecutionResumeWorkItemPayload(ExecutionResumeWorkItemModes.Event, "wait-1", "Go"),
            ReadResumePayload(item));
        Assert.Null(scenario.Engine.PublishEventLastName);
    }

    /// <summary>HTTP のイベント送信で待機が複数あるときは、互換の条件の外として 422 にし、積まない。</summary>
    [Fact]
    public async Task PublishEventAsync_WhenHttpAndMultipleWaits_ThrowsValidationWithoutEnqueue()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = BuildWaitAcceptScenario(sqlite, [AcceptWait("wait-1", "Go"), AcceptWait("wait-2", "Go")]);

        // Act
        var ex = await Assert.ThrowsAsync<ApiValidationException>(() => scenario.Sut.PublishEventAsync(
            "X",
            "Go",
            idempotencyKey: null,
            new CommandRequestContext("POST", "/v1/executions/X/events"),
            CancellationToken.None));

        // Assert
        Assert.Contains("exactly one active Wait node", ex.Message, StringComparison.Ordinal);
        Assert.Empty(scenario.WorkQueue.Items);
    }

    /// <summary>HTTP のイベント送信で実行がすでに終端なら、再開とそろえて 204 で何もしない。</summary>
    [Fact]
    public async Task PublishEventAsync_WhenHttpAndExecutionTerminal_ReturnsWithoutEnqueue()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = BuildWaitAcceptScenario(sqlite, [], status: ExecutionProjectionStatuses.Completed);

        // Act
        await scenario.Sut.PublishEventAsync(
            "X",
            "Go",
            idempotencyKey: null,
            new CommandRequestContext("POST", "/v1/executions/X/events"),
            CancellationToken.None);

        // Assert
        Assert.Empty(scenario.WorkQueue.Items);
        Assert.Null(scenario.Engine.PublishEventLastName);
    }

    /// <summary>Worker が Resume を適用する直前に、載せた実行の実行グラフで待機がもう解消済みなら、再開せず、記録も残さず、例外にせずに終える。</summary>
    [Fact]
    public async Task ResumeNodeAsync_WhenWorkerAndWaitNoLongerActive_SkipsWithoutResumeOrRecords()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = BuildWaitAcceptScenario(sqlite, [AcceptWait("wait-1", "Approve")]);
        // 待機の行は残っているが、載せた Engine の実行グラフでは wait-1 はもう解消済み（wait-2 で止まっている）。
        scenario.Engine.SnapshotToReturn = new ExecutionSnapshot
        {
            ExecutionId = scenario.ExecutionId.ToString(),
            WorkflowName = "wf",
            ActiveStates = ["flow.wait2"],
            IsCompleted = false,
            IsCancelled = false,
            IsFailed = false
        };
        scenario.Engine.GraphJsonToReturn =
            """{"nodes":[{"nodeId":"wait-1","nodeName":"flow.wait","nodeType":"Wait","startedAt":"2026-05-26T00:00:00Z","completedAt":"2026-05-26T00:00:01Z","allowedEvents":["Approve"]},{"nodeId":"wait-2","nodeName":"flow.wait2","nodeType":"Wait","startedAt":"2026-05-26T00:00:01Z","allowedEvents":["Approve"]}]}""";

        // Act
        await scenario.Sut.ResumeNodeAsync(
            "X",
            "wait-1",
            "Approve",
            idempotencyKey: null,
            new CommandRequestContext("WORKER", "/internal", WorkItemId: Guid.NewGuid()),
            CancellationToken.None);

        // Assert
        Assert.Null(scenario.Engine.ResumeWaitNodeLastNodeId);
        Assert.Equal(0, scenario.Engine.RestoreCalls);
        Assert.Empty(scenario.EventStore.Appended);
        Assert.Empty(scenario.WorkQueue.Items);
    }

    /// <summary>HTTP Cancel + 冪等キーで Cancel enqueue 時に dedup を保存する。</summary>
    [Fact]
    public async Task CancelAsync_WithWorkQueueAndIdempotency_SavesDedupAndEnqueues()
    {
        // Arrange
        var executionId = Guid.Parse("04040404-0404-0404-0404-040404040404");
        var workQueue = new CapturingWorkQueue();
        var dedupKey = new CommandDedupKey
        {
            DedupKey = "cancel-dedup",
            Endpoint = "POST /v1/executions/x/cancel",
            IdempotencyKey = "idem-cancel"
        };
        var dedupRepo = new FakeCommandDedupRepository();
        var display = new FakeDisplayIdService { ResolveResultExecution = executionId };
        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = Guid.NewGuid(),
                DefinitionVersionId = Guid.NewGuid(),
                GraphHash = DummyGraphHash,
                Status = ExecutionProjectionStatuses.Running,
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            }
        };
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = new FakeExecutionEngine(),
                DisplayIds = display,
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(Guid.NewGuid()),
                DedupService = new FakeCommandDedupService(dedupKey),
                Executions = executionRepo,
                Definitions = StubDefinitionRepositoryFactory.ForDefinition(Guid.NewGuid(), TestTenantIds.T1TenantId, "def"),
                Dedup = dedupRepo,
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                WorkQueue = workQueue,
            });

        // Act
        await sut.CancelAsync(
            executionId.ToString("D"),
            idempotencyKey: "idem-cancel",
            new CommandRequestContext("POST", "/v1/executions/x/cancel"),
            CancellationToken.None);

        // Assert
        Assert.Single(workQueue.Items);
        Assert.Single(dedupRepo.SavedRows);
    }

    /// <summary>HTTP Start + 冪等キーで Start enqueue 時に dedup を保存する。</summary>
    [Fact]
    public async Task StartAsync_WithWorkQueueAndIdempotency_SavesDedupAndEnqueues()
    {
        // Arrange
        var defUuid = Guid.Parse("05050505-0505-0505-0505-050505050505");
        var executionId = Guid.Parse("06060606-0606-0606-0606-060606060606");
        var workQueue = new CapturingWorkQueue();
        var dedupKey = new CommandDedupKey
        {
            DedupKey = "start-dedup",
            Endpoint = "POST /v1/executions",
            IdempotencyKey = "idem-start"
        };
        var dedupRepo = new FakeCommandDedupRepository();
        var display = new FakeDisplayIdService
        {
            ResolveResultDefinition = defUuid,
            AllocateResultWorkflow = "WF-Q-2",
            GetDisplayIdResult = "def-disp"
        };
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = new FakeExecutionEngine(),
                DisplayIds = display,
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(executionId),
                DedupService = new FakeCommandDedupService(dedupKey),
                Executions = new FakeExecutionRepository(),
                Definitions = StubDefinitionRepositoryFactory.ForDefinition(defUuid, TestTenantIds.T1TenantId, "def"),
                Dedup = dedupRepo,
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                WorkQueue = workQueue,
            });

        using var inputDoc = JsonDocument.Parse("{}");
        var request = new StartExecutionRequest { DefinitionId = "def-q", Input = inputDoc.RootElement };

        // Act
        var response = await sut.StartAsync(
            request,
            idempotencyKey: "idem-start",
            new CommandRequestContext("POST", "/v1/executions"),
            CancellationToken.None);

        // Assert
        Assert.Equal(executionId, response.ResourceId);
        Assert.Single(workQueue.Items);
        Assert.Single(dedupRepo.SavedRows);
    }

    /// <summary>スケジュール発火のキュー受理は、要求の文脈が渡す scheduler を WorkflowStarted に残し、Owner は文脈の Principal にする。</summary>
    [Fact]
    public async Task StartAsync_WhenSchedulerContextWithWorkQueue_RecordsSchedulerActorAndOwner()
    {
        // Arrange
        var defUuid = Guid.Parse("07070707-0707-0707-0707-070707070707");
        var executionId = Guid.Parse("08080808-0808-0808-0808-080808080808");
        var scheduleId = Guid.Parse("09090909-0909-0909-0909-090909090909");
        var ownerPrincipalId = Guid.Parse("0a0a0a0a-0a0a-0a0a-0a0a-0a0a0a0a0a0a");
        var eventStore = new FakeEventStoreRepository();
        var executionRepo = new FakeExecutionRepository();
        var display = new FakeDisplayIdService
        {
            ResolveResultDefinition = defUuid,
            AllocateResultWorkflow = "WF-SCHED",
            GetDisplayIdResult = "def-disp"
        };
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = new FakeExecutionEngine(),
                DisplayIds = display,
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(executionId),
                DedupService = new FakeCommandDedupService(null),
                Executions = executionRepo,
                Definitions = StubDefinitionRepositoryFactory.ForDefinition(defUuid, TestTenantIds.T1TenantId, "def"),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = eventStore,
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                WorkQueue = new CapturingWorkQueue(),
            });
        sqlite.TenantAccessor.Set(TestTenantIds.T1Context with { PrincipalId = ownerPrincipalId });

        // Act
        await sut.StartAsync(
            new StartExecutionRequest { DefinitionId = "def-sched" },
            idempotencyKey: $"{scheduleId:N}:2026-09-19T03:00:00.0000000Z",
            new CommandRequestContext(
                "SCHEDULER",
                $"/v1/schedules/{scheduleId:D}/fires",
                ScheduleId: scheduleId,
                AuditOrigin: new AuditOrigin(AuditActor.ForScheduler(scheduleId), null)),
            CancellationToken.None);

        // Assert
        var started = Assert.Single(eventStore.Appended);
        Assert.Equal(EventStoreEventType.WorkflowStarted, started.Type);
        Assert.Equal(new AuditOrigin(AuditActor.ForScheduler(scheduleId), null), started.Origin);
        var snapshot = ExecutionSecuritySnapshotJson.TryDeserialize(
            Assert.Single(executionRepo.Added).Execution.SecuritySnapshotJson);
        Assert.NotNull(snapshot);
        Assert.Equal(ownerPrincipalId, snapshot.StartedByPrincipalId);
    }

    /// <summary>HTTP Start の WorkflowStarted には、今の要求の Actor と相関 ID を残す。</summary>
    [Fact]
    public async Task StartAsync_WhenHttpContext_RecordsRequestActorAndCorrelationId()
    {
        // Arrange
        var defUuid = Guid.Parse("0b0b0b0b-0b0b-0b0b-0b0b-0b0b0b0b0b0b");
        var executionId = Guid.Parse("0c0c0c0c-0c0c-0c0c-0c0c-0c0c0c0c0c0c");
        var eventStore = new FakeEventStoreRepository();
        var engineSnapshot = new ExecutionSnapshot
        {
            ExecutionId = executionId.ToString(),
            WorkflowName = "wf",
            ActiveStates = Array.Empty<string>(),
            IsCompleted = true,
            IsCancelled = false,
            IsFailed = false
        };
        var display = new FakeDisplayIdService
        {
            ResolveResultDefinition = defUuid,
            AllocateResultWorkflow = "WF-HTTP",
            GetDisplayIdResult = "def-disp"
        };
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = new FakeExecutionEngine
                {
                    SnapshotToReturn = engineSnapshot,
                    GraphJsonToReturn = "{\"nodes\":[]}"
                },
                DisplayIds = display,
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(executionId),
                DedupService = new FakeCommandDedupService(null),
                Executions = new FakeExecutionRepository(),
                Definitions = StubDefinitionRepositoryFactory.ForDefinition(defUuid, TestTenantIds.T1TenantId, "def"),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = eventStore,
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
            });

        // Act
        await sut.StartAsync(
            new StartExecutionRequest { DefinitionId = "def-http" },
            idempotencyKey: null,
            new CommandRequestContext("POST", "/v1/executions"),
            CancellationToken.None);

        // Assert
        var started = Assert.Single(eventStore.Appended);
        Assert.Equal(EventStoreEventType.WorkflowStarted, started.Type);
        Assert.Equal(FixedAuditContext.DefaultOrigin, started.Origin);
    }

    /// <summary>Owned session 獲得失敗時は null を返す。</summary>
    [Fact]
    public async Task BeginOwnedSessionAsync_WhenAcquireFails_ReturnsNull()
    {
        // Arrange
        var executionId = Guid.Parse("01010101-0101-0101-0101-010101010101");
        var checkpointStore = new FakeExecutionCheckpointStore { AcquireGenerationToReturn = null };
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = new FakeExecutionEngine(),
                DisplayIds = new FakeDisplayIdService(),
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(executionId),
                DedupService = new FakeCommandDedupService(null),
                Executions = new FakeExecutionRepository(),
                Definitions = StubDefinitionRepositoryFactory.ForDefinition(Guid.NewGuid(), TestTenantIds.T1TenantId, "def"),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                CheckpointStore = checkpointStore,
            });

        // Act
        var generation = await sut.BeginOwnedSessionAsync(
            executionId,
            "worker-1",
            TimeSpan.FromMinutes(1),
            CancellationToken.None);

        // Assert
        Assert.Null(generation);
        Assert.Equal(1, checkpointStore.AcquireCalls);
    }

    /// <summary>ownership が無い Renew は true を返す。</summary>
    [Fact]
    public async Task RenewOwnedSessionLeaseAsync_WhenOwnershipMissing_ReturnsTrue()
    {
        // Arrange
        var executionId = Guid.Parse("02020202-0202-0202-0202-020202020202");
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = new FakeExecutionEngine(),
                DisplayIds = new FakeDisplayIdService(),
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(executionId),
                DedupService = new FakeCommandDedupService(null),
                Executions = new FakeExecutionRepository(),
                Definitions = StubDefinitionRepositoryFactory.ForDefinition(Guid.NewGuid(), TestTenantIds.T1TenantId, "def"),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
            });

        // Act
        var renewed = await sut.RenewOwnedSessionLeaseAsync(
            executionId,
            TimeSpan.FromMinutes(1),
            CancellationToken.None);

        // Assert
        Assert.True(renewed);
    }

    /// <summary>所有を失っていたら、ステップの保存は所有の喪失の例外にする（Engine に次の Action を呼ばせない）。</summary>
    [Fact]
    public async Task PersistCheckpointKeepLoadedAsync_WhenOwnershipLost_Throws()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new TerminalCheckScenario(sqlite, ExecutionProjectionStatuses.Running, owned: true);
        scenario.Checkpoints.StepSaveResult = false;
        scenario.Checkpoints.LockOwnershipResult = false;

        // Act
        var act = () => scenario.Service.PersistCheckpointKeepLoadedAsync(
            CreateMinimalCheckpoint(scenario.ExecutionId.ToString()),
            CancellationToken.None);

        // Assert
        await Assert.ThrowsAsync<ExecutionOwnershipLostException>(act);
    }

    /// <summary>保存したステップの Checkpoint のバイト数を、終端でないステップでも終端のステップでも 1 回だけログに出す。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PersistCheckpointKeepLoadedAsync_WhenSaved_LogsCheckpointBytes(bool completed)
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new TerminalCheckScenario(sqlite, ExecutionProjectionStatuses.Running, owned: true);

        // Act
        await scenario.Service.PersistCheckpointKeepLoadedAsync(
            CreateMinimalCheckpoint(scenario.ExecutionId.ToString(), (Completed: completed, Cancelled: false, Failed: false)),
            CancellationToken.None);

        // Assert
        Assert.Contains($"ExecutionId={scenario.ExecutionId}", Assert.Single(scenario.CheckpointLogs.Messages), StringComparison.Ordinal);
    }

    /// <summary>新しい断面が保存済みで書かなかったステップは、Checkpoint のバイト数をログに出さない。</summary>
    [Fact]
    public async Task PersistCheckpointKeepLoadedAsync_WhenNotSaved_DoesNotLogCheckpointBytes()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new TerminalCheckScenario(sqlite, ExecutionProjectionStatuses.Running, owned: true);
        scenario.Checkpoints.StepSaveResult = false;
        scenario.Checkpoints.DocumentById!.CheckpointSeq = 2;

        // Act
        await scenario.Service.PersistCheckpointKeepLoadedAsync(
            CreateMinimalCheckpoint(scenario.ExecutionId.ToString(), checkpointSeq: 2),
            CancellationToken.None);

        // Assert
        Assert.Empty(scenario.CheckpointLogs.Messages);
    }

    /// <summary>同じか新しい断面が保存済みで書かなかったなら、成功とみなし、Engine を降ろさない。</summary>
    [Fact]
    public async Task PersistCheckpointKeepLoadedAsync_WhenNewerCheckpointSaved_Succeeds()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new TerminalCheckScenario(sqlite, ExecutionProjectionStatuses.Running, owned: true);
        scenario.Checkpoints.StepSaveResult = false;
        scenario.Checkpoints.DocumentById!.CheckpointSeq = 2;

        // Act
        await scenario.Service.PersistCheckpointKeepLoadedAsync(
            CreateMinimalCheckpoint(scenario.ExecutionId.ToString(), checkpointSeq: 2),
            CancellationToken.None);

        // Assert
        Assert.Single(scenario.Checkpoints.StepSaves);
        Assert.Equal(0, scenario.Engine.AbortCalls);
    }

    /// <summary>コミットの応答だけを失ってやり直したとき（同じ断面が保存済み）も、その断面が閉じた再開を、保存できたものとして完了にする。</summary>
    [Fact]
    public async Task PersistCheckpointKeepLoadedAsync_WhenStepWasAlreadySaved_SettlesPendingResume()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new TerminalCheckScenario(sqlite, ExecutionProjectionStatuses.Running, owned: true);
        scenario.Checkpoints.StepSaveResult = false;
        scenario.Checkpoints.DocumentById!.CheckpointSeq = 2;
        var resume = new PendingResume(Guid.NewGuid(), TestTenantIds.T1TenantId, "wait-1", "{}", AuditOrigin.System);
        scenario.Ownership.SetPendingResume(scenario.ExecutionId, resume);
        var baseline = CreateMinimalCheckpoint(scenario.ExecutionId.ToString(), checkpointSeq: 2);
        var step = new ExecutionRuntimeCheckpoint
        {
            ExecutionId = baseline.ExecutionId,
            CheckpointSeq = baseline.CheckpointSeq,
            DefinitionName = baseline.DefinitionName,
            ActiveStates = baseline.ActiveStates,
            GraphHash = baseline.GraphHash,
            StateOccurrences = baseline.StateOccurrences,
            AppliedPublishClientEventIds = baseline.AppliedPublishClientEventIds,
            AppliedCancelClientEventIds = baseline.AppliedCancelClientEventIds,
            Context = baseline.Context,
            Graph = new CheckpointGraphData
            {
                Nodes = [new CheckpointGraphNode { NodeId = "wait-1", NodeName = "Approve", NodeType = "Wait", StartedAt = DateTime.UtcNow, Fact = Fact.Completed }],
                Edges = []
            },
            Join = baseline.Join,
            PendingWaits = []
        };

        // Act
        await scenario.Service.PersistCheckpointKeepLoadedAsync(step, CancellationToken.None);

        // Assert
        Assert.True(await resume.Settled.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Empty(scenario.Ownership.GetPendingResumes(scenario.ExecutionId));
    }

    /// <summary>書けなかった理由が分からなければ、保存できたことにせず例外にする。</summary>
    [Fact]
    public async Task PersistCheckpointKeepLoadedAsync_WhenRefusedWithoutReason_Throws()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new TerminalCheckScenario(sqlite, ExecutionProjectionStatuses.Running, owned: true);
        scenario.Checkpoints.StepSaveResult = false;

        // Act
        var act = () => scenario.Service.PersistCheckpointKeepLoadedAsync(
            CreateMinimalCheckpoint(scenario.ExecutionId.ToString(), checkpointSeq: 2),
            CancellationToken.None);

        // Assert
        await Assert.ThrowsAsync<InvalidOperationException>(act);
    }

    /// <summary>HTTP Start で work queue があるとき Engine を回さず Start work item を enqueue する。</summary>
    [Fact]
    public async Task StartAsync_WithWorkQueue_EnqueuesStartWorkItemWithoutEngineStart()
    {
        // Arrange
        var defUuid = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var executionId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var workQueue = new CapturingWorkQueue();
        var engine = new FakeExecutionEngine();
        var display = new FakeDisplayIdService
        {
            ResolveResultDefinition = defUuid,
            AllocateResultWorkflow = "WF-Q-1",
            GetDisplayIdResult = "def-disp"
        };
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = engine,
                DisplayIds = display,
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(executionId),
                DedupService = new FakeCommandDedupService(null),
                Executions = new FakeExecutionRepository(),
                Definitions = StubDefinitionRepositoryFactory.ForDefinition(defUuid, TestTenantIds.T1TenantId, "def"),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                WorkQueue = workQueue,
            });

        using var inputDoc = JsonDocument.Parse("{}");
        var request = new StartExecutionRequest { DefinitionId = "def-q", Input = inputDoc.RootElement };

        // Act
        var response = await sut.StartAsync(
            request,
            idempotencyKey: null,
            new CommandRequestContext("POST", "/v1/executions"),
            CancellationToken.None);

        // Assert
        Assert.False(engine.StartCalled);
        Assert.Equal(executionId, response.ResourceId);
        Assert.Equal(ExecutionContractStatuses.Active, response.Status);
        Assert.Single(workQueue.Items);
        Assert.Equal(ExecutionWorkItemKinds.Start, workQueue.Items[0].Kind);
        Assert.Equal(executionId, workQueue.Items[0].ExecutionId);
    }

    /// <summary>HTTP Start は Restore 不能なら 422 相当で実行行と item を残さない。</summary>
    [Fact]
    public async Task StartAsync_WithWorkQueue_WhenRestoreFails_ThrowsWithoutPersisting()
    {
        // Arrange
        var defUuid = Guid.Parse("11111111-1111-1111-1111-111111111112");
        var executionId = Guid.Parse("22222222-2222-2222-2222-222222222223");
        var workQueue = new CapturingWorkQueue();
        var executionRepo = new FakeExecutionRepository();
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = new FakeExecutionEngine(),
                DisplayIds = new FakeDisplayIdService
                {
                    ResolveResultDefinition = defUuid,
                    AllocateResultWorkflow = "WF-Q-422",
                    GetDisplayIdResult = "def-disp"
                },
                Compiler = new StubDefinitionCompilerService(
                    (DummyCompiledDefinition("def"), "{}"),
                    new ArgumentException(
                        "Unknown action 'noop': short names are not supported; use FQCN or moduleAlias.actionName.")),
                IdGenerator = new FixedIdGenerator(executionId),
                DedupService = new FakeCommandDedupService(null),
                Executions = executionRepo,
                Definitions = StubDefinitionRepositoryFactory.ForDefinition(defUuid, TestTenantIds.T1TenantId, "def"),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                WorkQueue = workQueue,
            });

        using var inputDoc = JsonDocument.Parse("{}");
        var request = new StartExecutionRequest { DefinitionId = "def-q", Input = inputDoc.RootElement };

        // Act
        var act = () => sut.StartAsync(
            request,
            idempotencyKey: null,
            new CommandRequestContext("POST", "/v1/executions"),
            CancellationToken.None);

        // Assert
        var ex = await Assert.ThrowsAsync<ApiValidationException>(act);
        Assert.Equal(
            Statevia.Core.Application.Services.ExecutionValidationMessages.StoredDefinitionVersionInvalid,
            ex.Message);
        Assert.Empty(executionRepo.Added);
        Assert.Empty(workQueue.Items);
    }

    /// <summary>
    /// HTTP Cancel 受理で Cancel enqueue と同時に cancelRequested を立てる。
    /// 受理の間に Worker が書いた終端を戻さないように、status と実行グラフは書かない。
    /// </summary>
    [Fact]
    public async Task CancelAsync_WithWorkQueue_MarksCancelRequestedWithoutWritingStatusOrGraph()
    {
        // Arrange
        var executionId = Guid.Parse("33333333-3333-3333-3333-333333333333");
        var workQueue = new CapturingWorkQueue();
        var display = new FakeDisplayIdService { ResolveResultExecution = executionId };
        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = Guid.NewGuid(),
                DefinitionVersionId = Guid.NewGuid(),
                GraphHash = DummyGraphHash,
                Status = ExecutionProjectionStatuses.Running,
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                CancelRequested = false
            },
            SnapshotByExecutionId = new ExecutionGraphSnapshotRow
            {
                ExecutionId = executionId,
                GraphJson = """{"nodes":[],"edges":[]}""",
                UpdatedAt = DateTime.UtcNow
            }
        };
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = new FakeExecutionEngine(),
                DisplayIds = display,
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(Guid.NewGuid()),
                DedupService = new FakeCommandDedupService(null),
                Executions = executionRepo,
                Definitions = StubDefinitionRepositoryFactory.ForDefinition(Guid.NewGuid(), TestTenantIds.T1TenantId, "def"),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                WorkQueue = workQueue,
            });

        // Act
        await sut.CancelAsync(
            executionId.ToString("D"),
            idempotencyKey: null,
            new CommandRequestContext("POST", "/v1/executions/x/cancel"),
            CancellationToken.None);

        // Assert
        Assert.Single(workQueue.Items);
        Assert.Equal(ExecutionWorkItemKinds.Cancel, workQueue.Items[0].Kind);
        Assert.Empty(executionRepo.Updates);
        Assert.Equal([executionId], executionRepo.CancelRequestedExecutionIds);
    }

    /// <summary>HTTP Cancel で work queue があるとき Cancel work item を enqueue する。</summary>
    [Fact]
    public async Task CancelAsync_WithWorkQueue_EnqueuesCancelWorkItem()
    {
        // Arrange
        var executionId = Guid.Parse("33333333-3333-3333-3333-333333333333");
        var workQueue = new CapturingWorkQueue();
        var display = new FakeDisplayIdService { ResolveResultExecution = executionId };
        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = Guid.NewGuid(),
                DefinitionVersionId = Guid.NewGuid(),
                GraphHash = DummyGraphHash,
                Status = ExecutionProjectionStatuses.Running,
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            }
        };
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = new FakeExecutionEngine(),
                DisplayIds = display,
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(Guid.NewGuid()),
                DedupService = new FakeCommandDedupService(null),
                Executions = executionRepo,
                Definitions = StubDefinitionRepositoryFactory.ForDefinition(Guid.NewGuid(), TestTenantIds.T1TenantId, "def"),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                WorkQueue = workQueue,
            });

        // Act
        await sut.CancelAsync(
            executionId.ToString("D"),
            idempotencyKey: null,
            new CommandRequestContext("POST", "/v1/executions/x/cancel"),
            CancellationToken.None);

        // Assert
        Assert.Single(workQueue.Items);
        Assert.Equal(ExecutionWorkItemKinds.Cancel, workQueue.Items[0].Kind);
        Assert.Equal(executionId, workQueue.Items[0].ExecutionId);
    }

    /// <summary>HTTP Cancel を work item に積むとき、受け付けた Actor と相関 ID を work item の列に写す。</summary>
    [Fact]
    public async Task CancelAsync_WithWorkQueue_CopiesAuditOriginToWorkItem()
    {
        // Arrange
        var executionId = Guid.Parse("33333333-3333-3333-3333-333333333333");
        var workQueue = new CapturingWorkQueue();
        var display = new FakeDisplayIdService { ResolveResultExecution = executionId };
        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = Guid.NewGuid(),
                DefinitionVersionId = Guid.NewGuid(),
                GraphHash = DummyGraphHash,
                Status = ExecutionProjectionStatuses.Running,
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            }
        };
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = new FakeExecutionEngine(),
                DisplayIds = display,
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(Guid.NewGuid()),
                DedupService = new FakeCommandDedupService(null),
                Executions = executionRepo,
                Definitions = StubDefinitionRepositoryFactory.ForDefinition(Guid.NewGuid(), TestTenantIds.T1TenantId, "def"),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                WorkQueue = workQueue,
            });

        // Act
        await sut.CancelAsync(
            executionId.ToString("D"),
            idempotencyKey: null,
            new CommandRequestContext("POST", "/v1/executions/x/cancel"),
            CancellationToken.None);

        // Assert
        var item = Assert.Single(workQueue.Items);
        Assert.Equal(
            FixedAuditContext.DefaultOrigin,
            AuditOrigin.FromPersisted(item.ActorKind, item.ActorId, item.CorrelationId));
    }

    /// <summary>Owned session の獲得・延長・解放が checkpoint store を通る。</summary>
    [Fact]
    public async Task OwnedSession_BeginRenewEnd_UsesCheckpointStoreGenerations()
    {
        // Arrange
        var executionId = Guid.Parse("44444444-4444-4444-4444-444444444444");
        var checkpointStore = new FakeExecutionCheckpointStore { AcquireGenerationToReturn = 7 };
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = new FakeExecutionEngine(),
                DisplayIds = new FakeDisplayIdService(),
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(executionId),
                DedupService = new FakeCommandDedupService(null),
                Executions = new FakeExecutionRepository(),
                Definitions = StubDefinitionRepositoryFactory.ForDefinition(Guid.NewGuid(), TestTenantIds.T1TenantId, "def"),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                CheckpointStore = checkpointStore,
            });

        // Act
        var generation = await sut.BeginOwnedSessionAsync(
            executionId,
            "worker-1",
            TimeSpan.FromMinutes(1),
            CancellationToken.None);
        var renewed = await sut.RenewOwnedSessionLeaseAsync(
            executionId,
            TimeSpan.FromMinutes(1),
            CancellationToken.None);
        await sut.EndOwnedSessionAsync(executionId, CancellationToken.None);

        // Assert
        Assert.Equal(7, generation);
        Assert.True(renewed);
        Assert.Equal(1, checkpointStore.AcquireCalls);
        Assert.Equal(1, checkpointStore.RenewCalls);
        Assert.Equal(1, checkpointStore.ClearOwnershipCalls);
    }

    /// <summary>ローカル所有放棄は Unload を呼び、Unload 失敗でも完了する。</summary>
    [Fact]
    public async Task AbandonLocalOwnedSessionAsync_UnloadFailure_StillCompletes()
    {
        // Arrange
        var executionId = Guid.Parse("55555555-5555-5555-5555-555555555555");
        var ownership = new ExecutionOwnershipTracker();
        ownership.Set(executionId, "worker-1", 1);
        var engine = new FakeExecutionEngine
        {
            UnloadExceptionToThrow = new InvalidOperationException("unload failed")
        };
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = engine,
                DisplayIds = new FakeDisplayIdService(),
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(executionId),
                DedupService = new FakeCommandDedupService(null),
                Executions = new FakeExecutionRepository(),
                Definitions = StubDefinitionRepositoryFactory.ForDefinition(Guid.NewGuid(), TestTenantIds.T1TenantId, "def"),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                OwnershipTracker = ownership,
            });

        // Act
        await sut.AbandonLocalOwnedSessionAsync(executionId);

        // Assert
        Assert.False(ownership.TryGet(executionId, out _, out _));
    }

    /// <summary>所有を持つ Engine のステップは、渡された断面のまま、テナント・世代・連番を付けて保存する。</summary>
    [Fact]
    public async Task PersistCheckpointKeepLoadedAsync_WithOwnership_SavesGivenStep()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new TerminalCheckScenario(sqlite, ExecutionProjectionStatuses.Running, owned: true);
        scenario.Engine.CheckpointToExport = CreateMinimalCheckpoint(scenario.ExecutionId.ToString(), checkpointSeq: 9);

        // Act
        await scenario.Service.PersistCheckpointKeepLoadedAsync(
            CreateMinimalCheckpoint(scenario.ExecutionId.ToString(), checkpointSeq: 5),
            CancellationToken.None);

        // Assert
        var saved = Assert.Single(scenario.Checkpoints.StepSaves);
        Assert.Equal(TestTenantIds.T1TenantId, saved.TenantId);
        Assert.Equal((1L, 5L), (saved.Checkpoint.OwnerGeneration, saved.Checkpoint.CheckpointSeq));
    }

    /// <summary>保存済みの連番と同じか古いステップは、保存先に問い合わせずに成功とみなす。</summary>
    [Fact]
    public async Task PersistCheckpointKeepLoadedAsync_WhenSameStepAlreadySaved_SkipsStore()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new TerminalCheckScenario(sqlite, ExecutionProjectionStatuses.Running, owned: true);
        var step = CreateMinimalCheckpoint(scenario.ExecutionId.ToString(), checkpointSeq: 5);
        await scenario.Service.PersistCheckpointKeepLoadedAsync(step, CancellationToken.None);

        // Act
        await scenario.Service.PersistCheckpointKeepLoadedAsync(step, CancellationToken.None);

        // Assert
        Assert.Single(scenario.Checkpoints.StepSaves);
    }

    /// <summary>終端のステップは、所有を手放さずに、終端の状態と渡された断面を記録する。</summary>
    [Fact]
    public async Task PersistCheckpointKeepLoadedAsync_WhenTerminal_RecordsTerminalAndKeepsOwnership()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new TerminalCheckScenario(sqlite, ExecutionProjectionStatuses.Running, owned: true);

        // Act
        await scenario.Service.PersistCheckpointKeepLoadedAsync(
            CreateMinimalCheckpoint(scenario.ExecutionId.ToString(), (Completed: true, Cancelled: false, Failed: false)),
            CancellationToken.None);

        // Assert
        Assert.Equal(1, scenario.Checkpoints.GenerationUpsertCalls);
        Assert.Equal(0, scenario.Checkpoints.ClearOwnershipCalls);
        Assert.Empty(scenario.Checkpoints.StepSaves);
    }

    /// <summary>所有の登録が無い Engine の終端は書かない。</summary>
    [Fact]
    public async Task PersistCheckpointKeepLoadedAsync_WhenTerminalWithoutOwnership_WritesNothing()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new TerminalCheckScenario(sqlite, ExecutionProjectionStatuses.Running, owned: false);

        // Act
        await scenario.Service.PersistCheckpointKeepLoadedAsync(
            CreateMinimalCheckpoint(scenario.ExecutionId.ToString(), (Completed: true, Cancelled: false, Failed: false)),
            CancellationToken.None);

        // Assert
        Assert.Equal(0, scenario.Checkpoints.GenerationUpsertCalls);
    }

    /// <summary>DB で実行が終端になっていたら、終わった実行を進めないように Engine を降ろす。</summary>
    [Fact]
    public async Task PersistCheckpointKeepLoadedAsync_WhenTerminalRecorded_UnloadsEngine()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new TerminalCheckScenario(sqlite, ExecutionProjectionStatuses.Cancelled, owned: true);
        scenario.Checkpoints.StepSaveResult = false;
        scenario.Engine.SnapshotToReturn = new ExecutionSnapshot
        {
            ExecutionId = "engine",
            WorkflowName = "wf",
            ActiveStates = ["A"],
            IsCompleted = false,
            IsCancelled = false,
            IsFailed = false
        };

        // Act
        await scenario.Service.PersistCheckpointKeepLoadedAsync(
            CreateMinimalCheckpoint(scenario.ExecutionId.ToString()),
            CancellationToken.None);

        // Assert
        Assert.Equal(1, scenario.Engine.AbortCalls);
        Assert.Equal(0, scenario.Checkpoints.GenerationUpsertCalls);
    }

    /// <summary>不正な executionId の KeepLoaded は何もしない。</summary>
    [Fact]
    public async Task PersistCheckpointKeepLoadedAsync_InvalidExecutionId_NoOps()
    {
        // Arrange
        var checkpointStore = new FakeExecutionCheckpointStore();
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = new FakeExecutionEngine { CheckpointToExport = CreateMinimalCheckpoint("x") },
                DisplayIds = new FakeDisplayIdService(),
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(Guid.NewGuid()),
                DedupService = new FakeCommandDedupService(null),
                Executions = new FakeExecutionRepository(),
                Definitions = StubDefinitionRepositoryFactory.ForDefinition(Guid.NewGuid(), TestTenantIds.T1TenantId, "def"),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                CheckpointStore = checkpointStore,
            });

        // Act
        await sut.PersistCheckpointKeepLoadedAsync(CreateMinimalCheckpoint("not-a-guid"), CancellationToken.None);

        // Assert
    }

    /// <summary>キュー投入済み Start を Worker が実行する経路をカバーする。</summary>
    [Fact]
    public async Task ExecuteQueuedStartAsync_WhenExecutionExists_StartsEngineInProcess()
    {
        // Arrange
        var executionId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var engine = new FakeExecutionEngine();
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildQueuedStartService(sqlite, engine, executionId);
        using var inputDoc = JsonDocument.Parse("{}");
        var request = new StartExecutionRequest { DefinitionId = "def-q", Input = inputDoc.RootElement };

        // Act
        await sut.ExecuteQueuedStartAsync(executionId, request, forkBranch: null, CancellationToken.None);

        // Assert
        Assert.True(engine.StartCalled);
        Assert.Null(engine.LastForkBranch);
    }

    /// <summary>受け付けたときの GraphHash とコンパイル結果が違えば（GraphHash が空の実行も同じ）、開始せずに、直らない失敗（復元の失敗）にする。</summary>
    /// <param name="graphHash">実行が持つ GraphHash。</param>
    [Theory]
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("")]
    public async Task ExecuteQueuedStartAsync_WhenGraphHashDiffers_FailsPermanentlyWithoutStarting(string graphHash)
    {
        // Arrange
        var executionId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeef");
        var engine = new FakeExecutionEngine();
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildQueuedStartService(sqlite, engine, executionId, graphHash: graphHash);

        // Act
        var act = () => sut.ExecuteQueuedStartAsync(
            executionId, new StartExecutionRequest { DefinitionId = "def-q" }, forkBranch: null, CancellationToken.None);

        // Assert
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(act);
        Assert.Equal(NodeFailureCodes.ExecutionRestoreFailed, WorkItemFailureClassifier.GetFailureCode(exception));
        Assert.False(engine.StartCalled);
    }

    /// <summary>物理 Join の完了で親が終端（Completed）に進んだとき、親の所有を失っていたら、終端を書く前に例外を投げ、状態も Checkpoint も書かない。</summary>
    [Fact]
    public async Task ResumeNodeAsync_ChildCompleted_WhenOwnershipLost_ThrowsInsideTransactionBeforeCheckpoint()
    {
        // Arrange
        var executionId = Guid.Parse("c3c3c3c3-c3c3-c3c3-c3c3-c3c3c3c3c3c3");
        var coordinator = new FakeForkChildCoordinator
        {
            EvaluateJoinResult = new ForkJoinEvaluation(
                ForkJoinEvaluationKind.Satisfied,
                "Join1",
                CandidateInputs: new Dictionary<string, object?> { ["branchA"] = new { ok = true } })
        };
        var engine = new FakeExecutionEngine
        {
            SnapshotToReturn = new ExecutionSnapshot
            {
                ExecutionId = executionId.ToString(),
                WorkflowName = "def",
                ActiveStates = Array.Empty<string>(),
                IsCompleted = true,
                IsCancelled = false,
                IsFailed = false
            },
            GraphJsonToReturn = """{"nodes":[],"edges":[]}"""
        };
        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = Guid.NewGuid(),
                DefinitionVersionId = Guid.NewGuid(),
                GraphHash = DummyGraphHash,
                Status = ExecutionProjectionStatuses.Running,
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            }
        };
        var ownership = new ExecutionOwnershipTracker();
        ownership.Set(executionId, "worker-1", 3);
        var checkpointStore = new FakeExecutionCheckpointStore { LockOwnershipResult = false };
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = engine,
                DisplayIds = new FakeDisplayIdService { ResolveResultExecution = executionId },
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(Guid.NewGuid()),
                DedupService = new FakeCommandDedupService(null),
                Executions = executionRepo,
                Definitions = StubDefinitionRepositoryFactory.ForDefinition(Guid.NewGuid(), TestTenantIds.T1TenantId, "def"),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                ForkChildCoordinator = coordinator,
                CheckpointStore = checkpointStore,
                OwnershipTracker = ownership,
            });

        // Act
        await Assert.ThrowsAsync<ExecutionOwnershipLostException>(() => sut.ResumeNodeAsync(
            executionId.ToString("D"),
            "fork-1",
            ExecutionWaitEventNames.ChildCompleted,
            idempotencyKey: null,
            new CommandRequestContext("WORKER", "/internal", WorkItemId: Guid.NewGuid()),
            CancellationToken.None));

        // Assert
        // 終端を書くときは、書く前に実行の行と所有の行をこの順でロックして確かめる。
        Assert.Equal(1, checkpointStore.LockOwnershipCalls);
        Assert.Empty(executionRepo.Updates);
        Assert.Equal(0, checkpointStore.GenerationUpsertCalls);
    }

    /// <summary>
    /// Running を書こうとした時点で実行が既に終端なら、どの経路も状態・待機・Checkpoint のどれも書かない。
    /// </summary>
    /// <param name="path">Running を書く経路。</param>
    [Theory]
    [InlineData("resume")]
    [InlineData("join")]
    [InlineData("persist")]
    public async Task RunningPersist_WhenExecutionAlreadyTerminal_WritesNothing(string path)
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new RunningPersistScenario(path);
        scenario.Executions.RejectRunningUpdates = true;

        // Act
        await scenario.RunAsync(sqlite);

        // Assert
        Assert.Empty(scenario.Executions.Updates);
        Assert.Equal(0, scenario.Waits.ReplaceWaitsCalls);
        Assert.Empty(scenario.Waits.DeletedByNodeId);
        Assert.Equal(0, scenario.Checkpoints.GenerationUpsertCalls);
        Assert.Equal(0, scenario.Checkpoints.DeleteCalls);
    }

    /// <summary>再開は適用しただけでは記録されず、待機を閉じたステップの保存と一緒に、発行した実行と Actor を持つ監査イベントが 1 件残る。</summary>
    [Fact]
    public async Task ResumeNodeAsync_WhenClosingStepSaved_RecordsEventPublishedOnce()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new RunningPersistScenario("resume") { PublishingExecutionId = Guid.NewGuid() };
        scenario.StepsAfterResume.Add(scenario.CreateClosedStep(checkpointSeq: 1));
        scenario.StepsAfterResume.Add(scenario.CreateClosedStep(checkpointSeq: 2));

        // Act
        await scenario.RunAsync(sqlite);

        // Assert
        Assert.Equal("node-1", scenario.Engine.ResumeWaitNodeLastNodeId);
        Assert.Equal("Approve", scenario.Engine.ResumeWaitNodeLastEventName);
        Assert.Equal(2, scenario.Checkpoints.StepSaves.Count);
        var appended = Assert.Single(scenario.EventStore.Appended);
        Assert.Equal(EventStoreEventType.EventPublished, appended.Type);
        Assert.Equal(AuditOrigin.System, appended.Origin);
        using var payload = JsonDocument.Parse(appended.Payload!);
        Assert.Equal(TestTenantIds.T1TenantId, payload.RootElement.GetProperty("tenantId").GetGuid());
        Assert.Equal("Approve", payload.RootElement.GetProperty("name").GetString());
        Assert.Equal("node-1", payload.RootElement.GetProperty("nodeId").GetString());
        Assert.Equal(scenario.PublishingExecutionId, payload.RootElement.GetProperty("publishingExecutionId").GetGuid());
    }

    /// <summary>待機を閉じたステップが保存されていなければ、監査イベントを残さない（取り直した work item が、待機から再開し直す）。</summary>
    [Fact]
    public async Task ResumeNodeAsync_WhenClosingStepNotSaved_RecordsNothing()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new RunningPersistScenario("resume");

        // Act
        await scenario.RunAsync(sqlite);

        // Assert
        Assert.NotNull(scenario.Engine.ResumeWaitNodeLastNodeId);
        Assert.Empty(scenario.EventStore.Appended);
    }

    /// <summary>再開から終端まで 1 つのステップで進んだときも、終端の記録と一緒に監査イベントを残す。</summary>
    [Fact]
    public async Task ResumeNodeAsync_WhenClosingStepIsTerminal_RecordsEventPublished()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new RunningPersistScenario("resume");
        scenario.StepsAfterResume.Add(scenario.CreateClosedStep(checkpointSeq: 1, isCompleted: true));

        // Act
        await scenario.RunAsync(sqlite);

        // Assert
        Assert.Equal(ExecutionProjectionStatuses.Completed, Assert.Single(scenario.Executions.TerminalStatuses).Status);
        Assert.Equal(EventStoreEventType.EventPublished, Assert.Single(scenario.EventStore.Appended).Type);
    }

    /// <summary>再開より先に Cancel が待機を閉じていたら、再開は適用されていないので、監査イベントを残さない。</summary>
    [Fact]
    public async Task ResumeNodeAsync_WhenCancelClosedWait_RecordsNothing()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new RunningPersistScenario("resume");
        scenario.StepsAfterResume.Add(scenario.CreateClosedStep(checkpointSeq: 1, fact: "Cancelled"));

        // Act
        await scenario.RunAsync(sqlite);

        // Assert
        Assert.Empty(scenario.EventStore.Appended);
    }

    /// <summary>適用済みの work item を取り直しても、再開をもう一度適用せず、監査イベントも足さず、失敗にもしない。</summary>
    [Fact]
    public async Task ResumeNodeAsync_WhenRetakenAfterApplied_DoesNotApplyAgain()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new RunningPersistScenario("resume");
        scenario.StepsAfterResume.Add(scenario.CreateClosedStep(checkpointSeq: 1));
        await scenario.RunAsync(sqlite);
        var reapplied = false;
        scenario.Engine.OnResumeWaitNode = () => reapplied = true;
        scenario.StepsAfterResume.Clear();

        // Act
        await scenario.RunAsync(sqlite);

        // Assert
        Assert.False(reapplied);
        Assert.Single(scenario.EventStore.Appended);
    }

    /// <summary>所有を持っていなければ、適用しても保存できないので、Engine に適用せずに所有の喪失として返す。</summary>
    [Fact]
    public async Task ResumeNodeAsync_WithoutOwnership_ThrowsWithoutApplying()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new RunningPersistScenario("resume");
        scenario.ReleaseOwnership();

        // Act
        await Assert.ThrowsAsync<ExecutionOwnershipLostException>(() => scenario.RunAsync(sqlite));

        // Assert
        Assert.Null(scenario.Engine.ResumeWaitNodeLastNodeId);
    }

    /// <summary>動いている実行への再開は、適用しただけでは終わらず、待機を閉じたステップを保存してから完了にする。</summary>
    [Fact]
    public async Task TryResumeAsync_WhenClosingStepSaved_CompletesAfterSave()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new RunningPersistScenario("resume");
        var (resumer, service) = scenario.BuildResumer(sqlite);

        // Act
        var resuming = scenario.TryResumeAsync(resumer);
        await WaitUntilAsync(() => scenario.PendingResumeCount == 1);
        var isCompletedBeforeSave = resuming.IsCompleted;
        await service.PersistCheckpointKeepLoadedAsync(scenario.CreateClosedStep(checkpointSeq: 1), CancellationToken.None);

        // Assert
        Assert.False(isCompletedBeforeSave);
        Assert.True(await resuming.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(EventStoreEventType.EventPublished, Assert.Single(scenario.EventStore.Appended).Type);
    }

    /// <summary>適用した後、保存の前に所有を失ったら、work item を終えずに取り直させる。</summary>
    [Fact]
    public async Task TryResumeAsync_WhenOwnershipLostBeforeSave_ReturnsFalse()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new RunningPersistScenario("resume");
        var (resumer, _) = scenario.BuildResumer(sqlite);

        // Act
        var resuming = scenario.TryResumeAsync(resumer);
        await WaitUntilAsync(() => scenario.PendingResumeCount == 1);
        scenario.ReleaseOwnership();

        // Assert
        Assert.False(await resuming.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Empty(scenario.EventStore.Appended);
    }

    /// <summary>保存を待つ間に同じ work item を取り直しても、もう一度は適用せず、同じ保存を待つ。</summary>
    [Fact]
    public async Task TryResumeAsync_WhenRetakenBeforeSave_WaitsForSameSave()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new RunningPersistScenario("resume");
        var (resumer, service) = scenario.BuildResumer(sqlite);
        var first = scenario.TryResumeAsync(resumer);
        await WaitUntilAsync(() => scenario.PendingResumeCount == 1);
        var isReapplied = false;
        scenario.Engine.OnResumeWaitNode = () => isReapplied = true;

        // Act
        var retaken = scenario.TryResumeAsync(resumer);
        var completedFirst = await Task.WhenAny(retaken, Task.Delay(TimeSpan.FromMilliseconds(300)));
        await service.PersistCheckpointKeepLoadedAsync(scenario.CreateClosedStep(checkpointSeq: 1), CancellationToken.None);

        // Assert
        Assert.NotSame(retaken, completedFirst);
        Assert.True(await first.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(await retaken.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(isReapplied);
        Assert.Single(scenario.EventStore.Appended);
    }

    /// <summary>適用済みの work item を取り直したら、Engine に載っていれば終え、降りていれば通常の再開に続きを任せる。</summary>
    /// <param name="isLoaded">実行が Engine に載っているか。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TryResumeAsync_WhenAlreadyApplied_CompletesOnlyIfLoaded(bool isLoaded)
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new RunningPersistScenario("resume");
        scenario.StepsAfterResume.Add(scenario.CreateClosedStep(checkpointSeq: 1));
        await scenario.RunAsync(sqlite);
        var isReapplied = false;
        scenario.Engine.OnResumeWaitNode = () => isReapplied = true;
        if (!isLoaded)
            scenario.Engine.SnapshotToReturn = null;
        var (resumer, _) = scenario.BuildResumer(sqlite);

        // Act
        var isDone = await scenario.TryResumeAsync(resumer).WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(isLoaded, isDone);
        Assert.False(isReapplied);
    }

    /// <summary>Engine では待機が閉じていても、保存済みの記録に待機が残っている間は、再開が失われないように work item を残す。</summary>
    /// <param name="isStored">保存済みの記録に待機が残っているか。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TryResumeAsync_WhenWaitClosedInEngine_CompletesOnlyIfClosureStored(bool isStored)
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new RunningPersistScenario("resume");
        scenario.Engine.GraphJsonToReturn = """{"nodes":[],"edges":[]}""";
        scenario.Waits.ListByExecutionIdResult = isStored
            ? [new ExecutionWaitRow { ExecutionId = scenario.ExecutionId, NodeId = "node-1", AllowedEvents = ["Approve"] }]
            : [];
        var (resumer, _) = scenario.BuildResumer(sqlite);

        // Act
        var isDone = await scenario.TryResumeAsync(resumer).WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(!isStored, isDone);
        Assert.Null(scenario.Engine.ResumeWaitNodeLastNodeId);
    }

    /// <summary>開いている待機が受け付けないイベントは、取り直しても適用できないので、適用せずに終える。</summary>
    [Fact]
    public async Task TryResumeAsync_WhenEventNotAllowed_CompletesWithoutApplying()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new RunningPersistScenario("resume");
        var (resumer, _) = scenario.BuildResumer(sqlite);

        // Act
        var isDone = await scenario.TryResumeAsync(resumer, "Reject").WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.True(isDone);
        Assert.Null(scenario.Engine.ResumeWaitNodeLastNodeId);
        Assert.Equal(0, scenario.PendingResumeCount);
    }

    /// <summary>実行が Engine から降りていたら、適用せずに、通常の再開へ回すために取り直させる。</summary>
    [Fact]
    public async Task TryResumeAsync_WhenNotLoaded_ReturnsFalse()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new RunningPersistScenario("resume");
        scenario.Engine.SnapshotToReturn = null;
        var (resumer, _) = scenario.BuildResumer(sqlite);

        // Act
        var isDone = await scenario.TryResumeAsync(resumer).WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.False(isDone);
        Assert.Null(scenario.Engine.ResumeWaitNodeLastNodeId);
    }

    /// <summary>照合の後に Engine が受け付けなかったら、控えを残さずに取り直させる（残すと、適用していない再開を記録しうる）。</summary>
    [Fact]
    public async Task TryResumeAsync_WhenEngineRejects_RemovesPendingResumeAndReturnsFalse()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new RunningPersistScenario("resume");
        scenario.Engine.ResumeWaitNodeExceptionToThrow = new InvalidOperationException("The wait is closed.");
        var (resumer, _) = scenario.BuildResumer(sqlite);

        // Act
        var isDone = await scenario.TryResumeAsync(resumer).WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.False(isDone);
        Assert.Equal(0, scenario.PendingResumeCount);
    }

    /// <summary>実行がもう終端なら、することは残っていないので、適用せずに終える。</summary>
    [Fact]
    public async Task TryResumeAsync_WhenExecutionTerminal_CompletesWithoutApplying()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new RunningPersistScenario("resume");
        scenario.Executions.ByIdResult!.Status = ExecutionProjectionStatuses.Cancelled;
        var (resumer, _) = scenario.BuildResumer(sqlite);

        // Act
        var isDone = await scenario.TryResumeAsync(resumer).WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.True(isDone);
        Assert.Null(scenario.Engine.ResumeWaitNodeLastNodeId);
    }

    /// <summary>再開の work item を探す対象は、待機を持つ実行だけにする。</summary>
    /// <param name="hasWait">実行が待機を持つか。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FindWithActiveWait_ReturnsOnlyExecutionsWithWait(bool hasWait)
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new RunningPersistScenario("resume");
        if (!hasWait)
            scenario.Engine.GraphJsonToReturn = """{"nodes":[],"edges":[]}""";
        var (resumer, _) = scenario.BuildResumer(sqlite);

        // Act
        var found = resumer.FindWithActiveWait([scenario.ExecutionId]);

        // Assert
        Assert.Equal(hasWait ? [scenario.ExecutionId] : [], found);
    }

    /// <summary>条件が成り立つまで、5 秒を上限に待つ。</summary>
    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
            await Task.Delay(TimeSpan.FromMilliseconds(10), timeout.Token);
    }

    /// <summary>Engine に適用した直後に呼び出し元が取り消されても（ローカルの Cancel の割り込みやドレイン）、待機を閉じたステップの保存が監査イベントを残す。</summary>
    [Fact]
    public async Task ResumeNodeAsync_WhenCancelledAfterEngineResume_StepStillRecordsEventPublished()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        using var cts = new CancellationTokenSource();
        var scenario = new RunningPersistScenario("resume");
        scenario.StepsAfterResume.Add(scenario.CreateClosedStep(checkpointSeq: 1));
        scenario.Engine.OnResumeWaitNode = () => cts.Cancel();

        // Act
        await scenario.RunAsync(sqlite, cts.Token);

        // Assert
        Assert.Equal(EventStoreEventType.EventPublished, Assert.Single(scenario.EventStore.Appended).Type);
    }

    /// <summary>Engine に再開を適用する前に取り消されていたら、今までどおり打ち切り、Engine も監査イベントも変えない（要件2.3）。</summary>
    [Fact]
    public async Task ResumeNodeAsync_WhenCancelledBeforeEngineResume_StopsWithoutResuming()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var scenario = new RunningPersistScenario("resume");

        // Act
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scenario.RunAsync(sqlite, cts.Token));

        // Assert
        Assert.Null(scenario.Engine.ResumeWaitNodeLastNodeId);
        Assert.Empty(scenario.EventStore.Appended);
    }

    /// <summary>
    /// 親を載せ直したときにもう一度出る Fork 展開の待機の保存が、合流の途中で所有を手放していたら、所有なしで続けずに例外にし、Checkpoint を残す。
    /// </summary>
    /// <remarks>実機で、合流した親が Running のまま止まり、Checkpoint も失った場面。</remarks>
    /// <param name="releasedBeforeJoin">手放すのが合流を進める前か、進めた後か。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HandleChildCompletedResume_WhenOwnershipReleasedByForkPersist_ThrowsAndKeepsCheckpoint(bool releasedBeforeJoin)
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new RunningPersistScenario("join");
        if (releasedBeforeJoin)
            scenario.JoinCoordinator.OnEvaluateJoin = scenario.ReleaseOwnership;
        else
            scenario.Engine.OnCompletePhysicalJoin = scenario.ReleaseOwnership;

        // Act
        await Assert.ThrowsAsync<ExecutionOwnershipLostException>(() => scenario.RunAsync(sqlite));

        // Assert
        Assert.Equal(releasedBeforeJoin ? 0 : 1, scenario.Engine.CompletePhysicalJoinCalls);
        Assert.Equal(0, scenario.Checkpoints.DeleteCalls);
    }

    /// <summary>待機の保存が所有を手放した直後に、同じ Worker の別の work item が所有を取り直していたら、その所有と Engine に触らない。</summary>
    [Fact]
    public async Task PersistCheckpointAndUnloadAsync_WhenOwnershipReacquired_KeepsNewSession()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new RunningPersistScenario("persist");
        scenario.Checkpoints.OnClearOwnership = scenario.ReacquireOwnership;

        // Act
        await scenario.RunAsync(sqlite);

        // Assert
        Assert.Equal(RunningPersistScenario.ReacquiredGeneration, scenario.OwnerGeneration);
        Assert.Equal(0, scenario.Engine.UnloadCalls);
    }

    /// <summary>上の確かめが空振りでないこと: 終端でなければ、同じ経路は状態と待機を書き、Checkpoint を保存する。</summary>
    [Fact]
    public async Task PersistCheckpointAndUnloadAsync_WhenExecutionActive_WritesWaitsAndCheckpoint()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new RunningPersistScenario("persist");

        // Act
        await scenario.RunAsync(sqlite);

        // Assert
        Assert.Equal(ExecutionProjectionStatuses.Running, Assert.Single(scenario.Executions.Updates).Status);
        Assert.Equal(1, scenario.Waits.ReplaceWaitsCalls);
        Assert.Equal(1, scenario.Checkpoints.GenerationUpsertCalls);
    }

    /// <summary>投影の更新は、Engine の今のグラフではなく、保存済みの Checkpoint のグラフを書く。状態・待機・Checkpoint・所有は書かず、Engine も降ろさない。</summary>
    [Fact]
    public async Task UpdateProjectionAsync_WhenEngineIsAheadOfCheckpoint_WritesOnlyCheckpointGraph()
    {
        // Arrange
        const string projectedGraph = """{"nodes":[{"nodeId":"before"}],"edges":[]}""";
        using var sqlite = new SqliteTestDatabase();
        var scenario = new RunningPersistScenario("projection");
        await scenario.SeedGraphAndCheckpointAsync(sqlite, projectedGraph, projectedSeq: 5, checkpointSeq: 6);

        // Act
        await scenario.RunAsync(sqlite);

        // Assert
        await using var verify = new CoreDbContext(sqlite.Options);
        var snapshot = await verify.ExecutionGraphSnapshots.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(6, snapshot.ProjectedSeq);
        Assert.DoesNotContain("before", snapshot.GraphJson, StringComparison.Ordinal);
        Assert.DoesNotContain("flow.wait", snapshot.GraphJson, StringComparison.Ordinal);
        Assert.Empty(scenario.Executions.Updates);
        Assert.Equal(0, scenario.Waits.ReplaceWaitsCalls);
        Assert.Equal((0, 0), (scenario.Checkpoints.GenerationUpsertCalls, scenario.Checkpoints.DeleteCalls));
        Assert.Equal(0, scenario.Engine.UnloadCalls);
    }

    /// <summary>合流の失敗は、反映済みのグラフを書き戻さず、まだ反映していない Checkpoint があるときだけ反映してから、Checkpoint を消す。</summary>
    /// <param name="checkpointSeq">Checkpoint の保存の連番（グラフの反映済みの連番は 5）。</param>
    /// <param name="keepsProjectedGraph">グラフが変わらないか。</param>
    [Theory]
    [InlineData(5, true)]
    [InlineData(6, false)]
    public async Task HandleChildCompletedResume_WhenJoinFailed_DoesNotRewindGraph(long checkpointSeq, bool keepsProjectedGraph)
    {
        // Arrange
        const string projectedGraph = """{"nodes":[{"nodeId":"advanced"}],"edges":[]}""";
        using var sqlite = new SqliteTestDatabase();
        var scenario = new RunningPersistScenario("join");
        scenario.JoinCoordinator.EvaluateJoinResult = new ForkJoinEvaluation(
            ForkJoinEvaluationKind.Failed,
            "Join1",
            FailureStatus: ExecutionProjectionStatuses.Failed);
        await scenario.SeedGraphAndCheckpointAsync(sqlite, projectedGraph, projectedSeq: 5, checkpointSeq);

        // Act
        await scenario.RunAsync(sqlite);

        // Assert
        await using var verify = new CoreDbContext(sqlite.Options);
        var snapshot = await verify.ExecutionGraphSnapshots.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(keepsProjectedGraph, snapshot.GraphJson == projectedGraph);
        Assert.Equal(ExecutionProjectionStatuses.Failed, Assert.Single(scenario.Executions.TerminalStatuses).Status);
        Assert.Empty(scenario.Executions.Updates);
        Assert.Equal(1, scenario.Checkpoints.DeleteCalls);
    }

    /// <summary>待機の保存の時点で実行が既に終端なら、動いている Engine は降ろし、Engine も終端なら終端の記録のために残す。</summary>
    /// <param name="engineTerminal">保存の間に Engine が終端になったか。</param>
    /// <param name="expectedUnloads">降ろす回数。</param>
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task PersistCheckpointAndUnloadAsync_WhenExecutionAlreadyTerminal_UnloadsOnlyActiveEngine(
        bool engineTerminal,
        int expectedUnloads)
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new RunningPersistScenario("persist");
        scenario.Executions.RejectRunningUpdates = true;
        if (engineTerminal)
        {
            scenario.Engine.SnapshotReads.Enqueue(scenario.Engine.SnapshotToReturn);
            scenario.Engine.SnapshotToReturn = scenario.CancelledSnapshot;
        }

        // Act
        await scenario.RunAsync(sqlite);

        // Assert
        Assert.Equal(expectedUnloads, scenario.Engine.UnloadCalls);
    }

    /// <summary>待機だけになって降ろす直前に Cancel で Engine が終端になったら、終端を記録してから降ろす。</summary>
    [Fact]
    public async Task AwaitLocalExecutionLoadAsync_WhenCancelledJustBeforeUnload_RecordsTerminalThenUnloads()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new RunningPersistScenario("await");
        scenario.Engine.BeforeTryUnloadParked = () =>
        {
            scenario.Engine.CheckpointToExport = null;
            scenario.Engine.SnapshotToReturn = scenario.CancelledSnapshot;
        };

        // Act
        await scenario.RunAsync(sqlite);

        // Assert
        Assert.Equal(ExecutionProjectionStatuses.Cancelled, Assert.Single(scenario.Executions.TerminalStatuses).Status);
        Assert.Equal(1, scenario.Checkpoints.ClearOwnershipCalls);
        Assert.Null(scenario.Engine.SnapshotToReturn);
    }

    /// <summary>Running を書いた後、Checkpoint を扱う前に Cancel で Engine が終端になっても、所有を持つ実行の Checkpoint を消さない。</summary>
    /// <remarks>Checkpoint のテーブルは所有の情報も持つ。Running のまま消えると、所有を失ったのと見分けられない。</remarks>
    /// <param name="path">Running を書く経路。</param>
    [Theory]
    [InlineData("join")]
    public async Task RunningPersist_WhenEngineCancelledBeforeCheckpointStep_KeepsOwnedCheckpoint(string path)
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new RunningPersistScenario(path);
        scenario.Checkpoints.OnGenerationUpsert = () => scenario.Engine.SnapshotToReturn = scenario.CancelledSnapshot;

        // Act
        await scenario.RunAsync(sqlite);

        // Assert
        Assert.Equal(ExecutionProjectionStatuses.Running, scenario.Executions.Updates[0].Status);
        Assert.Equal(1, scenario.Checkpoints.GenerationUpsertCalls);
        Assert.Equal(0, scenario.Checkpoints.DeleteCalls);
    }

    /// <summary>所有を持つ Worker が、Engine に載っている実行の Running を書く経路を 1 つ動かす。</summary>
    private sealed class RunningPersistScenario
    {
        /// <summary>Approve を待っている待機が 1 つあるグラフ。</summary>
        public const string WaitingGraph = """{"nodes":[{"nodeId":"node-1","nodeName":"flow.wait","nodeType":"Wait","startedAt":"2026-05-26T00:00:00Z","allowedEvents":["Approve"]}]}""";

        private const string GraphWithoutWaits = """{"nodes":[],"edges":[]}""";

        private readonly string _path;
        private readonly Guid _executionId = Guid.NewGuid();
        private readonly ExecutionOwnershipTracker _ownership = new();
        private readonly FakeEventDeliveryDedupRepository _eventDeliveryDedup = new();

        public RunningPersistScenario(string path)
        {
            _path = path;
            _ownership.Set(_executionId, "worker-1", 3);
            Engine = CreateRunningForkParentEngine(_executionId, path is "join" ? GraphWithoutWaits : WaitingGraph);
            Engine.OnResumeWaitNode = () => Engine.GraphJsonToReturn = GraphWithoutWaits;
            Engine.CheckpointToExport = path is "resume" or "join"
                ? null
                : CreateCheckpointWithPendingWait(_executionId.ToString());
            Executions = new FakeExecutionRepository
            {
                ByIdResult = new ExecutionRow
                {
                    ExecutionId = _executionId,
                    TenantId = TestTenantIds.T1TenantId,
                    DefinitionId = Guid.NewGuid(),
                    DefinitionVersionId = Guid.NewGuid(),
                    GraphHash = DummyGraphHash,
                    Status = ExecutionProjectionStatuses.Running,
                    StartedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                }
            };
        }

        /// <summary><see cref="ReacquireOwnership"/> が取り直す世代。</summary>
        public const long ReacquiredGeneration = 4;

        /// <summary>この Worker がいま持つ所有の世代。</summary>
        public long? OwnerGeneration => _ownership.GetGenerationOrNull(_executionId);

        /// <summary>同じ Worker の別の work item が所有を取り直した状態にする。</summary>
        public void ReacquireOwnership() => _ownership.Set(_executionId, "worker-1", ReacquiredGeneration);

        /// <summary>待機を 1 つ持ち、グラフのノード数を指定した断面を作る。</summary>
        public ExecutionRuntimeCheckpoint CreateCheckpoint(string waitNodeId, int nodeCount)
        {
            var baseline = CreateMinimalCheckpoint(_executionId.ToString());
            return new ExecutionRuntimeCheckpoint
            {
                ExecutionId = baseline.ExecutionId,
                CheckpointSeq = baseline.CheckpointSeq,
                DefinitionName = baseline.DefinitionName,
                ActiveStates = baseline.ActiveStates,
                GraphHash = baseline.GraphHash,
                StateOccurrences = baseline.StateOccurrences,
                AppliedPublishClientEventIds = baseline.AppliedPublishClientEventIds,
                AppliedCancelClientEventIds = baseline.AppliedCancelClientEventIds,
                Context = baseline.Context,
                Graph = new CheckpointGraphData
                {
                    Nodes = Enumerable.Range(1, nodeCount)
                        .Select(index => new CheckpointGraphNode
                        {
                            NodeId = $"node-{index}",
                            NodeName = $"State{index}",
                            NodeType = "Wait",
                            StartedAt = DateTime.UtcNow
                        })
                        .ToList(),
                    Edges = []
                },
                Join = baseline.Join,
                PendingWaits = [new CheckpointPendingWait { NodeId = waitNodeId, NodeName = "next", AllowedEvents = ["go"] }]
            };
        }

        /// <summary>反映済みのグラフと、保存済みの Checkpoint（ノードの無いグラフ）を用意する。</summary>
        public async Task SeedGraphAndCheckpointAsync(SqliteTestDatabase sqlite, string graphJson, long projectedSeq, long checkpointSeq)
        {
            await using var db = new CoreDbContext(sqlite.Options);
            db.ExecutionGraphSnapshots.Add(new ExecutionGraphSnapshotRow
            {
                ExecutionId = _executionId,
                GraphJson = graphJson,
                UpdatedAt = DateTime.UtcNow,
                ProjectedSeq = projectedSeq
            });
            await db.SaveChangesAsync();
            Checkpoints.DocumentById = CreateDocument(checkpointSeq, []);
        }

        private ExecutionCheckpointDocument CreateDocument(long checkpointSeq, IReadOnlyList<CheckpointPendingWait> waits) =>
            new()
            {
                ExecutionId = _executionId,
                CheckpointJson = JsonSerializer.Serialize(
                    CreateMinimalCheckpoint(_executionId.ToString(), pendingWaits: waits),
                    new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
                SchemaVersion = ExecutionRuntimeCheckpoint.CurrentSchemaVersion,
                UpdatedAt = DateTime.UtcNow,
                OwnerGeneration = 3,
                CheckpointSeq = checkpointSeq
            };

        /// <summary>再開を適用し、Engine が渡すステップの代わりに <see cref="StepsAfterResume"/> を順に保存する。</summary>
        private async Task ResumeAndSaveStepsAsync(ExecutionService sut, CommandRequestContext context, CancellationToken ct)
        {
            try
            {
                await sut.ResumeNodeAsync("X", "node-1", "Approve", idempotencyKey: null, context, ct);
            }
            finally
            {
                foreach (var step in StepsAfterResume)
                    await sut.PersistCheckpointKeepLoadedAsync(step, CancellationToken.None);
            }
        }

        /// <summary>node-1 の待機を閉じたステップの断面を作る。</summary>
        /// <param name="checkpointSeq">保存の連番。</param>
        /// <param name="fact">待機のノードの Fact。Cancel が閉じたときは Cancelled。</param>
        /// <param name="isCompleted">実行も終端にするか。</param>
        public ExecutionRuntimeCheckpoint CreateClosedStep(long checkpointSeq, string fact = "Completed", bool isCompleted = false)
        {
            var baseline = CreateMinimalCheckpoint(_executionId.ToString());
            return new ExecutionRuntimeCheckpoint
            {
                ExecutionId = baseline.ExecutionId,
                DefinitionName = baseline.DefinitionName,
                CheckpointSeq = checkpointSeq,
                IsCompleted = isCompleted,
                ActiveStates = baseline.ActiveStates,
                GraphHash = baseline.GraphHash,
                StateOccurrences = baseline.StateOccurrences,
                AppliedPublishClientEventIds = baseline.AppliedPublishClientEventIds,
                AppliedCancelClientEventIds = baseline.AppliedCancelClientEventIds,
                Context = baseline.Context,
                Graph = new CheckpointGraphData
                {
                    Nodes =
                    [
                        new CheckpointGraphNode
                        {
                            NodeId = "node-1",
                            NodeName = "flow.wait",
                            NodeType = "Wait",
                            StartedAt = DateTime.UtcNow,
                            CompletedAt = DateTime.UtcNow,
                            Fact = fact
                        }
                    ],
                    Edges = []
                },
                Join = baseline.Join,
                PendingWaits = []
            };
        }

        /// <summary>再開の後に保存するステップ（path が resume のときに使う）。</summary>
        public List<ExecutionRuntimeCheckpoint> StepsAfterResume { get; } = [];

        /// <summary>処理している work item の ID。変えなければ、もう一度流すと取り直しになる。</summary>
        public Guid WorkItemId { get; } = Guid.NewGuid();

        /// <summary><c>event.publish</c> で発行した実行。無ければ null。</summary>
        public Guid? PublishingExecutionId { get; set; }

        /// <summary>この Worker が所有を手放した状態にする。</summary>
        public void ReleaseOwnership() => _ownership.Clear(_executionId);

        /// <summary>合流の条件を満たしたと返すフェイクの協調（path が join のときに使う）。</summary>
        public FakeForkChildCoordinator JoinCoordinator { get; } = CreateJoinSatisfiedCoordinator();

        public FakeExecutionEngine Engine { get; }

        public FakeExecutionRepository Executions { get; }

        public FakeExecutionCheckpointStore Checkpoints { get; } = new();

        public FakeExecutionWaitRepository Waits { get; } = new();

        public FakeEventStoreRepository EventStore { get; } = new();

        /// <summary>Cancel を適用した後の Engine の断面。</summary>
        public ExecutionSnapshot CancelledSnapshot => new()
        {
            ExecutionId = _executionId.ToString(),
            WorkflowName = "def",
            ActiveStates = Array.Empty<string>(),
            IsCompleted = false,
            IsCancelled = true,
            IsFailed = false
        };

        /// <summary>動いている実行への再開の入口と、ステップを保存する側を組み立てる。</summary>
        public (ILoadedExecutionResumer Resumer, ExecutionService Service) BuildResumer(SqliteTestDatabase sqlite)
        {
            ILoadedExecutionResumer? resumer = null;
            var service = BuildService(sqlite, built => resumer = built);
            return (resumer!, service);
        }

        /// <summary>いまの work item で、動いている実行の node-1 を再開する。</summary>
        public Task<bool> TryResumeAsync(ILoadedExecutionResumer resumer, string eventName = "Approve") =>
            resumer.TryResumeAsync(_executionId, "node-1", eventName, WorkerContext, CancellationToken.None);

        /// <summary>保存を待っている再開の控えの数。</summary>
        public int PendingResumeCount => _ownership.GetPendingResumes(_executionId).Count;

        /// <summary>再開する実行。</summary>
        public Guid ExecutionId => _executionId;

        private CommandRequestContext WorkerContext => new(
            "WORKER",
            "/internal",
            AuditOrigin: AuditOrigin.System,
            PublishingExecutionId: PublishingExecutionId,
            WorkItemId: WorkItemId);

        private ExecutionService BuildService(SqliteTestDatabase sqlite, Action<ILoadedExecutionResumer>? onResumerBuilt = null) =>
            BuildExecutionService(
                sqlite,
                new ExecutionServiceTestDeps
                {
                    Engine = Engine,
                    DisplayIds = new FakeDisplayIdService { ResolveResultExecution = _executionId },
                    Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                    IdGenerator = new FixedIdGenerator(Guid.NewGuid()),
                    DedupService = new FakeCommandDedupService(null),
                    Executions = Executions,
                    Definitions = StubDefinitionRepositoryFactory.ForDefinition(Guid.NewGuid(), TestTenantIds.T1TenantId, "def"),
                    Dedup = new FakeCommandDedupRepository(),
                    EventStore = EventStore,
                    EventDeliveryDedup = _eventDeliveryDedup,
                    ForkChildCoordinator = _path == "join" ? JoinCoordinator : null,
                    WaitRepo = Waits,
                    CheckpointStore = Checkpoints,
                    OwnershipTracker = _ownership,
                    OnResumerBuilt = onResumerBuilt,
                });

        public async Task RunAsync(SqliteTestDatabase sqlite, CancellationToken ct = default)
        {
            var sut = BuildService(sqlite);
            var context = WorkerContext;

            await (_path switch
            {
                "resume" => ResumeAndSaveStepsAsync(sut, context, ct),
                "join" => ResumeChildCompletedAsync(sut, _executionId),
                "persist" => sut.PersistCheckpointAndUnloadAsync(_executionId, "node-1", CancellationToken.None),
                "await" => sut.AwaitLocalExecutionLoadAsync(_executionId, Timeout.InfiniteTimeSpan, CancellationToken.None),
                "projection" => sut.UpdateProjectionAsync(_executionId, CancellationToken.None),
                _ => throw new InvalidOperationException($"Unknown path: {_path}")
            });
        }
    }

    /// <summary>Fork の枝の Queued Start では、親の開始 input を枝の開始指定として Engine へ渡す。</summary>
    [Fact]
    public async Task ExecuteQueuedStartAsync_WithForkBranch_PassesWorkflowInputToEngine()
    {
        // Arrange
        var executionId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeef");
        var engine = new FakeExecutionEngine();
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildQueuedStartService(sqlite, engine, executionId);
        using var inputDoc = JsonDocument.Parse("""{"url":"https://pay.example"}""");
        using var workflowInputDoc = JsonDocument.Parse("""{"orderId":"o-1"}""");
        var request = new StartExecutionRequest { DefinitionId = "def-q", Input = inputDoc.RootElement, InitialState = "A" };

        // Act
        await sut.ExecuteQueuedStartAsync(
            executionId,
            request,
            new ForkBranchStartPayload(workflowInputDoc.RootElement, null, null, null),
            CancellationToken.None);

        // Assert
        Assert.NotNull(engine.LastForkBranch);
        var workflowInput = Assert.IsType<JsonElement>(engine.LastForkBranch.WorkflowInput);
        Assert.Equal("o-1", workflowInput.GetProperty("orderId").GetString());
    }

    /// <summary>Fork の枝の Queued Start では、payload の親の vars / states と論理実行 ID を Engine へ渡す。</summary>
    [Fact]
    public async Task ExecuteQueuedStartAsync_WithForkBranch_PassesParentContextToEngine()
    {
        // Arrange
        var executionId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeef0");
        var engine = new FakeExecutionEngine();
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildQueuedStartService(sqlite, engine, executionId);
        using var inputDoc = JsonDocument.Parse("{}");
        using var varsDoc = JsonDocument.Parse("""{"order":{"status":"new"}}""");
        using var statesDoc = JsonDocument.Parse("""{"Receive":{"output":"r-1"}}""");
        var request = new StartExecutionRequest { DefinitionId = "def-q", Input = inputDoc.RootElement, InitialState = "A" };

        // Act
        await sut.ExecuteQueuedStartAsync(
            executionId,
            request,
            new ForkBranchStartPayload(null, varsDoc.RootElement, statesDoc.RootElement, "root-1"),
            CancellationToken.None);

        // Assert
        Assert.NotNull(engine.LastForkBranch);
        var parent = engine.LastForkBranch.ParentContext;
        Assert.Equal("root-1", parent.LogicalExecutionId);
        Assert.Equal("new", Assert.IsType<JsonElement>(parent.Vars).GetProperty("order").GetProperty("status").GetString());
        Assert.Equal("r-1", Assert.IsType<JsonElement>(parent.States).GetProperty("Receive").GetProperty("output").GetString());
    }

    /// <summary>論理実行 ID の無い payload（引き継ぎを運ぶ前に enqueue したもの）では、子実行自身の ID を論理実行 ID にする。</summary>
    [Fact]
    public async Task ExecuteQueuedStartAsync_WithForkBranchWithoutLogicalId_UsesOwnExecutionId()
    {
        // Arrange
        var executionId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeef1");
        var engine = new FakeExecutionEngine();
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildQueuedStartService(sqlite, engine, executionId);
        using var inputDoc = JsonDocument.Parse("{}");
        var request = new StartExecutionRequest { DefinitionId = "def-q", Input = inputDoc.RootElement, InitialState = "A" };

        // Act
        await sut.ExecuteQueuedStartAsync(
            executionId,
            request,
            new ForkBranchStartPayload(null, null, null, null),
            CancellationToken.None);

        // Assert
        Assert.NotNull(engine.LastForkBranch);
        Assert.Equal(executionId.ToString(), engine.LastForkBranch.ParentContext.LogicalExecutionId);
    }

    /// <summary>受理済みの実行行と定義版を持つ、Queued Start 用の ExecutionService を作る。</summary>
    /// <param name="sqlite">テスト用 DB。</param>
    /// <param name="engine">記録用 Engine。</param>
    /// <param name="executionId">受理済み実行 ID。</param>
    private static ExecutionService BuildQueuedStartService(
        SqliteTestDatabase sqlite,
        FakeExecutionEngine engine,
        Guid executionId,
        FakeExecutionRepository? executionRepo = null,
        FakeExecutionCheckpointStore? checkpointStore = null,
        ExecutionOwnershipTracker? ownership = null,
        string? graphHash = null)
    {
        var defUuid = Guid.Parse("88888888-8888-8888-8888-888888888888");
        var versionId = Guid.Parse("99999999-9999-9999-9999-999999999999");
        var now = DateTime.UtcNow;
        var version = new DefinitionVersionRow
        {
            DefinitionVersionId = versionId,
            DefinitionId = defUuid,
            Version = 1,
            SourceYaml = "yaml",
            CompiledJson = "{}",
            CreatedAt = now
        };
        var definitionsRepo = new StubDefinitionRepository
        {
            LatestDetail = new DefinitionDetail
            {
                Definition = new DefinitionRow
                {
                    DefinitionId = defUuid,
                    TenantId = TestTenantIds.T1TenantId,
                    ProjectId = Guid.NewGuid(),
                    Slug = "def",
                    Name = "def",
                    LatestVersion = 1,
                    CreatedAt = now,
                    UpdatedAt = now
                },
                Version = version
            },
            VersionById = version,
            VersionByNumber = version
        };
        executionRepo ??= new FakeExecutionRepository();
        executionRepo.ByIdResult = new ExecutionRow
        {
            ExecutionId = executionId,
            TenantId = TestTenantIds.T1TenantId,
            DefinitionId = defUuid,
            DefinitionVersionId = versionId,
            GraphHash = graphHash ?? DummyGraphHash,
            Status = ExecutionProjectionStatuses.Running,
            StartedAt = now,
            UpdatedAt = now
        };

        return BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = engine,
                DisplayIds = new FakeDisplayIdService { AllocateResultWorkflow = "WF-QS", GetDisplayIdResult = "def-disp" },
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(executionId),
                DedupService = new FakeCommandDedupService(null),
                Executions = executionRepo,
                Definitions = definitionsRepo,
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                CheckpointStore = checkpointStore,
                OwnershipTracker = ownership,
            });
    }

    /// <summary>cancelRequested の Queued Start は engine.Start しない。</summary>
    [Fact]
    public async Task ExecuteQueuedStartAsync_WhenCancelRequested_DoesNotStartEngine()
    {
        // Arrange
        var defUuid = Guid.Parse("12121212-1212-1212-1212-121212121212");
        var versionId = Guid.Parse("13131313-1313-1313-1313-131313131313");
        var executionId = Guid.Parse("14141414-1414-1414-1414-141414141414");
        var now = DateTime.UtcNow;
        var engine = new FakeExecutionEngine();
        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = defUuid,
                DefinitionVersionId = versionId,
                GraphHash = DummyGraphHash,
                Status = ExecutionProjectionStatuses.Running,
                StartedAt = now,
                UpdatedAt = now,
                CancelRequested = true
            }
        };

        using var sqlite = new SqliteTestDatabase();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = engine,
                DisplayIds = new FakeDisplayIdService { AllocateResultWorkflow = "WF-QS-C", GetDisplayIdResult = "def-disp" },
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(executionId),
                DedupService = new FakeCommandDedupService(null),
                Executions = executionRepo,
                Definitions = StubDefinitionRepositoryFactory.ForDefinition(defUuid, TestTenantIds.T1TenantId, "def"),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
            });

        using var inputDoc = JsonDocument.Parse("{}");
        var request = new StartExecutionRequest { DefinitionId = "def-q", Input = inputDoc.RootElement };

        // Act
        await sut.ExecuteQueuedStartAsync(executionId, request, forkBranch: null, CancellationToken.None);

        // Assert
        Assert.False(engine.StartCalled);
    }

    /// <summary>最初の待機より前で途中になったノードを持つ実行グラフ（Start は完了、Task は未完了）。</summary>
    private const string StoppedInActionGraphJson =
        """{"nodes":[{"nodeId":"n1","nodeName":"flow.start","nodeType":"Start","startedAt":"2026-12-09T00:00:00Z","completedAt":"2026-12-09T00:00:01Z","fact":"Completed"},{"nodeId":"n2","nodeName":"flow.work","nodeType":"Task","startedAt":"2026-12-09T00:00:01Z","completedAt":null,"fact":null}],"edges":[]}""";

    /// <summary>開始前の実行の Cancel を通すための <see cref="ExecutionService"/> と記録用の偽物。</summary>
    private sealed record UnstartedCancelScenario(
        ExecutionService Sut,
        FakeExecutionEngine Engine,
        FakeExecutionRepository Executions,
        FakeEventStoreRepository EventStore,
        FakeExecutionCheckpointStore Checkpoints,
        CapturingWorkQueue WorkQueue,
        Guid ExecutionId);

    /// <summary>
    /// Engine に載っておらず、checkpoint が seed の <c>{}</c> だけの Running の実行（開始前の実行）を Cancel する場面を組み立てる。
    /// </summary>
    /// <param name="sqlite">テスト用 DB。</param>
    /// <param name="coordinator">Fork の調整役。分岐の子でない構成なら null。</param>
    /// <remarks>Worker の Cancel は所有を必須にするので、この Worker が実行の所有を持つ。</remarks>
    private static UnstartedCancelScenario BuildUnstartedCancelScenario(
        SqliteTestDatabase sqlite,
        FakeForkChildCoordinator? coordinator)
    {
        var executionId = Guid.NewGuid();
        var ownership = OwnedBy(executionId);

        var defId = Guid.NewGuid();
        var definitionDetail = StubDefinitionRepositoryFactory
            .ForDefinition(defId, TestTenantIds.T1TenantId, "def")
            .LatestDetail!;
        var definitions = new StubDefinitionRepository
        {
            LatestDetail = definitionDetail,
            VersionById = definitionDetail.Version
        };
        var eventStore = new FakeEventStoreRepository();
        var workQueue = new CapturingWorkQueue
        {
            Items =
            {
                new ExecutionWorkItemRow
                {
                    WorkItemId = Guid.NewGuid(),
                    ExecutionId = executionId,
                    Kind = ExecutionWorkItemKinds.Start,
                    Payload = "{}",
                    AvailableAt = DateTime.UtcNow,
                    Attempts = 0,
                    CreatedAt = DateTime.UtcNow
                }
            }
        };

        var engine = new FakeExecutionEngine();
        var display = new FakeDisplayIdService { ResolveResultExecution = executionId };
        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = defId,
                DefinitionVersionId = definitionDetail.Version.DefinitionVersionId,
                GraphHash = DummyGraphHash,
                Status = "Running",
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                CancelRequested = false,
            },
            SnapshotByExecutionId = new ExecutionGraphSnapshotRow
            {
                ExecutionId = executionId,
                GraphJson = """{"nodes":[],"edges":[]}""",
                UpdatedAt = DateTime.UtcNow
            }
        };

        var checkpointStore = new FakeExecutionCheckpointStore
        {
            DocumentById = new ExecutionCheckpointDocument
            {
                ExecutionId = executionId,
                CheckpointJson = "{}",
                SchemaVersion = 1,
                UpdatedAt = DateTime.UtcNow
            }
        };
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = engine,
                DisplayIds = display,
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(Guid.NewGuid()),
                DedupService = new FakeCommandDedupService(null),
                Executions = executionRepo,
                Definitions = definitions,
                Dedup = new FakeCommandDedupRepository(),
                EventStore = eventStore,
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                WorkQueue = workQueue,
                CheckpointStore = checkpointStore,
                ForkChildCoordinator = coordinator,
                OwnershipTracker = ownership,
            });

        return new UnstartedCancelScenario(
            sut,
            engine,
            executionRepo,
            eventStore,
            checkpointStore,
            workQueue,
            executionId);
    }

    /// <summary>開始前の実行を Worker の文脈で Cancel する。</summary>
    /// <param name="scenario">対象の場面。</param>
    private static Task CancelUnstartedAsWorkerAsync(UnstartedCancelScenario scenario) =>
        scenario.Sut.CancelAsync(
            idOrUuid: "X",
            idempotencyKey: null,
            new CommandRequestContext("WORKER", "/internal/execution-work-items", WorkItemId: Guid.NewGuid()),
            CancellationToken.None);

    /// <summary>止まった実行を取り直す場面の <see cref="ExecutionService"/> と記録用の偽物。</summary>
    private sealed record StoppedExecutionScenario(
        ExecutionService Sut,
        FakeExecutionEngine Engine,
        FakeExecutionRepository Executions,
        FakeExecutionCheckpointStore Checkpoints,
        FakeForkChildCoordinator Coordinator,
        Guid ExecutionId,
        StartExecutionRequest Request)
    {
        /// <summary>開始の work item を Worker として適用する。</summary>
        public Task StartAsync() =>
            Sut.ExecuteQueuedStartAsync(ExecutionId, Request, forkBranch: null, CancellationToken.None);
    }

    /// <summary>Running の実行と指定の実行グラフで、開始の work item を取り直す場面を組み立てる。</summary>
    /// <param name="sqlite">テスト用 DB。</param>
    /// <param name="graphJson">保存済みの実行グラフ JSON。</param>
    /// <param name="engine">Engine（同じプロセスに載っている場面では snapshot を返すもの）。</param>
    /// <param name="checkpoint">保存済みの runtime checkpoint。無ければ null。</param>
    /// <param name="isOwned">この Worker が実行の所有を持つか。</param>
    /// <param name="cancelRequested">Cancel を受け付け済みか。</param>
    private static StoppedExecutionScenario BuildStoppedExecution(
        SqliteTestDatabase sqlite,
        string graphJson,
        FakeExecutionEngine? engine = null,
        ExecutionCheckpointDocument? checkpoint = null,
        bool isOwned = true,
        bool cancelRequested = false)
    {
        var defUuid = Guid.Parse("16161616-1616-1616-1616-161616161616");
        var executionId = Guid.Parse("18181818-1818-1818-1818-181818181818");
        var ownership = new ExecutionOwnershipTracker();
        if (isOwned)
            ownership.Set(executionId, "worker-1", 1);

        var now = DateTime.UtcNow;
        var definition = StubDefinitionRepositoryFactory.ForDefinition(defUuid, TestTenantIds.T1TenantId, "def").LatestDetail!;
        var fakeEngine = engine ?? new FakeExecutionEngine();
        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = defUuid,
                DefinitionVersionId = definition.Version.DefinitionVersionId,
                GraphHash = DummyGraphHash,
                Status = ExecutionProjectionStatuses.Running,
                StartedAt = now,
                UpdatedAt = now,
                CancelRequested = cancelRequested
            },
            SnapshotByExecutionId = new ExecutionGraphSnapshotRow
            {
                ExecutionId = executionId,
                GraphJson = graphJson,
                UpdatedAt = now
            }
        };
        var checkpointStore = new FakeExecutionCheckpointStore { DocumentById = checkpoint };
        var coordinator = new FakeForkChildCoordinator();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = fakeEngine,
                DisplayIds = new FakeDisplayIdService { AllocateResultWorkflow = "WF-QS-G", GetDisplayIdResult = "def-disp" },
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(executionId),
                DedupService = new FakeCommandDedupService(null),
                Executions = executionRepo,
                Definitions = new StubDefinitionRepository { LatestDetail = definition, VersionById = definition.Version },
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                CheckpointStore = checkpointStore,
                ForkChildCoordinator = coordinator,
                OwnershipTracker = ownership,
            });

        using var inputDoc = JsonDocument.Parse("{}");
        var request = new StartExecutionRequest { DefinitionId = "def-q", Input = inputDoc.RootElement.Clone() };
        return new StoppedExecutionScenario(sut, fakeEngine, executionRepo, checkpointStore, coordinator, executionId, request);
    }

    /// <summary>正当な runtime checkpoint がある Cancel は未 Start に落とさず hydrate する。</summary>
    [Fact]
    public async Task CancelAsync_WhenRuntimeCheckpointValid_HydratesAndCancels()
    {
        // Arrange
        var executionId = Guid.Parse("15151515-1515-1515-1515-151515151515");
        var defId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var checkpoint = CreateMinimalCheckpoint(executionId.ToString("D"));
        var checkpointJson = System.Text.Json.JsonSerializer.Serialize(
            checkpoint,
            new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase });
        var engine = new FakeExecutionEngine
        {
            SnapshotToReturn = null,
            GraphJsonToReturn = """{"nodes":[]}"""
        };
        var display = new FakeDisplayIdService { ResolveResultExecution = executionId };
        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = defId,
                DefinitionVersionId = versionId,
                GraphHash = DummyGraphHash,
                Status = ExecutionProjectionStatuses.Running,
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                CancelRequested = false
            }
        };
        var checkpointStore = new FakeExecutionCheckpointStore
        {
            DocumentById = new ExecutionCheckpointDocument
            {
                ExecutionId = executionId,
                CheckpointJson = checkpointJson,
                CheckpointSeq = 1,
                SchemaVersion = ExecutionRuntimeCheckpoint.CurrentSchemaVersion,
                UpdatedAt = DateTime.UtcNow
            }
        };

        using var sqlite = new SqliteTestDatabase();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = engine,
                DisplayIds = display,
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(Guid.NewGuid()),
                DedupService = new FakeCommandDedupService(null),
                Executions = executionRepo,
                Definitions = new StubDefinitionRepository
                {
                    LatestDetail = new DefinitionDetail
                    {
                        Definition = new DefinitionRow
                        {
                            DefinitionId = defId,
                            TenantId = TestTenantIds.T1TenantId,
                            ProjectId = Guid.NewGuid(),
                            Slug = "def",
                            Name = "def",
                            LatestVersion = 1,
                            CreatedAt = DateTime.UtcNow,
                            UpdatedAt = DateTime.UtcNow
                        },
                        Version = new DefinitionVersionRow
                        {
                            DefinitionVersionId = versionId,
                            DefinitionId = defId,
                            Version = 1,
                            SourceYaml = "yaml",
                            CompiledJson = "{}",
                            CreatedAt = DateTime.UtcNow
                        }
                    },
                    VersionById = new DefinitionVersionRow
                    {
                        DefinitionVersionId = versionId,
                        DefinitionId = defId,
                        Version = 1,
                        SourceYaml = "yaml",
                        CompiledJson = "{}",
                        CreatedAt = DateTime.UtcNow
                    }
                },
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                CheckpointStore = checkpointStore,
                OwnershipTracker = OwnedBy(executionId),
            });

        // Act
        await sut.CancelAsync(
            idOrUuid: "X",
            idempotencyKey: null,
            new CommandRequestContext("WORKER", "/internal/execution-work-items", WorkItemId: Guid.NewGuid()),
            CancellationToken.None);

        // Assert
        Assert.Equal(["Restore", "Cancel", "Run"], engine.RuntimeCallOrder);
        Assert.NotNull(engine.CancelAsyncLastClientEventId);
    }

    /// <summary>終端投影の Recover は Engine を触らず早期 return する。</summary>
    [Fact]
    public async Task RecoverExecutionAsync_WhenTerminal_ReturnsWithoutEngineLoad()
    {
        // Arrange
        var executionId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        var engine = new FakeExecutionEngine();
        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = Guid.NewGuid(),
                DefinitionVersionId = Guid.NewGuid(),
                GraphHash = DummyGraphHash,
                Status = ExecutionProjectionStatuses.Completed,
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            }
        };
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = engine,
                DisplayIds = new FakeDisplayIdService(),
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(executionId),
                DedupService = new FakeCommandDedupService(null),
                Executions = executionRepo,
                Definitions = StubDefinitionRepositoryFactory.ForDefinition(Guid.NewGuid(), TestTenantIds.T1TenantId, "def"),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
            });

        // Act
        await sut.RecoverExecutionAsync(
            executionId,
            new CommandRequestContext("WORKER", "/internal/execution-work-items", WorkItemId: Guid.NewGuid()),
            CancellationToken.None);

        // Assert
        Assert.Equal(0, engine.RestoreCalls);
        Assert.Equal(0, engine.UnloadCalls);
    }

    /// <summary>止まった実行の保存済みの Checkpoint を作る。Task のノードが途中で残っている。</summary>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="restoreCount">保存済みの復元の連続回数。</param>
    /// <param name="checkpointJson">中身を差し替えるときの JSON。</param>
    /// <param name="schemaVersion">形式の版。省略時は現行。</param>
    private static ExecutionCheckpointDocument StoppedInActionCheckpoint(
        Guid executionId,
        int restoreCount = 0,
        string? checkpointJson = null,
        int schemaVersion = ExecutionRuntimeCheckpoint.CurrentSchemaVersion) =>
        new()
        {
            ExecutionId = executionId,
            CheckpointJson = checkpointJson ?? JsonSerializer.Serialize(
                CreateDispatchedCheckpoint(executionId.ToString("D")),
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
            CheckpointSeq = 2,
            SchemaVersion = schemaVersion,
            UpdatedAt = DateTime.UtcNow,
            OwnerGeneration = 1,
            RestoreCount = restoreCount
        };

    internal static ExecutionRuntimeCheckpoint CreateDispatchedCheckpoint(string executionId, bool isCompleted = false)
    {
        var baseline = CreateMinimalCheckpoint(executionId);
        return new ExecutionRuntimeCheckpoint
        {
            ExecutionId = baseline.ExecutionId,
            CheckpointSeq = 2,
            DefinitionName = baseline.DefinitionName,
            ActiveStates = baseline.ActiveStates,
            GraphHash = baseline.GraphHash,
            StateOccurrences = baseline.StateOccurrences,
            AppliedPublishClientEventIds = baseline.AppliedPublishClientEventIds,
            AppliedCancelClientEventIds = baseline.AppliedCancelClientEventIds,
            Context = baseline.Context,
            Graph = new CheckpointGraphData
            {
                Nodes =
                [
                    new CheckpointGraphNode
                    {
                        NodeId = "saved-1",
                        NodeName = "flow.work",
                        NodeType = "Task",
                        StartedAt = DateTime.UtcNow,
                        CompletedAt = isCompleted ? DateTime.UtcNow : null
                    }
                ],
                Edges = []
            },
            Join = baseline.Join,
            PendingWaits = []
        };
    }

    private static readonly Guid StoppedExecutionId = Guid.Parse("18181818-1818-1818-1818-181818181818");

    /// <summary>保存済みのステップがある開始の work item は、最初からやり直さずに復元して続ける。実行の状態は書かない（ステップの保存が書く）。</summary>
    [Fact]
    public async Task ExecuteQueuedStartAsync_WhenStepSaved_RestoresInsteadOfStarting()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = BuildStoppedExecution(
            sqlite,
            StoppedInActionGraphJson,
            checkpoint: StoppedInActionCheckpoint(StoppedExecutionId));

        // Act
        await scenario.StartAsync();

        // Assert
        Assert.False(scenario.Engine.StartCalled);
        Assert.Equal(["Restore", "Run"], scenario.Engine.RuntimeCallOrder);
        Assert.Equal(1, scenario.Checkpoints.CountRestoreCalls);
        Assert.Empty(scenario.Executions.Updates);
    }

    /// <summary>保存済みのステップが無ければ、投影のグラフにノードがあっても、開始の入力から始める（投影では判断しない）。</summary>
    [Fact]
    public async Task ExecuteQueuedStartAsync_WhenNoStepSaved_StartsRegardlessOfGraph()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = BuildStoppedExecution(
            sqlite,
            StoppedInActionGraphJson,
            checkpoint: new ExecutionCheckpointDocument
            {
                ExecutionId = StoppedExecutionId,
                CheckpointJson = "{}",
                SchemaVersion = 1,
                UpdatedAt = DateTime.UtcNow
            });

        // Act
        await scenario.StartAsync();

        // Assert
        Assert.True(scenario.Engine.StartCalled);
        Assert.Equal(0, scenario.Engine.RestoreCalls);
        Assert.Empty(scenario.Executions.Updates);
    }

    /// <summary>同じプロセスの Engine に載っている実行は、もう一度始めない。</summary>
    [Fact]
    public async Task ExecuteQueuedStartAsync_WhenEngineAlreadyLoaded_DoesNothing()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var engine = CreateRunningForkParentEngine(StoppedExecutionId, """{"nodes":[],"edges":[]}""");
        var scenario = BuildStoppedExecution(sqlite, StoppedInActionGraphJson, engine);

        // Act
        await scenario.StartAsync();

        // Assert
        Assert.False(scenario.Engine.StartCalled);
        Assert.Equal(0, scenario.Engine.RestoreCalls);
    }

    /// <summary>読めない Checkpoint は恒久の失敗、形式の版が新しい Checkpoint は別の例外にし、どちらも最初からやり直さず、復元の回数にも数えない。</summary>
    /// <param name="isNewer">形式の版が新しいなら true。壊れているなら false。</param>
    /// <param name="expected">投げる例外の型。</param>
    [Theory]
    [InlineData(false, typeof(CheckpointInvalidException))]
    [InlineData(true, typeof(CheckpointVersionNewerException))]
    public async Task ExecuteQueuedStartAsync_WhenCheckpointCannotBeRead_ThrowsWithoutStarting(bool isNewer, Type expected)
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var checkpoint = isNewer
            ? StoppedInActionCheckpoint(StoppedExecutionId, schemaVersion: ExecutionRuntimeCheckpoint.CurrentSchemaVersion + 1)
            : StoppedInActionCheckpoint(StoppedExecutionId, checkpointJson: "{broken");
        var scenario = BuildStoppedExecution(sqlite, StoppedInActionGraphJson, checkpoint: checkpoint);

        // Act
        await Assert.ThrowsAsync(expected, scenario.StartAsync);

        // Assert
        Assert.False(scenario.Engine.StartCalled);
        Assert.Equal(0, scenario.Engine.RestoreCalls);
        Assert.Equal(0, scenario.Checkpoints.CountRestoreCalls);
    }

    /// <summary>進まない復元は上限の回数まで載せ、達していれば載せずに例外にする。</summary>
    /// <param name="restoreCount">保存済みの連続回数（上限は 3）。</param>
    /// <param name="expectedRestores">Engine に載せる回数。</param>
    [Theory]
    [InlineData(MaxConsecutiveRestores - 1, 1)]
    [InlineData(MaxConsecutiveRestores, 0)]
    public async Task ExecuteQueuedStartAsync_StopsRestoringAtLimit(int restoreCount, int expectedRestores)
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = BuildStoppedExecution(
            sqlite,
            StoppedInActionGraphJson,
            checkpoint: StoppedInActionCheckpoint(StoppedExecutionId, restoreCount));

        // Act
        var exception = await Record.ExceptionAsync(scenario.StartAsync);

        // Assert
        Assert.Equal(expectedRestores == 0, exception is ExecutionRestoreLimitExceededException);
        Assert.Equal(expectedRestores, scenario.Engine.RestoreCalls);
    }

    /// <summary>発行済みの Action が無い断面（待機か合流待ちだけ）は、上限に達していても数えずに載せ、進んだら回数を 0 に戻せるようにする。</summary>
    /// <param name="waitsForJoin">合流待ちだけの断面なら true。待機の断面なら false。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteQueuedStartAsync_WhenParkedAtRestoreLimit_RestoresWithoutCounting(bool waitsForJoin)
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = BuildStoppedExecution(
            sqlite,
            StoppedInActionGraphJson,
            checkpoint: StoppedInActionCheckpoint(
                StoppedExecutionId,
                MaxConsecutiveRestores,
                CreateParkedCheckpointJson(StoppedExecutionId, waitsForJoin)));

        // Act
        await scenario.StartAsync();
        await scenario.Sut.PersistCheckpointKeepLoadedAsync(
            CreateDispatchedCheckpoint(StoppedExecutionId.ToString("D"), isCompleted: true),
            CancellationToken.None);

        // Assert
        Assert.Equal(1, scenario.Engine.RestoreCalls);
        Assert.Equal(0, scenario.Checkpoints.CountRestoreCalls);
        Assert.True(Assert.Single(scenario.Checkpoints.StepSaves).Checkpoint.ResetsRestoreCount);
    }

    private static string CreateParkedCheckpointJson(Guid executionId, bool waitsForJoin)
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var json = JsonSerializer.SerializeToNode(CreateMinimalCheckpoint(executionId.ToString("D")), options)!.AsObject();
        json["phase"] = JsonSerializer.SerializeToNode(ExecutionPhase.Parked, options);
        json["pendingWaits"] = JsonSerializer.SerializeToNode<IReadOnlyList<CheckpointPendingWait>>(
            waitsForJoin ? [] : [new CheckpointPendingWait { NodeId = "wait-1", NodeName = "flow.wait", AllowedEvents = ["go"] }],
            options);
        json["pendingForks"] = JsonSerializer.SerializeToNode<IReadOnlyList<CheckpointPendingFork>>(
            waitsForJoin ? [new CheckpointPendingFork { NodeId = "fork-1", Branches = [] }] : [],
            options);
        return json.ToJsonString();
    }

    /// <summary>復元を数えるときに所有を失っていたら、Engine に載せない。</summary>
    [Fact]
    public async Task ExecuteQueuedStartAsync_WhenOwnershipLostWhileCounting_DoesNotRestore()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = BuildStoppedExecution(
            sqlite,
            StoppedInActionGraphJson,
            checkpoint: StoppedInActionCheckpoint(StoppedExecutionId));
        scenario.Checkpoints.CountRestoreResult = false;

        // Act
        await Assert.ThrowsAsync<ExecutionOwnershipLostException>(scenario.StartAsync);

        // Assert
        Assert.Equal(0, scenario.Engine.RestoreCalls);
    }

    /// <summary>Cancel を受け付け済みなら、上限に達していても、数えずに載せて取り消す。</summary>
    [Fact]
    public async Task RecoverExecutionAsync_WhenCancelRequestedAtRestoreLimit_CancelsWithoutCounting()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = BuildStoppedExecution(
            sqlite,
            StoppedInActionGraphJson,
            checkpoint: StoppedInActionCheckpoint(StoppedExecutionId, MaxConsecutiveRestores),
            cancelRequested: true);

        // Act
        await scenario.Sut.RecoverExecutionAsync(scenario.ExecutionId, WorkerContext(), CancellationToken.None);

        // Assert
        Assert.Equal(["Restore", "Cancel", "Run"], scenario.Engine.RuntimeCallOrder);
        Assert.Equal(0, scenario.Checkpoints.CountRestoreCalls);
    }

    /// <summary>保存済みのステップが無い実行の回復は、何もしない（開始の work item が始める）。</summary>
    [Fact]
    public async Task RecoverExecutionAsync_WhenNoStepSaved_DoesNothing()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = BuildStoppedExecution(sqlite, StoppedInActionGraphJson);

        // Act
        await scenario.Sut.RecoverExecutionAsync(scenario.ExecutionId, WorkerContext(), CancellationToken.None);

        // Assert
        Assert.False(scenario.Engine.StartCalled);
        Assert.Equal(0, scenario.Engine.RestoreCalls);
    }

    /// <summary>復元した後に新しく完了したノードを含む断面を保存するときだけ、復元の連続回数を 0 に戻す。</summary>
    /// <param name="completesNode">途中だったノードが完了した断面か。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PersistCheckpointKeepLoadedAsync_AfterRestore_ResetsRestoreCountOnlyOnProgress(bool completesNode)
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = BuildStoppedExecution(
            sqlite,
            StoppedInActionGraphJson,
            checkpoint: StoppedInActionCheckpoint(StoppedExecutionId));
        await scenario.StartAsync();
        var step = CreateDispatchedCheckpoint(StoppedExecutionId.ToString("D"), completesNode);

        // Act
        await scenario.Sut.PersistCheckpointKeepLoadedAsync(step, CancellationToken.None);

        // Assert
        Assert.Equal(completesNode, Assert.Single(scenario.Checkpoints.StepSaves).Checkpoint.ResetsRestoreCount);
    }

    private static CommandRequestContext WorkerContext() =>
        new("WORKER", "/internal/execution-work-items", WorkItemId: Guid.NewGuid());

    /// <summary>続けられない実行は、最後に保存したグラフの途中のノードに失敗理由を付けて Failed にし、同じトランザクションで親と子へ知らせ、Engine を降ろす。</summary>
    [Fact]
    public async Task EndUnrecoverableAsync_WhenCheckpointReadable_FailsOpenNodeOfSavedGraph()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = BuildStoppedExecution(
            sqlite,
            StoppedInActionGraphJson,
            checkpoint: StoppedInActionCheckpoint(StoppedExecutionId));

        // Act
        var ended = await scenario.Sut.EndUnrecoverableAsync(
            scenario.ExecutionId,
            NodeFailureCodes.ExecutionRestoreLimitExceeded,
            CancellationToken.None);

        // Assert
        Assert.True(ended);
        var update = Assert.Single(scenario.Executions.Updates);
        Assert.Equal(ExecutionProjectionStatuses.Failed, update.Status);
        var node = Assert.Single(JsonNode.Parse(update.GraphJson)!["nodes"]!.AsArray())!;
        Assert.Equal("saved-1", node["nodeId"]!.GetValue<string>());
        Assert.Equal(NodeFailureCodes.ExecutionRestoreLimitExceeded, node["failure"]!["code"]!.GetValue<string>());
        Assert.Equal(1, scenario.Checkpoints.DeleteCalls);
        Assert.Equal([(scenario.ExecutionId, ExecutionProjectionStatuses.Failed)], scenario.Coordinator.NotifiedChildStatuses);
        Assert.Equal([scenario.ExecutionId], scenario.Coordinator.InTransactionCascadeCancelParentIds);
        Assert.Equal(1, scenario.Engine.UnloadCalls);
    }

    /// <summary>Checkpoint を読めなければ、投影のグラフの途中のノードに失敗理由を付ける。</summary>
    [Fact]
    public async Task EndUnrecoverableAsync_WhenCheckpointUnreadable_FailsOpenNodeOfProjectedGraph()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = BuildStoppedExecution(
            sqlite,
            StoppedInActionGraphJson,
            checkpoint: StoppedInActionCheckpoint(StoppedExecutionId, checkpointJson: "{broken"));

        // Act
        await scenario.Sut.EndUnrecoverableAsync(
            scenario.ExecutionId,
            NodeFailureCodes.ExecutionRestoreFailed,
            CancellationToken.None);

        // Assert
        var node = JsonNode.Parse(Assert.Single(scenario.Executions.Updates).GraphJson)!["nodes"]![1]!;
        Assert.Equal("n2", node["nodeId"]!.GetValue<string>());
        Assert.Equal(NodeFailureCodes.ExecutionRestoreFailed, node["failure"]!["code"]!.GetValue<string>());
    }

    /// <summary>Cancel を受け付け済みか、Cancel を適用する途中なら、失敗ではなく Cancelled にし、ノードに失敗理由を付けない。</summary>
    /// <param name="acceptedBeforeLock">失敗を記録する直前に Cancel を受け付けたなら true。Cancel の適用の途中なら false。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EndUnrecoverableAsync_WhenCancelling_EndsAsCancelled(bool acceptedBeforeLock)
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = BuildStoppedExecution(sqlite, StoppedInActionGraphJson);
        if (acceptedBeforeLock)
            scenario.Executions.BeforeLock = row => row.CancelRequested = true;

        // Act
        await scenario.Sut.EndUnrecoverableAsync(
            scenario.ExecutionId,
            acceptedBeforeLock ? NodeFailureCodes.ExecutionRestoreFailed : null,
            CancellationToken.None);

        // Assert
        var update = Assert.Single(scenario.Executions.Updates);
        Assert.Equal(ExecutionProjectionStatuses.Cancelled, update.Status);
        Assert.Equal(StoppedInActionGraphJson, update.GraphJson);
        Assert.Equal([(scenario.ExecutionId, ExecutionProjectionStatuses.Cancelled)], scenario.Coordinator.NotifiedChildStatuses);
    }

    /// <summary>直前に実行が終端になっていたら、上書きせずに false を返す。</summary>
    [Fact]
    public async Task EndUnrecoverableAsync_WhenTerminalBeforeLock_DoesNotOverwrite()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = BuildStoppedExecution(sqlite, StoppedInActionGraphJson);
        scenario.Executions.BeforeLock = row => row.Status = ExecutionProjectionStatuses.Completed;

        // Act
        var ended = await scenario.Sut.EndUnrecoverableAsync(
            scenario.ExecutionId,
            NodeFailureCodes.ExecutionRestoreFailed,
            CancellationToken.None);

        // Assert
        Assert.False(ended);
        Assert.Empty(scenario.Executions.Updates);
        Assert.Equal(0, scenario.Checkpoints.DeleteCalls);
    }

    /// <summary>所有が無いか失っている Worker は、ほかの Worker が進めている実行を終わらせない。</summary>
    /// <param name="isOwned">所有を持っていたが失ったなら true。はじめから持たないなら false。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EndUnrecoverableAsync_WithoutOwnership_ThrowsWithoutWriting(bool isOwned)
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = BuildStoppedExecution(sqlite, StoppedInActionGraphJson, isOwned: isOwned);
        scenario.Checkpoints.LockOwnershipResult = false;

        // Act
        await Assert.ThrowsAsync<ExecutionOwnershipLostException>(() => scenario.Sut.EndUnrecoverableAsync(
            scenario.ExecutionId,
            NodeFailureCodes.ExecutionRestoreFailed,
            CancellationToken.None));

        // Assert
        Assert.Empty(scenario.Executions.Updates);
        Assert.Equal(0, scenario.Checkpoints.DeleteCalls);
        Assert.Empty(scenario.Coordinator.NotifiedChildStatuses);
    }

    /// <summary>所有の世代が分からない Engine のステップは、保存せずに例外にする。</summary>
    [Fact]
    public async Task PersistCheckpointKeepLoadedAsync_WithoutOwnership_ThrowsWithoutSaving()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = BuildStoppedExecution(sqlite, StoppedInActionGraphJson, isOwned: false);

        // Act
        await Assert.ThrowsAsync<ExecutionOwnershipLostException>(() => scenario.Sut.PersistCheckpointKeepLoadedAsync(
            CreateDispatchedCheckpoint(StoppedExecutionId.ToString("D")),
            CancellationToken.None));

        // Assert
        Assert.Empty(scenario.Checkpoints.StepSaves);
    }

    /// <summary>実行が無い ExecuteQueuedStart は NotFound を投げる。</summary>
    [Fact]
    public async Task ExecuteQueuedStartAsync_WhenExecutionMissing_ThrowsNotFound()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = new FakeExecutionEngine(),
                DisplayIds = new FakeDisplayIdService(),
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(Guid.NewGuid()),
                DedupService = new FakeCommandDedupService(null),
                Executions = new FakeExecutionRepository { ByIdResult = null },
                Definitions = StubDefinitionRepositoryFactory.ForDefinition(Guid.NewGuid(), TestTenantIds.T1TenantId, "def"),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
            });

        using var inputDoc = JsonDocument.Parse("{}");

        // Act + Assert
        await Assert.ThrowsAsync<NotFoundException>(() =>
            sut.ExecuteQueuedStartAsync(
                Guid.NewGuid(),
                new StartExecutionRequest { DefinitionId = "x", Input = inputDoc.RootElement },
                forkBranch: null,
                CancellationToken.None));
    }

    /// <summary>checkpoint を保存して Unload し、保存した checkpoint からの投影を積む。積む間に取り消されても、保存は済んでいるので例外にしない。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PersistCheckpointAndUnloadAsync_WhenCheckpointExists_UnloadsEngine(bool canceledWhileEnqueuing)
    {
        // Arrange
        var executionId = Guid.Parse("c0c0c0c0-c0c0-c0c0-c0c0-c0c0c0c0c0c0");
        var checkpointStore = new FakeExecutionCheckpointStore();
        var engine = new FakeExecutionEngine
        {
            CheckpointToExport = CreateCheckpointWithPendingWait(executionId.ToString()),
            SnapshotToReturn = new ExecutionSnapshot
            {
                ExecutionId = executionId.ToString(),
                WorkflowName = "def",
                ActiveStates = ["Wait"],
                IsCompleted = false,
                IsCancelled = false,
                IsFailed = false
            },
            GraphJsonToReturn = """{"nodes":[],"edges":[]}"""
        };
        var executionRepo = new FakeExecutionRepository
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = Guid.NewGuid(),
                DefinitionVersionId = Guid.NewGuid(),
                GraphHash = DummyGraphHash,
                Status = ExecutionProjectionStatuses.Running,
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            }
        };
        using var cts = new CancellationTokenSource();
        var queue = new FakeProjectionUpdateQueue
        {
            OnEnqueue = () =>
            {
                if (canceledWhileEnqueuing)
                    cts.Cancel();
            }
        };
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = engine,
                DisplayIds = new FakeDisplayIdService(),
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(executionId),
                DedupService = new FakeCommandDedupService(null),
                Executions = executionRepo,
                Definitions = StubDefinitionRepositoryFactory.ForDefinition(Guid.NewGuid(), TestTenantIds.T1TenantId, "def"),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                CheckpointStore = checkpointStore,
                ProjectionUpdateQueue = queue,
                OwnershipTracker = OwnedBy(executionId),
            });

        // Act
        await sut.PersistCheckpointAndUnloadAsync(executionId, "wait-1", cts.Token);

        // Assert
        Assert.Equal(1, checkpointStore.GenerationUpsertCalls);
        Assert.Equal(1, engine.UnloadCalls);
        Assert.Single(executionRepo.Updates);
        Assert.Equal(1, queue.EnqueueCalls);
    }

    /// <summary>
    /// 所有を持つ Worker の Wait の保存で世代付きの保存が 0 行（所有を失った）なら、トランザクションの中で例外を投げて書き込みを戻し、
    /// 所有の解除もせずに、ローカルの所有を捨てて Unload する。
    /// </summary>
    [Fact]
    public async Task PersistCheckpointAndUnloadAsync_WhenFenceLost_RollsBackAndUnloads()
    {
        // Arrange
        var executionId = Guid.Parse("c1c1c1c1-c1c1-c1c1-c1c1-c1c1c1c1c1c1");
        var ownership = new ExecutionOwnershipTracker();
        ownership.Set(executionId, "worker-1", 3);
        var checkpointStore = new FakeExecutionCheckpointStore { GenerationUpsertResult = false };
        var engine = CreateEngineParkedOnWait(executionId);
        var executionRepo = CreateRunningExecutionRepository(executionId);
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildPersistUnloadService(sqlite, executionId, engine, executionRepo, checkpointStore, ownership);

        // Act
        await sut.PersistCheckpointAndUnloadAsync(executionId, "wait-1", CancellationToken.None);

        // Assert
        // 実行の状態は書いた後に所有を確かめる（ロックの順序を投影の更新とそろえる）。実際の DB では例外でロールバックされる（テストの実行器はロールバックしない）。
        Assert.Equal(1, checkpointStore.GenerationUpsertCalls);
        Assert.Single(executionRepo.Updates);
        Assert.Equal(0, checkpointStore.ClearOwnershipCalls);
        Assert.Equal(1, engine.UnloadCalls);
        Assert.False(ownership.TryGet(executionId, out _, out _));
    }

    /// <summary>所有を持つ Worker の Wait の保存で世代付きの保存が成功すれば、実行の状態を書いて所有を解除し、Unload する。</summary>
    [Fact]
    public async Task PersistCheckpointAndUnloadAsync_WhenOwned_WritesExecutionStateAndClearsOwnership()
    {
        // Arrange
        var executionId = Guid.Parse("c2c2c2c2-c2c2-c2c2-c2c2-c2c2c2c2c2c2");
        var ownership = new ExecutionOwnershipTracker();
        ownership.Set(executionId, "worker-1", 3);
        var checkpointStore = new FakeExecutionCheckpointStore();
        var engine = CreateEngineParkedOnWait(executionId);
        var executionRepo = CreateRunningExecutionRepository(executionId);
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildPersistUnloadService(sqlite, executionId, engine, executionRepo, checkpointStore, ownership);

        // Act
        await sut.PersistCheckpointAndUnloadAsync(executionId, "wait-1", CancellationToken.None);

        // Assert
        Assert.Equal(1, checkpointStore.GenerationUpsertCalls);
        Assert.Single(executionRepo.Updates);
        Assert.Equal(1, checkpointStore.ClearOwnershipCalls);
        Assert.Equal(1, engine.UnloadCalls);
    }

    /// <summary>
    /// どの所有で動かした Engine か分からない断面は、所有を獲得した Worker がいた実行なら保存せず、持ち主も外さずに、Engine だけを降ろす。
    /// </summary>
    /// <param name="ownerWorkerId">いまの持ち主。手放した後なら null。</param>
    [Theory]
    [InlineData("worker-2")]
    [InlineData(null)]
    public async Task PersistCheckpointAndUnloadAsync_WhenNotOwnedAndDocumentWasOwned_KeepsStoredOwnership(string? ownerWorkerId)
    {
        // Arrange
        var executionId = Guid.Parse("c3c3c3c3-c3c3-c3c3-c3c3-c3c3c3c3c3c3");
        var checkpointStore = new FakeExecutionCheckpointStore
        {
            DocumentById = new ExecutionCheckpointDocument
            {
                ExecutionId = executionId,
                CheckpointJson = "{}",
                SchemaVersion = ExecutionRuntimeCheckpoint.CurrentSchemaVersion,
                UpdatedAt = DateTime.UtcNow,
                OwnerWorkerId = ownerWorkerId,
                OwnerGeneration = 5
            }
        };
        var engine = CreateEngineParkedOnWait(executionId);
        var executionRepo = CreateRunningExecutionRepository(executionId);
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildPersistUnloadService(
            sqlite, executionId, engine, executionRepo, checkpointStore, new ExecutionOwnershipTracker());

        // Act
        await sut.PersistCheckpointAndUnloadAsync(executionId, "wait-1", CancellationToken.None);

        // Assert
        Assert.Equal(0, checkpointStore.GenerationUpsertCalls);
        Assert.Equal(0, checkpointStore.ClearOwnershipCalls);
        Assert.Equal(1, engine.UnloadCalls);
    }

    /// <summary>
    /// 保存済みの断面に Wait があり、これから保存する断面のほうが進んでいないときは、実行の状態も Checkpoint も書かない。
    /// </summary>
    [Fact]
    public async Task PersistCheckpointAndUnloadAsync_WhenStoredCheckpointMoreAdvanced_SkipsPersist()
    {
        // Arrange
        var executionId = Guid.Parse("c4c4c4c4-c4c4-c4c4-c4c4-c4c4c4c4c4c4");
        var ownership = new ExecutionOwnershipTracker();
        ownership.Set(executionId, "worker-1", 3);
        var storedJson = System.Text.Json.JsonSerializer.Serialize(
            CreateCheckpointWithPendingWait(executionId.ToString()),
            new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase });
        var checkpointStore = new FakeExecutionCheckpointStore
        {
            DocumentById = new ExecutionCheckpointDocument
            {
                ExecutionId = executionId,
                CheckpointJson = storedJson,
                CheckpointSeq = 3,
                SchemaVersion = ExecutionRuntimeCheckpoint.CurrentSchemaVersion,
                UpdatedAt = DateTime.UtcNow
            }
        };
        var engine = CreateEngineParkedOnWait(executionId);
        engine.CheckpointToExport = CreateMinimalCheckpoint(executionId.ToString());
        var executionRepo = CreateRunningExecutionRepository(executionId);
        var waits = new FakeExecutionWaitRepository();
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildPersistUnloadService(sqlite, executionId, engine, executionRepo, checkpointStore, ownership, waits);

        // Act
        await sut.PersistCheckpointAndUnloadAsync(executionId, "wait-1", CancellationToken.None);

        // Assert
        Assert.Equal(0, waits.ReplaceWaitsCalls);
        Assert.Equal(0, checkpointStore.GenerationUpsertCalls);
    }

    /// <summary>Wait で止まった断面を返すフェイクのエンジンを作る。</summary>
    private static FakeExecutionEngine CreateEngineParkedOnWait(Guid executionId) =>
        new()
        {
            CheckpointToExport = CreateCheckpointWithPendingWait(executionId.ToString()),
            SnapshotToReturn = new ExecutionSnapshot
            {
                ExecutionId = executionId.ToString(),
                WorkflowName = "def",
                ActiveStates = ["Wait"],
                IsCompleted = false,
                IsCancelled = false,
                IsFailed = false
            },
            GraphJsonToReturn = """{"nodes":[],"edges":[]}"""
        };

    /// <summary>
    /// 終端の前の確かめは、実行の状態と所有の行のロックの結果の組で判定する（設計の判定の表）。
    /// </summary>
    /// <param name="status">ロックした実行の状態。</param>
    /// <param name="lockResult">所有の行のロックの結果。</param>
    /// <param name="expected">期待する判定。null は所有を失った（例外）。</param>
    [Theory]
    [InlineData(ExecutionProjectionStatuses.Running, ExecutionOwnershipLockResult.Held, ExecutionTerminalWriteDecision.WriteTerminal)]
    [InlineData(ExecutionProjectionStatuses.Running, ExecutionOwnershipLockResult.Missing, null)]
    [InlineData(ExecutionProjectionStatuses.Completed, ExecutionOwnershipLockResult.Held, ExecutionTerminalWriteDecision.AlreadyTerminalOwned)]
    [InlineData(ExecutionProjectionStatuses.Cancelled, ExecutionOwnershipLockResult.Missing, ExecutionTerminalWriteDecision.AlreadyTerminalReleased)]
    [InlineData(ExecutionProjectionStatuses.Running, ExecutionOwnershipLockResult.OtherGeneration, null)]
    [InlineData(ExecutionProjectionStatuses.Completed, ExecutionOwnershipLockResult.OtherGeneration, ExecutionTerminalWriteDecision.AlreadyTerminalReleased)]
    internal async Task TerminalWriteGuard_DecidesByStatusAndOwnershipLock(
        string status,
        ExecutionOwnershipLockResult lockResult,
        ExecutionTerminalWriteDecision? expected)
    {
        // Arrange
        var executionId = Guid.NewGuid();
        var executions = CreateRunningExecutionRepository(executionId);
        executions.ByIdResult!.Status = status;
        var checkpoints = new FakeExecutionCheckpointStore { LockOwnershipOutcome = lockResult };
        var guard = new ExecutionTerminalWriteGuard(executions, checkpoints);

        // Act
        ExecutionTerminalWriteCheck? check = null;
        var exception = await Record.ExceptionAsync(async () =>
            check = await guard.CheckAsync(null!, executionId, 1, CancellationToken.None));

        // Assert
        if (expected is null)
        {
            Assert.IsType<ExecutionOwnershipLostException>(exception);
        }
        else
        {
            Assert.Equal(new ExecutionTerminalWriteCheck(expected.Value, status), check);
        }
    }

    /// <summary>所有の無い Worker の Cancel は、子への連鎖も Engine の変更もせず、何も書かずに例外になる（要件2.1）。</summary>
    [Fact]
    public async Task CancelAsync_WhenWorkerHasNoOwnership_ThrowsBeforeCascadeAndEngine()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new TerminalCheckScenario(sqlite, ExecutionProjectionStatuses.Running, owned: false);

        // Act
        await Assert.ThrowsAsync<ExecutionOwnershipLostException>(scenario.CancelAsWorkerAsync);

        // Assert
        Assert.False(scenario.Engine.CancelCalled);
        Assert.Empty(scenario.Coordinator.CascadeCancelParentIds);
        Assert.Empty(scenario.Executions.Updates);
        Assert.Empty(scenario.EventStore.Appended);
    }

    /// <summary>
    /// Cancel のトランザクションの前に、同じ Worker の投影の更新が Cancelled を書いて所有の行を消していたら、
    /// 状態は変えずに WorkflowCancelled を 1 件だけ足し、親へ知らせる（要件1.2）。
    /// </summary>
    [Fact]
    public async Task CancelAsync_WhenProjectionAlreadyCancelledAndReleased_AddsMissingEventOnly()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new TerminalCheckScenario(sqlite, ExecutionProjectionStatuses.Cancelled, owned: true);
        scenario.Checkpoints.LockOwnershipOutcome = ExecutionOwnershipLockResult.Missing;

        // Act
        await scenario.CancelAsWorkerAsync();

        // Assert
        Assert.Empty(scenario.Executions.Updates);
        Assert.Equal(EventStoreEventType.WorkflowCancelled, Assert.Single(scenario.EventStore.Appended).Type);
        Assert.Equal(
            [(scenario.ExecutionId, ExecutionProjectionStatuses.Cancelled)],
            scenario.Coordinator.NotifiedChildStatuses);
        Assert.Equal(0, scenario.Checkpoints.DeleteCalls);
    }

    /// <summary>既に WorkflowCancelled があれば、終端の実行の Cancel は監査イベントを足さない（U7）。</summary>
    [Fact]
    public async Task CancelAsync_WhenAlreadyCancelledWithEvent_DoesNotAddEvent()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new TerminalCheckScenario(sqlite, ExecutionProjectionStatuses.Cancelled, owned: true);
        scenario.Checkpoints.LockOwnershipOutcome = ExecutionOwnershipLockResult.Missing;
        scenario.EventStore.Appended.Add(
            (EventStoreEventType.WorkflowCancelled, scenario.ExecutionId, null, AuditOrigin.System));

        // Act
        await scenario.CancelAsWorkerAsync();

        // Assert
        Assert.Single(scenario.EventStore.Appended);
        Assert.Empty(scenario.Coordinator.NotifiedChildStatuses);
    }

    /// <summary>Completed と行き違った Cancel は、状態を変えず、WorkflowCancelled も足さない（U4）。</summary>
    [Fact]
    public async Task CancelAsync_WhenAlreadyCompletedAndReleased_WritesNothing()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new TerminalCheckScenario(sqlite, ExecutionProjectionStatuses.Completed, owned: true);
        scenario.Checkpoints.LockOwnershipOutcome = ExecutionOwnershipLockResult.Missing;

        // Act
        await scenario.CancelAsWorkerAsync();

        // Assert
        Assert.Empty(scenario.Executions.Updates);
        Assert.Empty(scenario.EventStore.Appended);
        Assert.Empty(scenario.Coordinator.NotifiedChildStatuses);
    }

    /// <summary>実行が終端でないまま別の世代になっていたら、Cancel は、状態・監査イベント・通知のどれも書かずに例外になる（要件1.1）。</summary>
    [Fact]
    public async Task CancelAsync_WhenOwnershipMovedToOtherGeneration_ThrowsWithoutWriting()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new TerminalCheckScenario(sqlite, ExecutionProjectionStatuses.Running, owned: true);
        scenario.Checkpoints.LockOwnershipOutcome = ExecutionOwnershipLockResult.OtherGeneration;

        // Act
        await Assert.ThrowsAsync<ExecutionOwnershipLostException>(scenario.CancelAsWorkerAsync);

        // Assert
        Assert.Empty(scenario.Executions.Updates);
        Assert.Empty(scenario.EventStore.Appended);
        Assert.Empty(scenario.Coordinator.NotifiedChildStatuses);
    }

    /// <summary>終端に着いた Engine は、終端を記録し、所有を手放し、Engine から降ろしてから、投影を 1 回積む。グラフはここでは書かない。</summary>
    /// <param name="path">終端を見つける場所（終端の待ち合わせ / セッションの終わり）。</param>
    [Theory]
    [InlineData("await")]
    [InlineData("end")]
    public async Task OwnedSession_WhenEngineTerminal_RecordsTerminalThenEnqueuesProjection(string path)
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new TerminalCheckScenario(sqlite, ExecutionProjectionStatuses.Running, owned: true);
        scenario.Checkpoints.LockOwnershipOutcome = ExecutionOwnershipLockResult.Held;

        // Act
        await scenario.FinishSessionAsync(path);

        // Assert
        Assert.Equal([(scenario.ExecutionId, ExecutionProjectionStatuses.Cancelled)], scenario.Executions.TerminalStatuses);
        Assert.Empty(scenario.Executions.Updates);
        Assert.Equal(1, scenario.Checkpoints.GenerationUpsertCalls);
        Assert.Equal(1, scenario.Checkpoints.ClearOwnershipCalls);
        Assert.Equal(ExecutionProjectionStatuses.Cancelled, Assert.Single(scenario.Coordinator.ChildTerminalNotifications).Status);
        Assert.Equal(1, scenario.Engine.UnloadCalls);
        Assert.Equal(1, scenario.ProjectionQueue.EnqueueCalls);
        Assert.Null(scenario.Ownership.GetGenerationOrNull(scenario.ExecutionId));
    }

    /// <summary>
    /// 終端が記録済みなら、状態も親への通知も繰り返さない。Engine と同じ終端のときだけ、最後の断面に保存し直す（取り消しの後に終わったノードを残すため）。
    /// 先に別の終端（合流の失敗など）が書かれていたら、そのグラフを変えないように保存もしない。
    /// </summary>
    /// <param name="recordedStatus">記録済みの終端。Engine は Cancelled。</param>
    /// <param name="expectedSaves">Checkpoint を保存し直す回数。</param>
    [Theory]
    [InlineData(ExecutionProjectionStatuses.Cancelled, 1)]
    [InlineData(ExecutionProjectionStatuses.Failed, 0)]
    public async Task EndOwnedSessionAsync_WhenTerminalAlreadyRecorded_RefreshesOnlySameTerminal(
        string recordedStatus,
        int expectedSaves)
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new TerminalCheckScenario(sqlite, recordedStatus, owned: true);
        scenario.Checkpoints.LockOwnershipOutcome = ExecutionOwnershipLockResult.Held;

        // Act
        await scenario.FinishSessionAsync("end");

        // Assert
        Assert.Empty(scenario.Executions.TerminalStatuses);
        Assert.Empty(scenario.Coordinator.ChildTerminalNotifications);
        Assert.Equal(expectedSaves, scenario.Checkpoints.GenerationUpsertCalls);
        Assert.Equal(1, scenario.Checkpoints.ClearOwnershipCalls);
        Assert.Equal(1, scenario.Engine.UnloadCalls);
    }

    /// <summary>取り消しの後も動いている Action があれば、終わるのを待ってから終端の断面を取り、Engine を降ろす。</summary>
    [Fact]
    public async Task EndOwnedSessionAsync_WhenActionStillRunning_WaitsBeforeUnload()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new TerminalCheckScenario(sqlite, ExecutionProjectionStatuses.Cancelled, owned: true);
        scenario.Checkpoints.LockOwnershipOutcome = ExecutionOwnershipLockResult.Held;
        scenario.Engine.GraphJsonToReturn = RunningActionGraph;

        // Act
        var finishing = scenario.FinishSessionAsync("end");
        await Task.Delay(TimeSpan.FromMilliseconds(200));
        var (savesWhileRunning, unloadsWhileRunning) = (scenario.Checkpoints.GenerationUpsertCalls, scenario.Engine.UnloadCalls);
        scenario.Engine.GraphJsonToReturn = """{"nodes":[]}""";
        await finishing;

        // Assert
        Assert.Equal((0, 0), (savesWhileRunning, unloadsWhileRunning));
        Assert.Equal((1, 1), (scenario.Checkpoints.GenerationUpsertCalls, scenario.Engine.UnloadCalls));
    }

    /// <summary>取り消しに応じない Action が残っていても、上限まで待ったら終端を仕上げて所有を手放す。</summary>
    [Fact]
    public async Task EndOwnedSessionAsync_WhenActionIgnoresCancel_FinishesAfterTimeout()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new TerminalCheckScenario(sqlite, ExecutionProjectionStatuses.Cancelled, owned: true);
        scenario.Checkpoints.LockOwnershipOutcome = ExecutionOwnershipLockResult.Held;
        scenario.Engine.GraphJsonToReturn = RunningActionGraph;

        // Act
        await scenario.FinishSessionAsync("end").WaitAsync(TimeSpan.FromSeconds(9));

        // Assert
        Assert.Equal(1, scenario.Checkpoints.ClearOwnershipCalls);
        Assert.Equal(1, scenario.Engine.UnloadCalls);
    }

    /// <summary>終端の後始末が済んだ後に作り直された行（連番 0）には、終端の Checkpoint を保存しない。</summary>
    [Fact]
    public async Task EndOwnedSessionAsync_WhenCheckpointRowWasRecreated_DoesNotSaveCheckpoint()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new TerminalCheckScenario(sqlite, ExecutionProjectionStatuses.Cancelled, owned: true);
        scenario.Checkpoints.LockOwnershipOutcome = ExecutionOwnershipLockResult.Held;
        scenario.Checkpoints.DocumentById!.CheckpointSeq = 0;

        // Act
        await scenario.FinishSessionAsync("end");

        // Assert
        Assert.Equal((0, 1), (scenario.Checkpoints.GenerationUpsertCalls, scenario.Checkpoints.ClearOwnershipCalls));
    }

    private const string RunningActionGraph =
        """{"nodes":[{"nodeId":"n1","nodeName":"a","nodeType":"Action","startedAt":"2026-01-01T00:00:00Z","completedAt":null}]}""";

    /// <summary>Engine に載っていない実行の所有を手放したら、投影を積み直す。持ち主がいる間の投影は、終端の Checkpoint を消さないため。</summary>
    [Fact]
    public async Task EndOwnedSessionAsync_WhenEngineNotLoaded_EnqueuesProjectionAfterRelease()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new TerminalCheckScenario(sqlite, ExecutionProjectionStatuses.Cancelled, owned: true);
        scenario.Engine.SnapshotToReturn = null;

        // Act
        await scenario.FinishSessionAsync("end");

        // Assert
        Assert.Equal(1, scenario.Checkpoints.ClearOwnershipCalls);
        Assert.Equal(1, scenario.ProjectionQueue.EnqueueCalls);
    }

    /// <summary>後始末まで済んでいるか、実行の行が無ければ（テナントの削除など）、何も書かずに Engine を降ろす。</summary>
    /// <param name="rowMissing">実行の行が無いか。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EndOwnedSessionAsync_WhenNothingLeftToRecord_WritesNothingAndUnloads(bool rowMissing)
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new TerminalCheckScenario(sqlite, ExecutionProjectionStatuses.Cancelled, owned: true);
        scenario.Checkpoints.LockOwnershipOutcome = ExecutionOwnershipLockResult.Missing;
        if (rowMissing)
            scenario.Executions.ByIdResult = null;

        // Act
        await scenario.FinishSessionAsync("end");

        // Assert
        Assert.Empty(scenario.Executions.TerminalStatuses);
        Assert.Equal(0, scenario.Checkpoints.GenerationUpsertCalls);
        Assert.Empty(scenario.Coordinator.ChildTerminalNotifications);
        Assert.Equal(1, scenario.Engine.UnloadCalls);
    }

    /// <summary>待機の保存で所有を手放した後に、残った Engine が終端に着いても、終端を書かずに降ろす。</summary>
    [Fact]
    public async Task AwaitLocalExecutionLoadAsync_WhenTerminalWithoutOwnership_UnloadsWithoutWriting()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new TerminalCheckScenario(sqlite, ExecutionProjectionStatuses.Running, owned: false);

        // Act
        await scenario.FinishSessionAsync("await");

        // Assert
        Assert.Empty(scenario.Executions.TerminalStatuses);
        Assert.Empty(scenario.Executions.Updates);
        Assert.Equal(1, scenario.Engine.UnloadCalls);
    }

    /// <summary>Worker の Cancel が完了と行き違い、Engine が Completed になっていたら、Completed を書き、WorkflowCancelled は残さない。</summary>
    [Fact]
    public async Task CancelAsync_WhenEngineCompletedBeforeCancel_DoesNotAppendWorkflowCancelled()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new TerminalCheckScenario(sqlite, ExecutionProjectionStatuses.Running, owned: true);
        scenario.Checkpoints.LockOwnershipOutcome = ExecutionOwnershipLockResult.Held;
        scenario.Engine.SnapshotToReturn = new ExecutionSnapshot
        {
            ExecutionId = "engine",
            WorkflowName = "wf",
            ActiveStates = [],
            IsCompleted = true,
            IsCancelled = false,
            IsFailed = false
        };

        // Act
        await scenario.CancelAsWorkerAsync();

        // Assert
        Assert.Equal([(scenario.ExecutionId, ExecutionProjectionStatuses.Completed)], scenario.Executions.TerminalStatuses);
        Assert.Empty(scenario.Executions.Updates);
        Assert.DoesNotContain(scenario.EventStore.Appended, e => e.Type == EventStoreEventType.WorkflowCancelled);
    }

    /// <summary>終端を記録するときに所有を失っていたら、何も書かず、新しい持ち主の Checkpoint も変えずに例外になる（要件1.5）。</summary>
    /// <param name="path">終端を見つける場所（終端の待ち合わせ / セッションの終わり）。</param>
    [Theory]
    [InlineData("await")]
    [InlineData("end")]
    public async Task OwnedSession_WhenTerminalAndOwnershipLost_ThrowsWithoutWriting(string path)
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new TerminalCheckScenario(sqlite, ExecutionProjectionStatuses.Running, owned: true);
        scenario.Checkpoints.LockOwnershipOutcome = ExecutionOwnershipLockResult.OtherGeneration;

        // Act
        await Assert.ThrowsAsync<ExecutionOwnershipLostException>(() => scenario.FinishSessionAsync(path));

        // Assert
        Assert.Empty(scenario.Executions.TerminalStatuses);
        Assert.Equal(0, scenario.Checkpoints.GenerationUpsertCalls);
        Assert.Equal(0, scenario.Checkpoints.ClearOwnershipCalls);
        Assert.Equal(0, scenario.Engine.UnloadCalls);
        Assert.Empty(scenario.Coordinator.ChildTerminalNotifications);
    }

    /// <summary>
    /// Engine に載っていて取り消し済み（Cancelled）の分岐の子を、Worker として Cancel や投影の更新にかける場面。
    /// DB の実行の状態と、所有の行のロックの結果は、テストが決める。
    /// </summary>
    private sealed class TerminalCheckScenario
    {
        /// <summary>場面を組み立てる。</summary>
        /// <param name="sqlite">テスト用 DB。</param>
        /// <param name="lockedStatus">終端の前の確かめがロックして読む、実行の状態。入口で読む状態は Running。</param>
        /// <param name="owned">この Worker が所有を持つか。</param>
        public TerminalCheckScenario(SqliteTestDatabase sqlite, string lockedStatus, bool owned)
        {
            Executions = CreateRunningExecutionRepository(ExecutionId);
            Executions.BeforeLock = row => row.Status = lockedStatus;
            if (owned)
                Ownership.Set(ExecutionId, "worker-1", 1);

            // 終端を記録した後の行。連番 0 は、後始末の後に作り直された行を表す。
            Checkpoints.DocumentById = new ExecutionCheckpointDocument { ExecutionId = ExecutionId, CheckpointJson = "{}", CheckpointSeq = 1 };

            Service = BuildExecutionService(
                sqlite,
                new ExecutionServiceTestDeps
                {
                    Engine = Engine,
                    DisplayIds = new FakeDisplayIdService { ResolveResultExecution = ExecutionId },
                    Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                    IdGenerator = new FixedIdGenerator(Guid.NewGuid()),
                    DedupService = new FakeCommandDedupService(null),
                    Executions = Executions,
                    Definitions = StubDefinitionRepositoryFactory.ForDefinition(Guid.NewGuid(), TestTenantIds.T1TenantId, "def"),
                    Dedup = new FakeCommandDedupRepository(),
                    EventStore = EventStore,
                    EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                    ForkChildCoordinator = Coordinator,
                    CheckpointStore = Checkpoints,
                    OwnershipTracker = Ownership,
                    ProjectionUpdateQueue = ProjectionQueue,
                    RecorderLoggers = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(CheckpointLogs)),
                });
        }

        /// <summary>書いた Checkpoint のバイト数のログ（30045）。</summary>
        public CheckpointWrittenLogCollector CheckpointLogs { get; } = new();

        public Guid ExecutionId { get; } = Guid.NewGuid();
        public FakeExecutionRepository Executions { get; }
        public FakeExecutionCheckpointStore Checkpoints { get; } = new();
        public FakeEventStoreRepository EventStore { get; } = new();
        public FakeForkChildCoordinator Coordinator { get; } = new();
        public FakeProjectionUpdateQueue ProjectionQueue { get; } = new();
        public ExecutionOwnershipTracker Ownership { get; } = new();
        public ExecutionService Service { get; }

        public FakeExecutionEngine Engine { get; } = new()
        {
            SnapshotToReturn = new ExecutionSnapshot
            {
                ExecutionId = "engine",
                WorkflowName = "wf",
                ActiveStates = [],
                IsCompleted = false,
                IsCancelled = true,
                IsFailed = false
            }
        };

        /// <summary>終端の待ち合わせ（await）か、セッションの終わり（end）を通す。</summary>
        public Task FinishSessionAsync(string path) =>
            path == "await"
                ? Service.AwaitLocalExecutionLoadAsync(ExecutionId, CancellationToken.None)
                : Service.EndOwnedSessionAsync(ExecutionId, CancellationToken.None);

        /// <summary>Worker の文脈で Cancel する。</summary>
        public Task CancelAsWorkerAsync() =>
            Service.CancelAsync(
                ExecutionId.ToString("D"),
                idempotencyKey: null,
                new CommandRequestContext("WORKER", "/internal/execution-work-items", WorkItemId: Guid.NewGuid()),
                CancellationToken.None);
    }

    /// <summary>書いた Checkpoint のバイト数のログ（30045）だけを集める。</summary>
    private sealed class CheckpointWrittenLogCollector : ILoggerProvider, ILogger
    {
        public List<string> Messages { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (eventId.Id == 30045)
                Messages.Add(formatter(state, exception));
        }

        public void Dispose()
        {
        }
    }

    /// <summary>実行中の実行の行を返すフェイクのリポジトリを作る。</summary>
    private static FakeExecutionRepository CreateRunningExecutionRepository(Guid executionId) =>
        new()
        {
            ByIdResult = new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = Guid.NewGuid(),
                DefinitionVersionId = Guid.NewGuid(),
                GraphHash = DummyGraphHash,
                Status = ExecutionProjectionStatuses.Running,
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            }
        };

    /// <summary>Wait の保存と Unload を確かめるための <see cref="ExecutionService"/> を組み立てる。</summary>
    private static ExecutionService BuildPersistUnloadService(
        SqliteTestDatabase sqlite,
        Guid executionId,
        FakeExecutionEngine engine,
        FakeExecutionRepository executionRepo,
        FakeExecutionCheckpointStore checkpointStore,
        ExecutionOwnershipTracker ownership,
        FakeExecutionWaitRepository? waits = null) =>
        BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = engine,
                DisplayIds = new FakeDisplayIdService(),
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(executionId),
                DedupService = new FakeCommandDedupService(null),
                Executions = executionRepo,
                Definitions = StubDefinitionRepositoryFactory.ForDefinition(Guid.NewGuid(), TestTenantIds.T1TenantId, "def"),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                CheckpointStore = checkpointStore,
                WaitRepo = waits,
                OwnershipTracker = ownership,
            });

    /// <summary>
    /// 開始時は空の Fork 断面でも、Unload 直前に decide の待ちがあればエンジンを破棄しない。
    /// </summary>
    [Fact]
    public async Task PersistCheckpointAndUnloadAsync_WhenWaitAppearsBeforeUnload_SkipsUnload()
    {
        // Arrange
        var executionId = Guid.Parse("e1e1e1e1-e1e1-e1e1-e1e1-e1e1e1e1e1e1");
        var emptyFork = CreateForkExpansionCheckpoint(executionId.ToString(), "fork-1", joinCompleted: false);
        var withDecide = CreateForkExpansionCheckpoint(
            executionId.ToString(),
            "fork-1",
            joinCompleted: true,
            pendingWaits:
            [
                new CheckpointPendingWait
                {
                    NodeId = "decide-1",
                    NodeName = "cycle.decide",
                    AllowedEvents = ["Again", "Finish"]
                }
            ],
            "decide-1");
        var engine = new FakeExecutionEngine
        {
            SnapshotToReturn = RunningDecideSnapshot(executionId.ToString()),
            GraphJsonToReturn = """{"nodes":[],"edges":[]}"""
        };
        engine.CheckpointReads.Enqueue(emptyFork);
        engine.CheckpointReads.Enqueue(withDecide);
        var checkpointStore = new FakeExecutionCheckpointStore();
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildForkUnloadSut(sqlite, executionId, engine, checkpointStore);

        // Act
        await sut.PersistCheckpointAndUnloadAsync(executionId, "fork-1", CancellationToken.None);

        // Assert
        Assert.Equal(0, engine.UnloadCalls);
        Assert.Equal(1, checkpointStore.GenerationUpsertCalls);
        Assert.NotNull(engine.GetSnapshot(executionId.ToString()));
        Assert.Contains("cycle.decide", engine.GetSnapshot(executionId.ToString())!.ActiveStates);
    }

    /// <summary>保存の間に Engine が Fork より先へ進んでいたら、Engine を残すので、Checkpoint は保存しても所有は手放さない。</summary>
    [Fact]
    public async Task PersistCheckpointAndUnloadAsync_WhenEngineProgressedDuringSave_KeepsOwnership()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new TerminalCheckScenario(sqlite, ExecutionProjectionStatuses.Running, owned: true);
        var engineId = scenario.ExecutionId.ToString();
        scenario.Engine.SnapshotToReturn = RunningDecideSnapshot(engineId);
        scenario.Engine.CheckpointReads.Enqueue(CreateForkExpansionCheckpoint(engineId, "fork-1", joinCompleted: false));
        scenario.Engine.CheckpointReads.Enqueue(CreateForkExpansionCheckpoint(engineId, "fork-1", joinCompleted: true));

        // Act
        await scenario.Service.PersistCheckpointAndUnloadAsync(scenario.ExecutionId, "fork-1", CancellationToken.None);

        // Assert
        Assert.Equal(
            (1, 0, 0),
            (scenario.Checkpoints.GenerationUpsertCalls, scenario.Checkpoints.ClearOwnershipCalls, scenario.Engine.UnloadCalls));
        Assert.Equal(1, scenario.Ownership.GetGenerationOrNull(scenario.ExecutionId));
    }

    /// <summary>合流を処理している Fork の展開の通知がもう一度届いても、保存せず、所有も Engine も残す。別の Fork なら待機として保存する。</summary>
    /// <param name="notifiedForkNodeId">通知が届いた Fork の元ノード。</param>
    /// <param name="expectedSaves">保存の回数。所有を手放す回数と、降ろす回数も同じ。</param>
    [Theory]
    [InlineData("fork-1", 0)]
    [InlineData("fork-2", 1)]
    public async Task PersistCheckpointAndUnloadAsync_WhileJoiningFork_SkipsOnlyThatFork(string notifiedForkNodeId, int expectedSaves)
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new TerminalCheckScenario(sqlite, ExecutionProjectionStatuses.Running, owned: true);
        var engineId = scenario.ExecutionId.ToString();
        scenario.Engine.SnapshotToReturn = RunningDecideSnapshot(engineId);
        scenario.Engine.CheckpointToExport = CreateForkExpansionCheckpoint(engineId, notifiedForkNodeId, joinCompleted: false);
        scenario.Ownership.MarkJoining(scenario.ExecutionId, "fork-1");

        // Act
        await scenario.Service.PersistCheckpointAndUnloadAsync(scenario.ExecutionId, notifiedForkNodeId, CancellationToken.None);

        // Assert
        Assert.Equal(
            (expectedSaves, expectedSaves, expectedSaves),
            (scenario.Checkpoints.GenerationUpsertCalls, scenario.Checkpoints.ClearOwnershipCalls, scenario.Engine.UnloadCalls));
    }

    /// <summary>前のセッションが残した Engine は、すぐ次の世代で取り直したときだけ続きに使う。間に別の所有が入っていれば降ろす。</summary>
    /// <param name="nextGeneration">取り直した世代。前のセッションの世代は 1。</param>
    /// <param name="expectedUnloads">降ろす回数。</param>
    [Theory]
    [InlineData(2, 0)]
    [InlineData(3, 1)]
    public async Task BeginOwnedSessionAsync_WhenEngineLeftOver_ReusesOnlyConsecutiveGeneration(long nextGeneration, int expectedUnloads)
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new TerminalCheckScenario(sqlite, ExecutionProjectionStatuses.Running, owned: true);
        scenario.Engine.SnapshotToReturn = RunningDecideSnapshot(scenario.ExecutionId.ToString());
        await scenario.Service.EndOwnedSessionAsync(scenario.ExecutionId, CancellationToken.None);
        scenario.Checkpoints.AcquireGenerationToReturn = nextGeneration;

        // Act
        await scenario.Service.BeginOwnedSessionAsync(
            scenario.ExecutionId, "worker-1", TimeSpan.FromSeconds(30), CancellationToken.None);

        // Assert
        Assert.Equal(expectedUnloads, scenario.Engine.UnloadCalls);
    }

    /// <summary>所有を手放した後に残った Engine が待機に着いたら、手放した世代のままのときだけ保存する。別の所有が入っていれば何も残さず降ろす。</summary>
    /// <param name="stillSameGeneration">DB の世代が、手放したときのままか。</param>
    /// <param name="expectedClears">持ち主を外す回数。</param>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task PersistCheckpointAndUnloadAsync_WhenEngineLeftOver_SavesOnlyWithItsGeneration(bool stillSameGeneration, int expectedClears)
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new TerminalCheckScenario(sqlite, ExecutionProjectionStatuses.Running, owned: false);
        var engineId = scenario.ExecutionId.ToString();
        scenario.Engine.SnapshotToReturn = RunningDecideSnapshot(engineId);
        scenario.Engine.CheckpointToExport = CreateCheckpointWithPendingWait(engineId);
        scenario.Checkpoints.GenerationUpsertResult = stillSameGeneration;
        scenario.Ownership.ClearLeavingEngine(scenario.ExecutionId, 1, DateTime.UtcNow);

        // Act
        await scenario.Service.PersistCheckpointAndUnloadAsync(scenario.ExecutionId, "node-1", CancellationToken.None);

        // Assert
        Assert.Equal(
            (1, expectedClears, 1),
            (scenario.Checkpoints.GenerationUpsertCalls, scenario.Checkpoints.ClearOwnershipCalls, scenario.Engine.UnloadCalls));
    }

    /// <summary>残った Engine の Fork 展開を保存している途中に同じ Worker が取り直しても、保存が終わってから世代が上がり、断面は失われない。</summary>
    [Fact]
    public async Task BeginOwnedSessionAsync_WhileLeftoverForkIsBeingSaved_WaitsForSave()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var scenario = new TerminalCheckScenario(sqlite, ExecutionProjectionStatuses.Running, owned: false);
        var engineId = scenario.ExecutionId.ToString();
        scenario.Engine.SnapshotToReturn = RunningDecideSnapshot(engineId);
        scenario.Engine.CheckpointToExport = CreateForkExpansionCheckpoint(engineId, "fork-1", joinCompleted: false);
        scenario.Checkpoints.AcquireGenerationToReturn = 2;
        scenario.Ownership.ClearLeavingEngine(scenario.ExecutionId, 1, DateTime.UtcNow);
        Task<long?>? reacquire = null;
        var acquiresDuringSave = -1;
        scenario.Executions.BeforeLock = _ =>
        {
            reacquire ??= scenario.Service.BeginOwnedSessionAsync(
                scenario.ExecutionId, "worker-1", TimeSpan.FromSeconds(30), CancellationToken.None);
            acquiresDuringSave = scenario.Checkpoints.AcquireCalls;
        };

        // Act
        await scenario.Service.PersistCheckpointAndUnloadAsync(scenario.ExecutionId, "fork-1", CancellationToken.None);
        var generation = await reacquire!;

        // Assert
        Assert.Equal((0, 1, 1), (acquiresDuringSave, scenario.Checkpoints.GenerationUpsertCalls, scenario.Engine.UnloadCalls));
        Assert.Equal(2, generation);
    }

    /// <summary>長く残った Engine の掃除は、控えのある実行だけを降ろす。所有を取り直した実行には触らない。</summary>
    /// <param name="reacquired">掃除の前に、続きの世代で所有を取り直したか。</param>
    /// <param name="expectedUnloads">降ろす回数。</param>
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public void LeftoverEngineCleaner_Discard_UnloadsOnlyLeftover(bool reacquired, int expectedUnloads)
    {
        // Arrange
        var executionId = Guid.NewGuid();
        var engine = new FakeExecutionEngine { SnapshotToReturn = RunningDecideSnapshot(executionId.ToString()) };
        var ownership = new ExecutionOwnershipTracker();
        var sut = new LeftoverEngineCleaner(engine, ownership, NullLogger<LeftoverEngineCleaner>.Instance);
        ownership.ClearLeavingEngine(executionId, 1, DateTime.UtcNow.AddMinutes(-11));
        var expired = sut.ListExpired();
        if (reacquired)
        {
            ownership.Set(executionId, "worker-1", 2);
            _ = ownership.TakeLeftoverEngineGeneration(executionId);
        }

        // Act
        sut.Discard(executionId);

        // Assert
        Assert.Equal([executionId], expired);
        Assert.Equal(expectedUnloads, engine.UnloadCalls);
    }

    /// <summary>
    /// 書き込み後にエンジンが既に無ければ、Unload しない。
    /// </summary>
    [Fact]
    public async Task PersistCheckpointAndUnloadAsync_WhenCheckpointDisappearsBeforeUnload_SkipsUnload()
    {
        // Arrange
        var executionId = Guid.Parse("e5e5e5e5-e5e5-e5e5-e5e5-e5e5e5e5e5e5");
        var emptyFork = CreateForkExpansionCheckpoint(executionId.ToString(), "fork-1", joinCompleted: false);
        var engine = new FakeExecutionEngine();
        engine.CheckpointReads.Enqueue(emptyFork);
        engine.CheckpointReads.Enqueue(null);
        var checkpointStore = new FakeExecutionCheckpointStore();
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildForkUnloadSut(sqlite, executionId, engine, checkpointStore);

        // Act
        await sut.PersistCheckpointAndUnloadAsync(executionId, "fork-1", CancellationToken.None);

        // Assert
        Assert.Equal(0, engine.UnloadCalls);
        Assert.Equal(1, checkpointStore.GenerationUpsertCalls);
    }

    /// <summary>
    /// Unload 直前に当該 Fork 以降の Joined があれば、待ち行がまだ無くても破棄しない。
    /// </summary>
    [Fact]
    public async Task PersistCheckpointAndUnloadAsync_WhenJoinCompletesBeforeUnload_SkipsUnload()
    {
        // Arrange
        var executionId = Guid.Parse("e2e2e2e2-e2e2-e2e2-e2e2-e2e2e2e2e2e2");
        var emptyFork = CreateForkExpansionCheckpoint(executionId.ToString(), "fork-1", joinCompleted: false);
        var joined = CreateForkExpansionCheckpoint(executionId.ToString(), "fork-1", joinCompleted: true);
        var engine = new FakeExecutionEngine();
        engine.CheckpointReads.Enqueue(emptyFork);
        engine.CheckpointReads.Enqueue(joined);
        var checkpointStore = new FakeExecutionCheckpointStore();
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildForkUnloadSut(sqlite, executionId, engine, checkpointStore);

        // Act
        await sut.PersistCheckpointAndUnloadAsync(executionId, "fork-1", CancellationToken.None);

        // Assert
        Assert.Equal(0, engine.UnloadCalls);
        Assert.Equal(1, checkpointStore.GenerationUpsertCalls);
        Assert.Empty(joined.PendingWaits);
    }

    /// <summary>
    /// 初期 State（種別 Start）から Fork した親で、Join → End の途中に遅れた Fork Unload が来ても、エンジンを破棄しない。
    /// </summary>
    /// <remarks>
    /// 親の復元で Fork 展開の通知が再発火し、その Persist が Join 後の End 実行中に届く再現。
    /// ここで Unload すると End の後の Completed が投影されず、Execution が ACTIVE のまま残る。
    /// </remarks>
    [Fact]
    public async Task PersistCheckpointAndUnloadAsync_WhenStartNodeForkedAndEndRunning_SkipsUnload()
    {
        // Arrange
        var executionId = Guid.Parse("e6e6e6e6-e6e6-e6e6-e6e6-e6e6e6e6e6e6");
        var endRunning = CreateForkExpansionCheckpointWithSourceType(
            executionId.ToString(),
            "start-1",
            "Start",
            joinCompleted: true);
        var engine = new FakeExecutionEngine { CheckpointToExport = endRunning };
        var checkpointStore = new FakeExecutionCheckpointStore();
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildForkUnloadSut(sqlite, executionId, engine, checkpointStore);

        // Act
        await sut.PersistCheckpointAndUnloadAsync(executionId, "start-1", CancellationToken.None);

        // Assert
        Assert.Equal(0, engine.UnloadCalls);
    }

    /// <summary>
    /// Again を 2 回分、遅れた Fork Unload が Join 後の decide を消さず Running のまま残す。
    /// </summary>
    [Fact]
    public async Task PersistCheckpointAndUnloadAsync_WhenTwoAgainRoundsProgressBeforeUnload_KeepsDecideWaits()
    {
        // Arrange
        var executionId = Guid.Parse("e3e3e3e3-e3e3-e3e3-e3e3-e3e3e3e3e3e3");
        var round1 = CreateForkExpansionCheckpoint(
            executionId.ToString(),
            "fork-1",
            joinCompleted: true,
            pendingWaits: [DecideWait("decide-1")],
            "decide-1");
        var round2 = CreateForkExpansionCheckpoint(
            executionId.ToString(),
            "fork-2",
            joinCompleted: true,
            pendingWaits: [DecideWait("decide-1"), DecideWait("decide-2")],
            "decide-1",
            "decide-2");
        var engine = new FakeExecutionEngine
        {
            SnapshotToReturn = RunningDecideSnapshot(executionId.ToString()),
            GraphJsonToReturn = """{"nodes":[],"edges":[]}"""
        };
        engine.CheckpointReads.Enqueue(CreateForkExpansionCheckpoint(executionId.ToString(), "fork-1", joinCompleted: false));
        engine.CheckpointReads.Enqueue(round1);
        engine.CheckpointReads.Enqueue(CreateForkExpansionCheckpoint(executionId.ToString(), "fork-2", joinCompleted: false));
        engine.CheckpointReads.Enqueue(round2);
        var checkpointStore = new FakeExecutionCheckpointStore();
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildForkUnloadSut(sqlite, executionId, engine, checkpointStore);

        // Act
        await sut.PersistCheckpointAndUnloadAsync(executionId, "fork-1", CancellationToken.None);
        await sut.PersistCheckpointAndUnloadAsync(executionId, "fork-2", CancellationToken.None);

        // Assert
        Assert.Equal(0, engine.UnloadCalls);
        Assert.Equal(2, checkpointStore.GenerationUpsertCalls);
        var snapshot = engine.GetSnapshot(executionId.ToString());
        Assert.NotNull(snapshot);
        Assert.False(snapshot.IsCompleted);
        Assert.False(snapshot.IsFailed);
        Assert.Contains("cycle.decide", snapshot.ActiveStates);
        Assert.Equal(["decide-1", "decide-2"], round2.PendingWaits.Select(wait => wait.NodeId).ToArray());
        Assert.Contains(round2.Graph.Nodes, node => node.NodeId == "decide-1" && node.NodeName == "cycle.decide");
        Assert.Contains(round2.Graph.Nodes, node => node.NodeId == "decide-2" && node.NodeName == "cycle.decide");
    }

    /// <summary>
    /// Join 済みで次の待ちが無い断面は、再評価しても decide を足さず書き戻さない。
    /// </summary>
    [Fact]
    public async Task PersistCheckpointAndUnloadAsync_WhenJoinFinishedWithoutNextWait_DoesNotRepair()
    {
        // Arrange
        var executionId = Guid.Parse("e4e4e4e4-e4e4-e4e4-e4e4-e4e4e4e4e4e4");
        var stuck = CreateForkExpansionCheckpoint(executionId.ToString(), "fork-1", joinCompleted: true);
        var engine = new FakeExecutionEngine { CheckpointToExport = stuck };
        var checkpointStore = new FakeExecutionCheckpointStore();
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildForkUnloadSut(sqlite, executionId, engine, checkpointStore);

        // Act
        await sut.PersistCheckpointAndUnloadAsync(executionId, "fork-1", CancellationToken.None);

        // Assert
        Assert.Equal(0, engine.UnloadCalls);
        Assert.Empty(stuck.PendingWaits);
        Assert.DoesNotContain(stuck.Graph.Nodes, node => node.NodeName == "cycle.decide");
    }

    /// <summary>不正な Engine ID の Unload 経路は早期 return する。</summary>
    [Fact]
    public async Task PersistCheckpointAndUnloadByEngineIdAsync_InvalidId_NoOps()
    {
        // Arrange
        var checkpointStore = new FakeExecutionCheckpointStore();
        var engine = new FakeExecutionEngine
        {
            CheckpointToExport = CreateMinimalCheckpoint("x")
        };
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = engine,
                DisplayIds = new FakeDisplayIdService(),
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(Guid.NewGuid()),
                DedupService = new FakeCommandDedupService(null),
                Executions = new FakeExecutionRepository(),
                Definitions = StubDefinitionRepositoryFactory.ForDefinition(Guid.NewGuid(), TestTenantIds.T1TenantId, "def"),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                CheckpointStore = checkpointStore,
            });

        // Act
        await sut.PersistCheckpointAndUnloadByEngineIdAsync("not-a-guid", "n1", CancellationToken.None);

        // Assert
        Assert.Equal(0, engine.UnloadCalls);
    }

    /// <summary>checkpoint が null のときは Unload しない。</summary>
    [Fact]
    public async Task PersistCheckpointAndUnloadAsync_WhenExportNull_SkipsUnload()
    {
        // Arrange
        var executionId = Guid.Parse("d1d1d1d1-d1d1-d1d1-d1d1-d1d1d1d1d1d1");
        var engine = new FakeExecutionEngine { CheckpointToExport = null };
        using var sqlite = new SqliteTestDatabase();
        var sut = BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = engine,
                DisplayIds = new FakeDisplayIdService(),
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(executionId),
                DedupService = new FakeCommandDedupService(null),
                Executions = new FakeExecutionRepository(),
                Definitions = StubDefinitionRepositoryFactory.ForDefinition(Guid.NewGuid(), TestTenantIds.T1TenantId, "def"),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
            });

        // Act
        await sut.PersistCheckpointAndUnloadAsync(executionId, "wait-1", CancellationToken.None);

        // Assert
        Assert.Equal(0, engine.UnloadCalls);
    }

    private static ExecutionService BuildForkUnloadSut(
        SqliteTestDatabase sqlite,
        Guid executionId,
        FakeExecutionEngine engine,
        FakeExecutionCheckpointStore checkpointStore)
    {
        var now = DateTime.UtcNow;
        return BuildExecutionService(
            sqlite,
            new ExecutionServiceTestDeps
            {
                Engine = engine,
                DisplayIds = new FakeDisplayIdService(),
                Compiler = new StubDefinitionCompilerService((DummyCompiledDefinition("def"), "{}")),
                IdGenerator = new FixedIdGenerator(executionId),
                DedupService = new FakeCommandDedupService(null),
                Executions = new FakeExecutionRepository
                {
                    ByIdResult = new ExecutionRow
                    {
                        ExecutionId = executionId,
                        TenantId = TestTenantIds.T1TenantId,
                        DefinitionId = Guid.NewGuid(),
                        DefinitionVersionId = Guid.NewGuid(),
                        GraphHash = DummyGraphHash,
                        Status = ExecutionProjectionStatuses.Running,
                        StartedAt = now,
                        UpdatedAt = now
                    }
                },
                Definitions = StubDefinitionRepositoryFactory.ForDefinition(Guid.NewGuid(), TestTenantIds.T1TenantId, "def"),
                Dedup = new FakeCommandDedupRepository(),
                EventStore = new FakeEventStoreRepository(),
                EventDeliveryDedup = new FakeEventDeliveryDedupRepository(),
                CheckpointStore = checkpointStore,
                OwnershipTracker = OwnedBy(executionId),
            });
    }

    private static ExecutionSnapshot RunningDecideSnapshot(string executionId) =>
        new()
        {
            ExecutionId = executionId,
            WorkflowName = "CyclicForkSample",
            ActiveStates = ["cycle.decide"],
            IsCompleted = false,
            IsCancelled = false,
            IsFailed = false
        };

    private static CheckpointPendingWait DecideWait(string nodeId) =>
        new()
        {
            NodeId = nodeId,
            NodeName = "cycle.decide",
            AllowedEvents = ["Again", "Finish"]
        };

    /// <summary>Fork 展開 Unload の開始断面と、Join 後断面を作る。</summary>
    private static ExecutionRuntimeCheckpoint CreateForkExpansionCheckpoint(
        string executionId,
        string forkNodeId,
        bool joinCompleted,
        IReadOnlyList<CheckpointPendingWait>? pendingWaits = null,
        params string[] decideNodeIds) =>
        CreateForkExpansionCheckpointWithSourceType(
            executionId,
            forkNodeId,
            "Fork",
            joinCompleted,
            pendingWaits,
            decideNodeIds);

    /// <summary>Fork の元ノードの種別を指定して Fork 展開後の断面を作る。元ノードは完了済み（Fork 展開の通知は完了後に出る）。</summary>
    private static ExecutionRuntimeCheckpoint CreateForkExpansionCheckpointWithSourceType(
        string executionId,
        string forkNodeId,
        string forkNodeType,
        bool joinCompleted,
        IReadOnlyList<CheckpointPendingWait>? pendingWaits = null,
        params string[] decideNodeIds)
    {
        var started = new DateTime(2026, 10, 6, 0, 0, 0, DateTimeKind.Utc);
        var nodes = new List<CheckpointGraphNode>
        {
            new()
            {
                NodeId = forkNodeId,
                NodeName = "cycle.fork",
                NodeType = forkNodeType,
                StartedAt = started,
                CompletedAt = started,
                Fact = "Completed"
            }
        };
        if (joinCompleted)
        {
            nodes.Add(new CheckpointGraphNode
            {
                NodeId = "join-" + forkNodeId,
                NodeName = "cycle.join",
                NodeType = "Join",
                StartedAt = started,
                CompletedAt = started.AddSeconds(1),
                Fact = "Joined"
            });
        }

        foreach (var decideNodeId in decideNodeIds)
        {
            nodes.Add(new CheckpointGraphNode
            {
                NodeId = decideNodeId,
                NodeName = "cycle.decide",
                NodeType = "Wait",
                StartedAt = started.AddSeconds(2)
            });
        }

        var baseline = CreateMinimalCheckpoint(executionId);
        return new ExecutionRuntimeCheckpoint
        {
            ExecutionId = baseline.ExecutionId,
            CheckpointSeq = baseline.CheckpointSeq,
            DefinitionName = baseline.DefinitionName,
            ActiveStates = baseline.ActiveStates,
            GraphHash = baseline.GraphHash,
            StateOccurrences = baseline.StateOccurrences,
            AppliedPublishClientEventIds = baseline.AppliedPublishClientEventIds,
            AppliedCancelClientEventIds = baseline.AppliedCancelClientEventIds,
            Context = baseline.Context,
            Graph = new CheckpointGraphData { Nodes = nodes, Edges = [] },
            Join = baseline.Join,
            PendingWaits = pendingWaits ?? []
        };
    }

    private static ExecutionRuntimeCheckpoint CreateMinimalCheckpoint(
        string executionId,
        (bool Completed, bool Cancelled, bool Failed) ended = default,
        IReadOnlyList<CheckpointPendingWait>? pendingWaits = null,
        ExecutionPhase phase = ExecutionPhase.Running,
        long checkpointSeq = 2) =>
        new()
        {
            GraphHash = DummyGraphHash,
            Phase = phase,
            CheckpointSeq = checkpointSeq,
            IsCompleted = ended.Completed,
            IsCancelled = ended.Cancelled,
            IsFailed = ended.Failed,
            ExecutionId = executionId,
            DefinitionName = "def",
            ActiveStates = Array.Empty<string>(),
            StateOccurrences = new Dictionary<string, int>(),
            AppliedPublishClientEventIds = Array.Empty<Guid>(),
            AppliedCancelClientEventIds = Array.Empty<Guid>(),
            Context = new CheckpointContextData { States = new Dictionary<string, JsonElement?>() },
            Graph = new CheckpointGraphData { Nodes = [], Edges = [] },
            Join = new CheckpointJoinData
            {
                JoinStateResults = new Dictionary<string, IReadOnlyDictionary<string, CheckpointJoinObserved>>(),
                JoinSourceNodeIds = new Dictionary<string, IReadOnlyDictionary<string, string>>(),
                StartedJoins = Array.Empty<string>()
            },
            PendingWaits = pendingWaits ?? []
        };

    /// <summary>KeepLoaded が省略されない Wait 付き checkpoint。</summary>
    private static ExecutionRuntimeCheckpoint CreateCheckpointWithPendingWait(string executionId)
    {
        var baseline = CreateMinimalCheckpoint(executionId);
        return new()
        {
            ExecutionId = baseline.ExecutionId,
            CheckpointSeq = baseline.CheckpointSeq,
            DefinitionName = baseline.DefinitionName,
            ActiveStates = baseline.ActiveStates,
            GraphHash = baseline.GraphHash,
            StateOccurrences = baseline.StateOccurrences,
            AppliedPublishClientEventIds = baseline.AppliedPublishClientEventIds,
            AppliedCancelClientEventIds = baseline.AppliedCancelClientEventIds,
            Context = baseline.Context,
            Graph = baseline.Graph,
            Join = baseline.Join,
            PendingWaits =
            [
                new CheckpointPendingWait
                {
                    NodeId = "wait-1",
                    NodeName = "Wait1",
                    AllowedEvents = ["go"]
                }
            ]
        };
    }

    private sealed class CapturingWorkQueue : IExecutionWorkQueue
    {
        public List<ExecutionWorkItemRow> Items { get; } = [];
        public List<Guid> CompletedStartExecutionIds { get; } = [];

        public Task EnqueueAsync(ExecutionWorkItemRow item, CancellationToken ct)
        {
            Items.Add(item);
            return Task.CompletedTask;
        }

        public Task EnqueueAsync(ICoreUnitOfWork uow, ExecutionWorkItemRow item, CancellationToken ct) =>
            EnqueueAsync(item, ct);

        public Task EnqueueManyAsync(IReadOnlyList<ExecutionWorkItemRow> items, CancellationToken ct)
        {
            Items.AddRange(items);
            return Task.CompletedTask;
        }

        public Task EnqueueManyAsync(
            ICoreUnitOfWork uow,
            IReadOnlyList<ExecutionWorkItemRow> items,
            CancellationToken ct) =>
            EnqueueManyAsync(items, ct);

        public Task<IReadOnlyList<ExecutionWorkItemRow>> ClaimForExecutionsAsync(
            string leaseOwner,
            DateTime utcNow,
            TimeSpan leaseDuration,
            int limit,
            IReadOnlyList<string>? kinds,
            IReadOnlyCollection<Guid> executionIds,
            CancellationToken ct) =>
            throw new NotImplementedException();

        public Task<IReadOnlyList<ExecutionWorkItemRow>> ClaimAsync(
            string leaseOwner,
            DateTime utcNow,
            TimeSpan leaseDuration,
            int limit,
            IReadOnlyList<string>? kinds,
            CancellationToken ct) =>
            throw new NotImplementedException();

        public Task CompleteAsync(Guid workItemId, string leaseOwner, CancellationToken ct) =>
            Task.CompletedTask;

        public Task CompleteIncompleteStartItemsAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct)
        {
            CompletedStartExecutionIds.Add(executionId);
            Items.RemoveAll(item => item.ExecutionId == executionId && item.Kind == ExecutionWorkItemKinds.Start);
            return Task.CompletedTask;
        }

        public Task<bool> RenewLeaseAsync(
            Guid workItemId,
            string leaseOwner,
            DateTime utcNow,
            TimeSpan leaseDuration,
            CancellationToken ct) =>
            Task.FromResult(true);

        public Task ReleaseAsync(
            Guid workItemId,
            string leaseOwner,
            DateTime availableAt,
            CancellationToken ct) =>
            Task.CompletedTask;

        public Task<int> EnqueueExpiredOwnershipRecoveriesAsync(
            DateTime nowUtc,
            int limit,
            CancellationToken ct) =>
            Task.FromResult(0);

        public Task<int> EnqueueExpiredDelayWaitResumesAsync(
            DateTime nowUtc,
            int limit,
            CancellationToken ct) =>
            Task.FromResult(0);
    }

    private static async Task<(SqliteTestDatabase Database, Guid DefinitionId)> SeedSharedDefinitionForStartAsync(
        ProjectAccessRole grantRole)
    {
        var sqlite = new SqliteTestDatabase();
        var tenantId = Guid.NewGuid();
        var principalId = Guid.NewGuid();
        var defId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var tenantKey = grantRole == ProjectAccessRole.Reader ? "reader" : "executor";

        await using (var seed = sqlite.Factory.CreateDbContext())
        {
            seed.Tenants.Add(new TenantRow
            {
                TenantId = tenantId,
                TenantKey = tenantKey,
                DisplayName = "Tenant",
                Lifecycle = TenantLifecycle.Active,
                CreatedAt = now,
                UpdatedAt = now
            });
            ProjectTestData.AddDefaultProject(seed, tenantId, tenantKey, projectId);
            DefinitionTestData.AddDefinitionWithVersion(seed, tenantId, defId, "shared-def", projectId, compiledJson: "{}");
            ProjectTestData.AddPrincipal(seed, tenantId, principalId);
            ProjectTestData.GrantAccess(seed, projectId, principalId, grantRole);
            await seed.SaveChangesAsync();
        }

        sqlite.TenantAccessor.Set(new TenantContextState(
            tenantId,
            tenantKey,
            principalId,
            TenantLifecycle.Active));

        return (sqlite, defId);
    }
}

