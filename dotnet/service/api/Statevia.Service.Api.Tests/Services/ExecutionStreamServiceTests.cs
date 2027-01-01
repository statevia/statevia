using Statevia.Core.Engine.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Statevia.Service.Api.Controllers;
using Statevia.Service.Api.Services;

namespace Statevia.Service.Api.Tests.Services;

public sealed class ExecutionStreamServiceTests
{
    private static readonly DateTime GraphUpdatedAt = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private sealed class FakeExecutionService : IExecutionService
    {
        private readonly string _graphJson;
        private readonly ExecutionGraphProgress[] _progresses;

        public int GetGraphJsonCalls { get; private set; }
        public int GetProgressCalls { get; private set; }

        /// <summary>投影の進みの読み取りを、この回数だけ失敗させる。</summary>
        public int FailProgressCount { get; init; }

        /// <summary>実行かグラフの行が無いときと同じく、投影の進みを null にする。</summary>
        public bool ProgressMissing { get; init; }

        /// <summary>投影の進みはあるが、グラフの本文が消えた状態にする。</summary>
        public bool GraphMissing { get; init; }

        /// <summary>投影の進みの読み取りを取消例外にする。</summary>
        public bool CancelOnProgress { get; init; }

        /// <summary>グラフ JSON を返す直前に呼ぶ。書き込み前の取消に使う。</summary>
        public Action? OnBeforeReturnGraph { get; set; }

        /// <param name="graphJson">返すグラフ。</param>
        /// <param name="progresses">周ごとに返す投影の進み。尽きたら最後の値を返し続ける。省略時は実行中のまま。</param>
        public FakeExecutionService(string graphJson, params ExecutionGraphProgress[] progresses)
        {
            _graphJson = graphJson;
            _progresses = progresses is { Length: > 0 } ? progresses : [new("Running", GraphUpdatedAt, IsUpToDate: false)];
        }

        public Task<ExecutionResponse> StartAsync(StartExecutionRequest request, string? idempotencyKey, CommandRequestContext requestContext, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<PagedResult<ExecutionResponse>> ListPagedAsync(ExecutionListPageQuery query, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<ExecutionCountsResponse> CountAsync(ExecutionCountFilter filter, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ExecutionResponse> GetExecutionResponseAsync(string idOrUuid, CancellationToken ct) =>
            Task.FromResult(new ExecutionResponse());
        public Task EnsureExecutionExistsAsync(Guid executionId, CancellationToken ct) => Task.CompletedTask;
        public Task<ExecutionWaitsResponse> GetExecutionWaitsAsync(string idOrUuid, CancellationToken ct) =>
            Task.FromResult(new ExecutionWaitsResponse());
        public Task<string> GetGraphJsonAsync(string idOrUuid, CancellationToken ct)
        {
            GetGraphJsonCalls++;
            return Task.FromResult(_graphJson);
        }
        public Task<string?> TryGetSnapshotGraphJsonByExecutionIdAsync(Guid executionId, CancellationToken ct)
        {
            GetGraphJsonCalls++;
            OnBeforeReturnGraph?.Invoke();
            if (GraphMissing)
                return Task.FromResult<string?>(null);

            return Task.FromResult<string?>(_graphJson);
        }

        public Task<ExecutionGraphProgress?> TryGetGraphProgressByExecutionIdAsync(Guid executionId, CancellationToken ct)
        {
            if (CancelOnProgress)
                throw new OperationCanceledException(ct);

            GetProgressCalls++;
            if (GetProgressCalls <= FailProgressCount)
                return Task.FromException<ExecutionGraphProgress?>(new InvalidOperationException("transient progress"));
            if (ProgressMissing)
                return Task.FromResult<ExecutionGraphProgress?>(null);

            var index = Math.Min(GetProgressCalls - FailProgressCount - 1, _progresses.Length - 1);
            return Task.FromResult<ExecutionGraphProgress?>(_progresses[index]);
        }

        public Task<ExecutionViewDto> GetExecutionViewAsync(string idOrUuid, CancellationToken ct) => throw new NotSupportedException();
        public Task<ExecutionViewDto> GetExecutionViewAtSeqAsync(string idOrUuid, long atSeq, CancellationToken ct) => throw new NotSupportedException();
        public Task<ExecutionEventsResponseDto> ListEventsAsync(string idOrUuid, long afterSeq, int limit, CancellationToken ct) => throw new NotSupportedException();
        public Task ResumeNodeAsync(string idOrUuid, string nodeId, string? resumeKey, string? idempotencyKey, CommandRequestContext requestContext, CancellationToken ct) => throw new NotSupportedException();
        public Task CancelAsync(string idOrUuid, string? idempotencyKey, CommandRequestContext requestContext, CancellationToken ct) => throw new NotSupportedException();
        public Task PublishEventAsync(string idOrUuid, string eventName, string? idempotencyKey, CommandRequestContext requestContext, CancellationToken ct) => throw new NotSupportedException();
        public Task UpdateProjectionAsync(Guid executionId, CancellationToken ct) => throw new NotSupportedException();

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

    }

    private sealed class FlakyThenStableExecutionService : IExecutionService
    {
        private int _getGraphCalls;
        private readonly string _stableJson;

        public FlakyThenStableExecutionService(string stableJson) => _stableJson = stableJson;

        public int GetGraphJsonCalls => _getGraphCalls;

        public Task<ExecutionResponse> StartAsync(StartExecutionRequest request, string? idempotencyKey, CommandRequestContext requestContext, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<PagedResult<ExecutionResponse>> ListPagedAsync(ExecutionListPageQuery query, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<ExecutionCountsResponse> CountAsync(ExecutionCountFilter filter, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ExecutionResponse> GetExecutionResponseAsync(string idOrUuid, CancellationToken ct) =>
            Task.FromResult(new ExecutionResponse { Status = "Running" });
        public Task EnsureExecutionExistsAsync(Guid executionId, CancellationToken ct) => Task.CompletedTask;
        public Task<ExecutionWaitsResponse> GetExecutionWaitsAsync(string idOrUuid, CancellationToken ct) =>
            Task.FromResult(new ExecutionWaitsResponse());
        public Task<string> GetGraphJsonAsync(string idOrUuid, CancellationToken ct)
        {
            return Task.FromResult(_stableJson);
        }
        public Task<string?> TryGetSnapshotGraphJsonByExecutionIdAsync(Guid executionId, CancellationToken ct)
        {
            _getGraphCalls++;
            if (_getGraphCalls == 1)
                return Task.FromException<string?>(new InvalidOperationException("transient graph failure"));

            return Task.FromResult<string?>(_stableJson);
        }

        public Task<ExecutionGraphProgress?> TryGetGraphProgressByExecutionIdAsync(Guid executionId, CancellationToken ct) =>
            Task.FromResult<ExecutionGraphProgress?>(new ExecutionGraphProgress("Running", GraphUpdatedAt, IsUpToDate: false));

        public Task<ExecutionViewDto> GetExecutionViewAsync(string idOrUuid, CancellationToken ct) => throw new NotSupportedException();
        public Task<ExecutionViewDto> GetExecutionViewAtSeqAsync(string idOrUuid, long atSeq, CancellationToken ct) => throw new NotSupportedException();
        public Task<ExecutionEventsResponseDto> ListEventsAsync(string idOrUuid, long afterSeq, int limit, CancellationToken ct) => throw new NotSupportedException();
        public Task ResumeNodeAsync(string idOrUuid, string nodeId, string? resumeKey, string? idempotencyKey, CommandRequestContext requestContext, CancellationToken ct) => throw new NotSupportedException();
        public Task CancelAsync(string idOrUuid, string? idempotencyKey, CommandRequestContext requestContext, CancellationToken ct) => throw new NotSupportedException();
        public Task PublishEventAsync(string idOrUuid, string eventName, string? idempotencyKey, CommandRequestContext requestContext, CancellationToken ct) => throw new NotSupportedException();
        public Task UpdateProjectionAsync(Guid executionId, CancellationToken ct) => throw new NotSupportedException();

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

    }

    /// <summary>1 回目は例外、2 回目以降は JSON を返し、呼び出し間隔を記録する（SSE の catch 経路の待機時間検証用）。</summary>
    private sealed class FailOnceThenStableWithCallSpacingExecutionService : IExecutionService
    {
        private readonly string _stableJson;
        private int _getGraphCalls;
        private DateTime _previousCallStartedAtUtc;

        public FailOnceThenStableWithCallSpacingExecutionService(string stableJson) => _stableJson = stableJson;

        /// <summary>2 回目以降のグラフ取得呼び出しについて、直前呼び出し開始からの経過時間。</summary>
        public TimeSpan? TimeSincePreviousGetGraphStarted { get; private set; }

        public Task<ExecutionResponse> StartAsync(StartExecutionRequest request, string? idempotencyKey, CommandRequestContext requestContext, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<PagedResult<ExecutionResponse>> ListPagedAsync(ExecutionListPageQuery query, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ExecutionCountsResponse> CountAsync(ExecutionCountFilter filter, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ExecutionResponse> GetExecutionResponseAsync(string idOrUuid, CancellationToken ct) =>
            Task.FromResult(new ExecutionResponse { Status = "Running" });
        public Task EnsureExecutionExistsAsync(Guid executionId, CancellationToken ct) => Task.CompletedTask;
        public Task<ExecutionWaitsResponse> GetExecutionWaitsAsync(string idOrUuid, CancellationToken ct) =>
            Task.FromResult(new ExecutionWaitsResponse());
        public Task<string> GetGraphJsonAsync(string idOrUuid, CancellationToken ct)
        {
            return Task.FromResult(_stableJson);
        }
        public Task<string?> TryGetSnapshotGraphJsonByExecutionIdAsync(Guid executionId, CancellationToken ct)
        {
            var now = DateTime.UtcNow;
            if (_getGraphCalls > 0)
                TimeSincePreviousGetGraphStarted = now - _previousCallStartedAtUtc;

            _previousCallStartedAtUtc = now;
            _getGraphCalls++;
            if (_getGraphCalls == 1)
                return Task.FromException<string?>(new InvalidOperationException("transient graph failure"));

            return Task.FromResult<string?>(_stableJson);
        }

        public Task<ExecutionGraphProgress?> TryGetGraphProgressByExecutionIdAsync(Guid executionId, CancellationToken ct) =>
            Task.FromResult<ExecutionGraphProgress?>(new ExecutionGraphProgress("Running", GraphUpdatedAt, IsUpToDate: false));

        public Task<ExecutionViewDto> GetExecutionViewAsync(string idOrUuid, CancellationToken ct) => throw new NotSupportedException();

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

        public Task UpdateProjectionAsync(Guid executionId, CancellationToken ct) => throw new NotSupportedException();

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

    }

    private sealed class ThrowingExecutionService : IExecutionService
    {
        public Task<ExecutionResponse> StartAsync(StartExecutionRequest request, string? idempotencyKey, CommandRequestContext requestContext, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<PagedResult<ExecutionResponse>> ListPagedAsync(ExecutionListPageQuery query, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<ExecutionCountsResponse> CountAsync(ExecutionCountFilter filter, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ExecutionResponse> GetExecutionResponseAsync(string idOrUuid, CancellationToken ct) =>
            Task.FromResult(new ExecutionResponse { Status = "Running" });
        public Task EnsureExecutionExistsAsync(Guid executionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<ExecutionWaitsResponse> GetExecutionWaitsAsync(string idOrUuid, CancellationToken ct) =>
            Task.FromResult(new ExecutionWaitsResponse());
        public Task<string> GetGraphJsonAsync(string idOrUuid, CancellationToken ct) => Task.FromResult("{\"nodes\":[]}");
        public Task<string?> TryGetSnapshotGraphJsonByExecutionIdAsync(Guid executionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<ExecutionViewDto> GetExecutionViewAsync(string idOrUuid, CancellationToken ct) => throw new NotSupportedException();
        public Task<ExecutionViewDto> GetExecutionViewAtSeqAsync(string idOrUuid, long atSeq, CancellationToken ct) => throw new NotSupportedException();
        public Task<ExecutionEventsResponseDto> ListEventsAsync(string idOrUuid, long afterSeq, int limit, CancellationToken ct) => throw new NotSupportedException();
        public Task ResumeNodeAsync(string idOrUuid, string nodeId, string? resumeKey, string? idempotencyKey, CommandRequestContext requestContext, CancellationToken ct) => throw new NotSupportedException();
        public Task CancelAsync(string idOrUuid, string? idempotencyKey, CommandRequestContext requestContext, CancellationToken ct) => throw new NotSupportedException();
        public Task PublishEventAsync(string idOrUuid, string eventName, string? idempotencyKey, CommandRequestContext requestContext, CancellationToken ct) => throw new NotSupportedException();
        public Task UpdateProjectionAsync(Guid executionId, CancellationToken ct) => throw new NotSupportedException();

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

    }

    private sealed class FakeDisplayIdService : IDisplayIdService
    {
        public Guid? ResolveResult { get; set; }
        public string? GetDisplayIdResult { get; set; }

        public Task<string> AllocateAsync(string kind, Guid uuid, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Guid?> ResolveAsync(string kind, string idOrUuid, CancellationToken ct = default) =>
            Task.FromResult(ResolveResult);

        public Task<string?> GetDisplayIdAsync(string kind, string idOrUuid, CancellationToken ct = default) =>
            Task.FromResult(GetDisplayIdResult);

        public Task<IReadOnlyDictionary<Guid, string>> GetDisplayIdsAsync(string kind, IEnumerable<Guid> resourceIds, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    /// <summary>識別子解決に失敗したとき未検出応答を返して配信ヘッダーを付けない。</summary>
    [Fact]
    public async Task WriteStreamAsync_WhenResolveReturnsNull_Sets404AndReturns()
    {
        // Arrange
        var display = new FakeDisplayIdService { ResolveResult = null };
        var executions = new ThrowingExecutionService();
        var sut = new ExecutionStreamService(executions, display, TimeProvider.System);

        var http = new DefaultHttpContext();
        http.Response.Body = new MemoryStream();

        // Act
        await sut.WriteStreamAsync(http.Response, idOrUuid: "X", CancellationToken.None);

        // Assert
        Assert.Equal(StatusCodes.Status404NotFound, http.Response.StatusCode);
        Assert.Null(http.Response.ContentType);
    }

    /// <summary>取消済みトークンなら即時終了し、配信ヘッダー/本文を書き込まない。</summary>
    [Fact]
    public async Task WriteStreamAsync_WhenCtAlreadyCanceled_ReturnsWithoutHeadersAndBody()
    {
        // Arrange
        var uuid = Guid.NewGuid();
        var display = new FakeDisplayIdService
        {
            ResolveResult = uuid,
            GetDisplayIdResult = "EXEC-1"
        };
        var executions = new ThrowingExecutionService();
        var sut = new ExecutionStreamService(executions, display, TimeProvider.System);

        var http = new DefaultHttpContext();
        var body = new MemoryStream();
        http.Response.Body = body;

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        // Act
        await sut.WriteStreamAsync(http.Response, idOrUuid: "X", cts.Token);

        // Assert
        Assert.Null(http.Response.ContentType);
        Assert.Equal(string.Empty, http.Response.Headers["Cache-Control"].ToString());
        Assert.Equal(string.Empty, http.Response.Headers["Connection"].ToString());
        Assert.Equal(string.Empty, http.Response.Headers["X-Accel-Buffering"].ToString());
        Assert.Equal(0, body.Length);
    }

    /// <summary>グラフ文字列が変化したとき更新イベントを一回だけ書き込む。</summary>
    [Fact]
    public async Task WriteStreamAsync_WhenGraphJsonChanges_WritesGraphUpdatedOnce()
    {
        // Arrange
        var graphJson = "{\"nodes\":[]}";
        var fakeExecutions = new FakeExecutionService(graphJson);
        var display = new FakeDisplayIdService
        {
            ResolveResult = Guid.NewGuid(),
            GetDisplayIdResult = "EXEC-1"
        };

        var sut = new ExecutionStreamService(fakeExecutions, display, TimeProvider.System);

        var http = new DefaultHttpContext();
        http.Response.Body = new MemoryStream();

        using var cts = new CancellationTokenSource();
        cts.CancelAfter(ExecutionStreamService.GraphPollingIntervalMilliseconds - 500); // 1 周目の取得後、次の待機中にキャンセル

        // Act
        await sut.WriteStreamAsync(http.Response, idOrUuid: "X", cts.Token);

        // Assert
        var bodyText = System.Text.Encoding.UTF8.GetString(((MemoryStream)http.Response.Body).ToArray());
        Assert.Contains("GraphUpdated", bodyText);
        Assert.True(fakeExecutions.GetGraphJsonCalls >= 1); // 1 周以上の snapshot 取得
    }

    /// <summary>ホストの停止の合図で、実行が終端でなくても SSE の接続を閉じる（開いたままだと Service API の停止が進まない）。</summary>
    [Fact]
    public async Task GetStream_WhenHostIsStopping_ClosesConnection()
    {
        // Arrange
        var executions = new FakeExecutionService("{\"nodes\":[]}");
        var display = new FakeDisplayIdService { ResolveResult = Guid.NewGuid(), GetDisplayIdResult = "EXEC-1" };
        var http = new DefaultHttpContext();
        http.Response.Body = new MemoryStream();
        var controller = new ExecutionsController(executions, new ExecutionStreamService(executions, display, TimeProvider.System), display)
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
        var lifetime = new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance);
        var stream = controller.GetStream("X", lifetime, CancellationToken.None);
        await Task.Delay(TimeSpan.FromMilliseconds(200));
        var closedBeforeStop = stream.IsCompleted;

        // Act
        lifetime.StopApplication();
        await stream.WaitAsync(TimeSpan.FromSeconds(1));

        // Assert
        Assert.False(closedBeforeStop);
        Assert.True(stream.IsCompletedSuccessfully);
    }

    /// <summary>二周目で内容が同じなら二回目の更新イベントを書き込まない。</summary>
    [Fact]
    public async Task WriteStreamAsync_WhenHashUnchangedOnSecondIteration_DoesNotWriteSecondTime()
    {
        // Arrange
        var graphJson = "{\"nodes\":[{\"nodeId\":\"n1\",\"stateName\":null,\"startedAt\":\"2020-01-01T00:00:00Z\",\"completedAt\":null,\"fact\":null}]}";
        var fakeExecutions = new FakeExecutionService(graphJson);
        var display = new FakeDisplayIdService
        {
            ResolveResult = Guid.NewGuid(),
            GetDisplayIdResult = "EXEC-1"
        };

        var sut = new ExecutionStreamService(fakeExecutions, display, TimeProvider.System);

        var http = new DefaultHttpContext();
        http.Response.Body = new MemoryStream();

        using var cts = new CancellationTokenSource();
        cts.CancelAfter(ExecutionStreamService.GraphPollingIntervalMilliseconds * 2 + 200); // 2 周のポーリング後、次の待機中にキャンセル

        // Act
        await sut.WriteStreamAsync(http.Response, idOrUuid: "X", cts.Token);

        // Assert
        var bodyText = System.Text.Encoding.UTF8.GetString(((MemoryStream)http.Response.Body).ToArray());
        var count = bodyText.Split("GraphUpdated", StringSplitOptions.None).Length - 1;
        Assert.Equal(1, count);
        Assert.Equal(1, fakeExecutions.GetGraphJsonCalls);
        Assert.True(fakeExecutions.GetProgressCalls >= 2);
    }

    /// <summary>表示用識別子がないとき入力識別子を実行識別子として載せる。</summary>
    [Fact]
    public async Task WriteStreamAsync_WhenGetDisplayIdMissing_UsesIdOrUuidAsExecutionId()
    {
        // Arrange
        var graphJson = "{\"nodes\":[]}";
        var fakeExecutions = new FakeExecutionService(graphJson);
        var display = new FakeDisplayIdService
        {
            ResolveResult = Guid.NewGuid(),
            GetDisplayIdResult = null
        };

        var sut = new ExecutionStreamService(fakeExecutions, display, TimeProvider.System);

        var http = new DefaultHttpContext();
        http.Response.Body = new MemoryStream();

        const string idOrUuid = "client-supplied-id";
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(ExecutionStreamService.GraphPollingIntervalMilliseconds - 500);

        // Act
        await sut.WriteStreamAsync(http.Response, idOrUuid: idOrUuid, cts.Token);

        // Assert
        var bodyText = System.Text.Encoding.UTF8.GetString(((MemoryStream)http.Response.Body).ToArray());
        Assert.Contains(idOrUuid, bodyText);
        Assert.Contains("GraphUpdated", bodyText);
    }

    /// <summary>グラフ取得が一度失敗しても再試行後に更新イベントを書き込む。</summary>
    [Fact]
    public async Task WriteStreamAsync_WhenGetGraphJsonFailsOnce_ThenRecovers_AndWritesGraphUpdated()
    {
        // Arrange
        var stableJson = "{\"nodes\":[]}";
        var fakeExecutions = new FlakyThenStableExecutionService(stableJson);
        var display = new FakeDisplayIdService
        {
            ResolveResult = Guid.NewGuid(),
            GetDisplayIdResult = "EXEC-FLAKY"
        };

        var sut = new ExecutionStreamService(fakeExecutions, display, TimeProvider.System);

        var http = new DefaultHttpContext();
        http.Response.Body = new MemoryStream();

        using var cts = new CancellationTokenSource();
        cts.CancelAfter(ExecutionStreamService.GraphPollingIntervalMilliseconds * 2 + 500);

        // Act
        await sut.WriteStreamAsync(http.Response, idOrUuid: "X", cts.Token);

        // Assert
        Assert.True(fakeExecutions.GetGraphJsonCalls >= 2);
        var bodyText = System.Text.Encoding.UTF8.GetString(((MemoryStream)http.Response.Body).ToArray());
        Assert.Contains("GraphUpdated", bodyText);
    }

    /// <summary>グラフ取得が例外のときも、成功時と同じポーリング間隔で再試行する。</summary>
    [Fact]
    public async Task WriteStreamAsync_WhenGetGraphJsonThrowsOnce_WaitsGraphPollingIntervalBeforeRetry()
    {
        // Arrange
        var stableJson = "{\"nodes\":[]}";
        var fakeExecutions = new FailOnceThenStableWithCallSpacingExecutionService(stableJson);
        var display = new FakeDisplayIdService
        {
            ResolveResult = Guid.NewGuid(),
            GetDisplayIdResult = "EXEC-TIMING"
        };

        var sut = new ExecutionStreamService(fakeExecutions, display, TimeProvider.System);

        var http = new DefaultHttpContext();
        http.Response.Body = new MemoryStream();

        using var cts = new CancellationTokenSource();
        cts.CancelAfter(ExecutionStreamService.GraphPollingIntervalMilliseconds * 2 + 500);

        // Act
        await sut.WriteStreamAsync(http.Response, idOrUuid: "X", cts.Token);

        // Assert
        Assert.NotNull(fakeExecutions.TimeSincePreviousGetGraphStarted);
        Assert.True(
            fakeExecutions.TimeSincePreviousGetGraphStarted >= TimeSpan.FromMilliseconds(ExecutionStreamService.GraphPollingIntervalMilliseconds - 150),
            $"Expected spacing >= {ExecutionStreamService.GraphPollingIntervalMilliseconds - 150} ms, was {fakeExecutions.TimeSincePreviousGetGraphStarted!.Value.TotalMilliseconds} ms");
        var bodyText = System.Text.Encoding.UTF8.GetString(((MemoryStream)http.Response.Body).ToArray());
        Assert.Contains("GraphUpdated", bodyText);
    }

    /// <summary>snapshot が見つからない場合は配信を終了し、本文を書き込まない。</summary>
    [Fact]
    public async Task WriteStreamAsync_WhenSnapshotMissing_EndsStreamWithoutWriting()
    {
        // Arrange
        var executions = new FakeExecutionService("{\"nodes\":[]}") { ProgressMissing = true };
        var display = new FakeDisplayIdService
        {
            ResolveResult = Guid.NewGuid(),
            GetDisplayIdResult = "EXEC-1"
        };
        var sut = new ExecutionStreamService(executions, display, TimeProvider.System);
        var http = new DefaultHttpContext();
        var body = new MemoryStream();
        http.Response.Body = body;

        // Act
        await sut.WriteStreamAsync(http.Response, idOrUuid: "X", CancellationToken.None);

        // Assert
        Assert.Equal("text/event-stream", http.Response.ContentType);
        Assert.Equal(1, executions.GetProgressCalls);
        Assert.Equal(0, executions.GetGraphJsonCalls);
        Assert.Equal(0, body.Length);
    }

    /// <summary>実行が終端でグラフが追いついていれば、更新を 1 件書いたあと次の待ちに入らず閉じる。</summary>
    [Fact]
    public async Task WriteStreamAsync_WhenExecutionStatusIsTerminal_EndsStreamImmediatelyAfterFirstUpdate()
    {
        // Arrange
        var graphJson = """
                        {
                          "nodes": [
                            {
                              "nodeId": "start",
                              "completedAt": "2020-01-01T00:00:00Z",
                              "fact": "Completed"
                            },
                            {
                              "nodeId": "end",
                              "completedAt": "2020-01-01T00:00:01Z",
                              "fact": "Completed"
                            }
                          ],
                          "edges": [
                            {
                              "from": "start",
                              "to": "end"
                            }
                          ]
                        }
                        """;
        var executions = new FakeExecutionService(graphJson, new ExecutionGraphProgress("Completed", GraphUpdatedAt, IsUpToDate: true));
        var display = new FakeDisplayIdService
        {
            ResolveResult = Guid.NewGuid(),
            GetDisplayIdResult = "EXEC-TERMINAL"
        };
        var sut = new ExecutionStreamService(executions, display, TimeProvider.System);

        var http = new DefaultHttpContext();
        var body = new MemoryStream();
        http.Response.Body = body;

        // Act
        await sut.WriteStreamAsync(http.Response, idOrUuid: "X", CancellationToken.None);

        // Assert
        var bodyText = System.Text.Encoding.UTF8.GetString(body.ToArray());
        Assert.Contains("GraphUpdated", bodyText);
        Assert.Equal(1, executions.GetGraphJsonCalls);
    }

    /// <summary>ノードが完了していても実行 status が Running なら接続を閉じない。</summary>
    [Fact]
    public async Task WriteStreamAsync_WhenNodesCompletedButExecutionRunning_KeepsStreamOpen()
    {
        // Arrange
        var graphJson = """
                        {
                          "nodes": [
                            { "nodeId": "fork", "fact": "Completed", "completedAt": "2020-01-01T00:00:00Z" },
                            { "nodeId": "decide", "fact": null, "completedAt": null }
                          ]
                        }
                        """;
        var executions = new FakeExecutionService(graphJson);
        var display = new FakeDisplayIdService
        {
            ResolveResult = Guid.NewGuid(),
            GetDisplayIdResult = "EXEC-RUNNING"
        };
        var sut = new ExecutionStreamService(executions, display, TimeProvider.System);
        var http = new DefaultHttpContext();
        http.Response.Body = new MemoryStream();
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(ExecutionStreamService.GraphPollingIntervalMilliseconds + 400);

        // Act
        await sut.WriteStreamAsync(http.Response, idOrUuid: "X", cts.Token);

        // Assert
        Assert.True(executions.GetProgressCalls >= 2);
        Assert.Equal(1, executions.GetGraphJsonCalls);
    }

    /// <summary>UpdatedAt が進んだ周だけ全文を読み、GraphUpdated を追加で 1 件書く。</summary>
    [Fact]
    public async Task WriteStreamAsync_WhenUpdatedAtAdvances_WritesSecondGraphUpdated()
    {
        // Arrange
        var t1 = GraphUpdatedAt;
        var t2 = t1.AddSeconds(1);
        var fakeExecutions = new FakeExecutionService(
            "{\"nodes\":[]}",
            new ExecutionGraphProgress("Running", t1, IsUpToDate: false),
            new ExecutionGraphProgress("Running", t2, IsUpToDate: false));
        var display = new FakeDisplayIdService
        {
            ResolveResult = Guid.NewGuid(),
            GetDisplayIdResult = "EXEC-ADVANCE"
        };
        var sut = new ExecutionStreamService(fakeExecutions, display, TimeProvider.System);
        var http = new DefaultHttpContext();
        http.Response.Body = new MemoryStream();
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(ExecutionStreamService.GraphPollingIntervalMilliseconds + 500);

        // Act
        await sut.WriteStreamAsync(http.Response, idOrUuid: "X", cts.Token);

        // Assert
        var bodyText = System.Text.Encoding.UTF8.GetString(((MemoryStream)http.Response.Body).ToArray());
        var count = bodyText.Split("GraphUpdated", StringSplitOptions.None).Length - 1;
        Assert.Equal(2, count);
        Assert.Equal(2, fakeExecutions.GetGraphJsonCalls);
    }

    /// <summary>投影の進みの読み取りに失敗しても接続を保ち、次の周で 1 回だけ送る。</summary>
    [Fact]
    public async Task WriteStreamAsync_WhenProgressReadThrows_RetriesAndWritesOnce()
    {
        // Arrange
        var fakeExecutions = new FakeExecutionService("{\"nodes\":[]}") { FailProgressCount = 1 };
        var display = new FakeDisplayIdService
        {
            ResolveResult = Guid.NewGuid(),
            GetDisplayIdResult = "EXEC-RETRY"
        };
        var sut = new ExecutionStreamService(fakeExecutions, display, TimeProvider.System);
        var http = new DefaultHttpContext();
        http.Response.Body = new MemoryStream();
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(ExecutionStreamService.GraphPollingIntervalMilliseconds * 2 + 500);

        // Act
        await sut.WriteStreamAsync(http.Response, idOrUuid: "X", cts.Token);

        // Assert
        var bodyText = System.Text.Encoding.UTF8.GetString(((MemoryStream)http.Response.Body).ToArray());
        var count = bodyText.Split("GraphUpdated", StringSplitOptions.None).Length - 1;
        Assert.Equal(1, count);
        Assert.Equal(1, fakeExecutions.GetGraphJsonCalls);
        Assert.True(fakeExecutions.GetProgressCalls >= 3);
    }

    /// <summary>投影の進みを読んだあとグラフの本文が無いときは本文を書かずに閉じる。</summary>
    [Fact]
    public async Task WriteStreamAsync_WhenSnapshotDisappearsAfterStatus_EndsWithoutWriting()
    {
        // Arrange
        var executions = new FakeExecutionService("{\"nodes\":[]}")
        {
            GraphMissing = true
        };
        var display = new FakeDisplayIdService
        {
            ResolveResult = Guid.NewGuid(),
            GetDisplayIdResult = "EXEC-GRAPH-GONE"
        };
        var sut = new ExecutionStreamService(executions, display, TimeProvider.System);
        var http = new DefaultHttpContext();
        var body = new MemoryStream();
        http.Response.Body = body;

        // Act
        await sut.WriteStreamAsync(http.Response, idOrUuid: "X", CancellationToken.None);

        // Assert
        Assert.Equal(1, executions.GetProgressCalls);
        Assert.Equal(1, executions.GetGraphJsonCalls);
        Assert.Equal(0, body.Length);
    }

    /// <summary>投影の進みの読み取りがクライアント切断で取消されたときは接続を閉じる。</summary>
    [Fact]
    public async Task WriteStreamAsync_WhenProgressReadCanceled_EndsStream()
    {
        // Arrange
        var executions = new FakeExecutionService("{\"nodes\":[]}")
        {
            CancelOnProgress = true
        };
        var display = new FakeDisplayIdService
        {
            ResolveResult = Guid.NewGuid(),
            GetDisplayIdResult = "EXEC-CANCEL-UPDATED"
        };
        var sut = new ExecutionStreamService(executions, display, TimeProvider.System);
        var http = new DefaultHttpContext();
        http.Response.Body = new MemoryStream();
        using var aborted = new CancellationTokenSource();
        await aborted.CancelAsync();
        http.RequestAborted = aborted.Token;

        // Act
        await sut.WriteStreamAsync(http.Response, idOrUuid: "X", CancellationToken.None);

        // Assert
        Assert.Equal(0, executions.GetGraphJsonCalls);
        Assert.Equal(0, http.Response.Body.Length);
    }

    /// <summary>グラフ送信前に切断されたときは GraphUpdated を書かずに閉じる。</summary>
    [Fact]
    public async Task WriteStreamAsync_WhenCanceledBeforeGraphWrite_EndsWithoutGraphUpdated()
    {
        // Arrange
        using var cts = new CancellationTokenSource();
        var executions = new FakeExecutionService("{\"nodes\":[]}")
        {
            OnBeforeReturnGraph = () => cts.Cancel()
        };
        var display = new FakeDisplayIdService
        {
            ResolveResult = Guid.NewGuid(),
            GetDisplayIdResult = "EXEC-CANCEL-WRITE"
        };
        var sut = new ExecutionStreamService(executions, display, TimeProvider.System);
        var http = new DefaultHttpContext();
        http.Response.Body = new MemoryStream();

        // Act
        await sut.WriteStreamAsync(http.Response, idOrUuid: "X", cts.Token);

        // Assert
        var bodyText = System.Text.Encoding.UTF8.GetString(((MemoryStream)http.Response.Body).ToArray());
        Assert.DoesNotContain("GraphUpdated", bodyText);
        Assert.Equal(1, executions.GetGraphJsonCalls);
    }

    /// <summary>終端でもグラフが追いついていなければ閉じず、追いついたら最終のグラフを送って閉じる。</summary>
    [Fact]
    public async Task WriteStreamAsync_WhenTerminalButGraphLags_ClosesAfterFinalGraph()
    {
        // Arrange
        var executions = new FakeExecutionService(
            "{\"nodes\":[]}",
            new ExecutionGraphProgress("Completed", GraphUpdatedAt, IsUpToDate: false),
            new ExecutionGraphProgress("Completed", GraphUpdatedAt, IsUpToDate: false),
            new ExecutionGraphProgress("Completed", GraphUpdatedAt.AddSeconds(1), IsUpToDate: true));

        // Act
        var (updates, elapsed) = await RunToCloseAsync(executions);

        // Assert
        Assert.Equal(2, updates);
        Assert.Equal(TimeSpan.FromMilliseconds(2 * ExecutionStreamService.GraphPollingIntervalMilliseconds), elapsed);
    }

    /// <summary>グラフの内容が変わらないまま終端になっても、閉じる前に GraphUpdated を 1 回送る（受け手が終端を読み直せるように）。</summary>
    [Fact]
    public async Task WriteStreamAsync_WhenTerminalWithUnchangedGraph_WritesOnceBeforeClosing()
    {
        // Arrange
        var executions = new FakeExecutionService(
            "{\"nodes\":[]}",
            new ExecutionGraphProgress("Running", GraphUpdatedAt, IsUpToDate: true),
            new ExecutionGraphProgress("Completed", GraphUpdatedAt, IsUpToDate: true));

        // Act
        var (updates, _) = await RunToCloseAsync(executions);

        // Assert
        Assert.Equal(2, updates);
    }

    /// <summary>終端のままグラフが追いつかなければ、終端を見てから 2 分で閉じる。その間、同じ状態は送り直さない。</summary>
    [Fact]
    public async Task WriteStreamAsync_WhenGraphNeverCatchesUp_ClosesAfterGrace()
    {
        // Arrange
        var executions = new FakeExecutionService(
            "{\"nodes\":[]}",
            new ExecutionGraphProgress("Failed", GraphUpdatedAt, IsUpToDate: false));

        // Act
        var (updates, elapsed) = await RunToCloseAsync(executions);

        // Assert
        Assert.Equal(1, updates);
        Assert.Equal(TimeSpan.FromMinutes(2), elapsed);
    }

    /// <summary>待たずに進む時計で、接続が閉じるまで流す。</summary>
    /// <returns>送った GraphUpdated の件数と、閉じるまでに時計が進んだ長さ。</returns>
    private static async Task<(int Updates, TimeSpan Elapsed)> RunToCloseAsync(FakeExecutionService executions)
    {
        var clock = new SkippingClock();
        var display = new FakeDisplayIdService { ResolveResult = Guid.NewGuid(), GetDisplayIdResult = "EXEC-1" };
        var http = new DefaultHttpContext();
        using var body = new MemoryStream();
        http.Response.Body = body;

        await new ExecutionStreamService(executions, display, clock)
            .WriteStreamAsync(http.Response, "X", CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));

        var text = System.Text.Encoding.UTF8.GetString(body.ToArray());
        return (text.Split("GraphUpdated", StringSplitOptions.None).Length - 1, clock.Elapsed);
    }

    /// <summary>タイマーを作ると、その長さだけ時計を進めてすぐに発火する時計。</summary>
    private sealed class SkippingClock : TimeProvider
    {
        public TimeSpan Elapsed { get; private set; }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Elapsed.Ticks;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Elapsed += dueTime;
            return System.CreateTimer(callback, state, TimeSpan.Zero, period);
        }
    }
}
