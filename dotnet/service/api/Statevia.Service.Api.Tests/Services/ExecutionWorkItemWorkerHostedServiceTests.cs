using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Statevia.Core.Application.Contracts.Auditing;
using Statevia.Core.Application.Contracts.Limits;
using Statevia.Core.Application.Services;
using Statevia.Core.Engine.Abstractions;
using Statevia.Infrastructure.Persistence;
using Statevia.Runtime.Configuration;
using Statevia.Runtime.Observability;
using Statevia.Runtime.Services;
using Statevia.Service.Api.Tests.Infrastructure;
using System.Reflection;
using System.Text.Json;

namespace Statevia.Service.Api.Tests.Services;

/// <summary>ExecutionWorkItemWorkerHostedService の単体テスト（Runtime カバレッジ用）。</summary>
public sealed class ExecutionWorkItemWorkerHostedServiceTests
{
    /// <summary>空 claim のときポーリング待機へ入る。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenClaimEmpty_PollsWithoutProcessing()
    {
        // Arrange
        var queue = new FakeWorkerQueue();
        await using var provider = BuildProvider(queue, new RecordingExecutionService(), new StubPlatformDataAccess());
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        var sut = CreateSut(provider);

        // Act
        await sut.StartAsync(cts.Token);
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(180), CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            // テスト側待機キャンセルは無視する。
        }

        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.True(queue.ClaimCallCount >= 1);
        Assert.Equal(0, queue.CompleteCallCount);
    }

    /// <summary>Start work item を claim すると ExecuteQueuedStart と Complete が呼ばれる。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenStartWorkItemClaimed_CompletesAfterQueuedStart()
    {
        // Arrange
        var executionId = Guid.Parse("10101010-1010-1010-1010-101010101010");
        var workItemId = Guid.Parse("20202020-2020-2020-2020-202020202020");
        using var inputDoc = JsonDocument.Parse("{}");
        var payload = JsonSerializer.Serialize(
            new ExecutionStartWorkItemPayload(
                executionId,
                new StartExecutionRequest { DefinitionId = "d1", Input = inputDoc.RootElement }),
            ExecutionWorkItemPayloadJson.Options);
        var item = new ExecutionWorkItemRow
        {
            WorkItemId = workItemId,
            ExecutionId = executionId,
            Kind = ExecutionWorkItemKinds.Start,
            Payload = payload,
            AvailableAt = DateTime.UtcNow,
            Attempts = 0,
            CreatedAt = DateTime.UtcNow
        };
        var queue = new FakeWorkerQueue { ItemsToClaim = [item] };
        var executions = new RecordingExecutionService { BeginGenerationToReturn = 3 };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var sut = CreateSut(provider);

        // Act
        await sut.StartAsync(cts.Token);
        await WaitUntilAsync(
            () => queue.CompleteCallCount > 0 && executions.EndOwnedSessionCalls > 0,
            TimeSpan.FromSeconds(1.5));
        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal(1, executions.ExecuteQueuedStartCalls);
        Assert.Equal(1, executions.BeginOwnedSessionCalls);
        Assert.Equal(1, executions.AwaitLocalLoadCalls);
        Assert.Equal(1, executions.EndOwnedSessionCalls);
        Assert.Equal(1, queue.CompleteCallCount);
    }

    /// <summary>Fork の枝の Start work item では、payload の枝の開始指定を ExecuteQueuedStart へ渡す。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenForkBranchStartClaimed_PassesForkBranchToQueuedStart()
    {
        // Arrange
        var executionId = Guid.Parse("10101010-1010-1010-1010-101010101011");
        using var inputDoc = JsonDocument.Parse("""{"url":"https://pay.example"}""");
        using var workflowInputDoc = JsonDocument.Parse("""{"orderId":"o-1"}""");
        var payload = JsonSerializer.Serialize(
            new ExecutionStartWorkItemPayload(
                executionId,
                new StartExecutionRequest { DefinitionId = "d1", Input = inputDoc.RootElement, InitialState = "A" },
                new ForkBranchStartPayload(workflowInputDoc.RootElement, null, null, null)),
            ExecutionWorkItemPayloadJson.Options);
        var item = new ExecutionWorkItemRow
        {
            WorkItemId = Guid.Parse("20202020-2020-2020-2020-202020202021"),
            ExecutionId = executionId,
            Kind = ExecutionWorkItemKinds.Start,
            Payload = payload,
            AvailableAt = DateTime.UtcNow,
            Attempts = 0,
            CreatedAt = DateTime.UtcNow
        };
        var queue = new FakeWorkerQueue { ItemsToClaim = [item] };
        var executions = new RecordingExecutionService { BeginGenerationToReturn = 3 };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var sut = CreateSut(provider);

        // Act
        await sut.StartAsync(cts.Token);
        await WaitUntilAsync(() => queue.CompleteCallCount > 0, TimeSpan.FromSeconds(1.5));
        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.NotNull(executions.LastQueuedStartForkBranch);
        Assert.Equal("o-1", executions.LastQueuedStartForkBranch.WorkflowInput!.Value.GetProperty("orderId").GetString());
    }

    /// <summary>テナントが無い work item は Complete してスキップする。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenTenantMissing_CompletesWithoutSession()
    {
        // Arrange
        var executionId = Guid.Parse("30303030-3030-3030-3030-303030303030");
        var workItemId = Guid.Parse("40404040-4040-4040-4040-404040404040");
        var item = new ExecutionWorkItemRow
        {
            WorkItemId = workItemId,
            ExecutionId = executionId,
            Kind = ExecutionWorkItemKinds.Cancel,
            Payload = "{}",
            AvailableAt = DateTime.UtcNow,
            Attempts = 0,
            CreatedAt = DateTime.UtcNow
        };
        var queue = new FakeWorkerQueue { ItemsToClaim = [item] };
        var executions = new RecordingExecutionService();
        await using var provider = BuildProvider(
            queue,
            executions,
            new StubPlatformDataAccess { TenantToReturn = null });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var sut = CreateSut(provider);

        // Act
        await sut.StartAsync(cts.Token);
        await WaitUntilAsync(() => queue.CompleteCallCount > 0, TimeSpan.FromSeconds(1.5));
        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal(1, queue.CompleteCallCount);
        Assert.Equal(0, executions.BeginOwnedSessionCalls);
        Assert.Equal(0, executions.CancelCalls);
    }

    /// <summary>ownership 獲得失敗時は Release する。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenOwnershipAcquireFails_ReleasesWorkItem()
    {
        // Arrange
        var executionId = Guid.Parse("50505050-5050-5050-5050-505050505050");
        var workItemId = Guid.Parse("60606060-6060-6060-6060-606060606060");
        var item = new ExecutionWorkItemRow
        {
            WorkItemId = workItemId,
            ExecutionId = executionId,
            Kind = ExecutionWorkItemKinds.Cancel,
            Payload = "{}",
            AvailableAt = DateTime.UtcNow,
            Attempts = 0,
            CreatedAt = DateTime.UtcNow
        };
        var queue = new FakeWorkerQueue { ItemsToClaim = [item] };
        var executions = new RecordingExecutionService { BeginGenerationToReturn = null };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var sut = CreateSut(provider);

        // Act
        await sut.StartAsync(cts.Token);
        await WaitUntilAsync(() => queue.ReleaseCallCount > 0, TimeSpan.FromSeconds(1.5));
        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal(1, queue.ReleaseCallCount);
        Assert.Equal(0, queue.CompleteCallCount);
        Assert.Equal(0, executions.CancelCalls);
    }

    /// <summary>queued Start の Restore 不能は Failed 投影と Complete する。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenQueuedStartRestoreFails_CompletesAndMarksFailed()
    {
        // Arrange
        var executionId = Guid.Parse("51515151-5151-5151-5151-515151515151");
        var workItemId = Guid.Parse("61616161-6161-6161-6161-616161616161");
        using var inputDoc = JsonDocument.Parse("{}");
        var payload = JsonSerializer.Serialize(
            new ExecutionStartWorkItemPayload(
                executionId,
                new StartExecutionRequest { DefinitionId = "d1", Input = inputDoc.RootElement }),
            ExecutionWorkItemPayloadJson.Options);
        var item = new ExecutionWorkItemRow
        {
            WorkItemId = workItemId,
            ExecutionId = executionId,
            Kind = ExecutionWorkItemKinds.Start,
            Payload = payload,
            AvailableAt = DateTime.UtcNow,
            Attempts = 1,
            CreatedAt = DateTime.UtcNow
        };
        var queue = new FakeWorkerQueue { ItemsToClaim = [item] };
        var executions = new RecordingExecutionService
        {
            BeginGenerationToReturn = 3,
            ExecuteQueuedStartException = new InvalidOperationException(
                WorkItemFailureClassifier.StoredDefinitionVersionInvalidMessage)
        };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var sut = CreateSut(provider);

        // Act
        await sut.StartAsync(cts.Token);
        await WaitUntilAsync(() => queue.CompleteCallCount > 0, TimeSpan.FromSeconds(1.5));
        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal(1, queue.CompleteCallCount);
        Assert.Equal(0, queue.ReleaseCallCount);
        Assert.Equal([NodeFailureCodes.ExecutionRestoreFailed], executions.EndedFailureCodes);
    }

    /// <summary>未分類の例外で試行の上限に達した Resume は、実行を execution.restore_limit_exceeded で終えて Complete する。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenResumeReachesMaxAttempts_EndsExecutionAndCompletes()
    {
        // Arrange
        var executionId = Guid.Parse("71717171-7171-7171-7171-717171717171");
        var workItemId = Guid.Parse("81818181-8181-8181-8181-818181818181");
        var payload = JsonSerializer.Serialize(
            new ExecutionResumeWorkItemPayload(ExecutionResumeWorkItemModes.Recovery),
            ExecutionWorkItemPayloadJson.Options);
        var item = new ExecutionWorkItemRow
        {
            WorkItemId = workItemId,
            ExecutionId = executionId,
            Kind = ExecutionWorkItemKinds.Resume,
            Payload = payload,
            AvailableAt = DateTime.UtcNow,
            Attempts = 20,
            CreatedAt = DateTime.UtcNow
        };
        var queue = new FakeWorkerQueue { ItemsToClaim = [item] };
        var executions = new RecordingExecutionService
        {
            BeginGenerationToReturn = 1,
            RecoverException = new InvalidOperationException("transient host error")
        };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var sut = CreateSut(provider, new WorkerRuntimeOptions { MaxAttempts = 20 });

        // Act
        await sut.StartAsync(cts.Token);
        await WaitUntilAsync(() => queue.CompleteCallCount > 0, TimeSpan.FromSeconds(1.5));
        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal(1, queue.CompleteCallCount);
        Assert.Equal(0, queue.ReleaseCallCount);
        Assert.Equal([NodeFailureCodes.ExecutionRestoreLimitExceeded], executions.EndedFailureCodes);
    }

    /// <summary>Checkpoint の形式の版が新しければ、試行の上限でも実行を終わらせず、新しい Worker に任せるために数えずに戻す。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenCheckpointNeedsNewerWorker_ReleasesWithoutCounting()
    {
        // Arrange
        var item = NewStartItem();
        item.Attempts = 20;
        var queue = new FakeWorkerQueue { ItemsToClaim = [item] };
        var executions = new RecordingExecutionService { ExecuteQueuedStartException = new CheckpointVersionNewerException() };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());

        // Act
        await RunUntilReleasedAsync(provider, queue);

        // Assert
        AssertReleasedWithoutFailing(queue, executions);
    }

    /// <summary>復元できない実行への Cancel は、実行を Cancelled にし、監査イベントを足すために数えずに戻す。既に終端なら、繰り返さずに Complete する。</summary>
    /// <param name="ended">この呼び出しで終端にできたか。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_WhenCancelCannotRestore_EndsAsCancelled(bool ended)
    {
        // Arrange
        var queue = new FakeWorkerQueue { ItemsToClaim = [NewCancelItem(Guid.NewGuid())] };
        var executions = new RecordingExecutionService
        {
            CancelException = new CheckpointInvalidException(),
            EndUnrecoverableResult = ended
        };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        var sut = CreateSut(provider);

        // Act
        await sut.StartAsync(CancellationToken.None);
        await WaitUntilAsync(
            () => queue.ReleaseWithoutCountingAttemptCallCount + queue.CompleteCallCount > 0,
            TimeSpan.FromSeconds(5));
        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal([null], executions.EndedFailureCodes);
        Assert.Equal(ended ? (1, 0) : (0, 1), (queue.ReleaseWithoutCountingAttemptCallCount, queue.CompleteCallCount));
    }

    /// <summary>
    /// 回復の処理が所有を失った例外を投げたら、試行の上限でも失敗に数えず Failed にもせず、ローカルの所有を捨てて work item を数えずに戻す。
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_WhenOwnershipLost_AbandonsSessionAndReleasesWithoutCounting()
    {
        // Arrange
        var executionId = Guid.Parse("72727272-7272-7272-7272-727272727272");
        var workItemId = Guid.Parse("82828282-8282-8282-8282-828282828282");
        var payload = JsonSerializer.Serialize(
            new ExecutionResumeWorkItemPayload(ExecutionResumeWorkItemModes.Recovery),
            ExecutionWorkItemPayloadJson.Options);
        var item = new ExecutionWorkItemRow
        {
            WorkItemId = workItemId,
            ExecutionId = executionId,
            Kind = ExecutionWorkItemKinds.Resume,
            Payload = payload,
            AvailableAt = DateTime.UtcNow,
            Attempts = 20,
            CreatedAt = DateTime.UtcNow
        };
        var queue = new FakeWorkerQueue { ItemsToClaim = [item] };
        var executions = new RecordingExecutionService
        {
            BeginGenerationToReturn = 1,
            RecoverException = new ExecutionOwnershipLostException()
        };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var sut = CreateSut(provider, new WorkerRuntimeOptions { MaxAttempts = 20 });

        // Act
        await sut.StartAsync(cts.Token);
        await WaitUntilAsync(() => queue.ReleaseWithoutCountingAttemptCallCount > 0, TimeSpan.FromSeconds(1.5));
        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal(1, queue.ReleaseWithoutCountingAttemptCallCount);
        Assert.Equal(0, queue.CompleteCallCount);
        Assert.Equal(1, executions.AbandonCalls);
        Assert.Equal(0, executions.EndOwnedSessionCalls);
        Assert.Empty(executions.EndedFailureCodes);
    }

    /// <summary>
    /// ステップを保存できずに Engine が打ち切られたら、処理が例外で終わったかによらず、ローカルだけを捨てて、work item も所有も手放さない
    /// （lease が切れた後に、突然の停止と同じ経路で引き継がせる）。
    /// </summary>
    /// <param name="processingThrows">処理の途中で例外になったなら true。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_WhenStepSaveFailed_AbandonsLocallyAndKeepsWorkItemAndOwnership(bool processingThrows)
    {
        // Arrange
        var item = new ExecutionWorkItemRow
        {
            WorkItemId = Guid.Parse("83838383-8383-8383-8383-838383838383"),
            ExecutionId = Guid.Parse("73737373-7373-7373-7373-737373737373"),
            Kind = ExecutionWorkItemKinds.Resume,
            Payload = JsonSerializer.Serialize(
                new ExecutionResumeWorkItemPayload(ExecutionResumeWorkItemModes.Recovery),
                ExecutionWorkItemPayloadJson.Options),
            AvailableAt = DateTime.UtcNow,
            Attempts = 20,
            CreatedAt = DateTime.UtcNow
        };
        var queue = new FakeWorkerQueue { ItemsToClaim = [item] };
        var executions = new RecordingExecutionService
        {
            BeginGenerationToReturn = 1,
            StepSaveFailed = true,
            RecoverException = processingThrows ? new InvalidOperationException("the engine is no longer loaded") : null
        };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var sut = CreateSut(provider, new WorkerRuntimeOptions { MaxAttempts = 20 });

        // Act
        await sut.StartAsync(cts.Token);
        await WaitUntilAsync(() => executions.AbandonCalls > 0, TimeSpan.FromSeconds(1.5));
        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal(1, executions.AbandonCalls);
        Assert.Equal(0, executions.EndOwnedSessionCalls);
        Assert.Equal(0, queue.CompleteCallCount);
        Assert.Equal(0, queue.ReleaseWithoutCountingAttemptCallCount);
        Assert.Equal(0, queue.ReleaseCallCount);
        Assert.Empty(executions.EndedFailureCodes);
    }

    /// <summary>
    /// 失敗を記録するときに所有を失っていたら、work item を Complete せず、試行に数えずに戻し、ローカルの所有を捨てる。
    /// 恒久の失敗と試行の上限のどちらでも同じに扱う。
    /// </summary>
    /// <param name="permanent">恒久の失敗なら true。未分類の例外で試行の上限に達したなら false。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_WhenOwnershipLostWhileMarkingFailure_ReleasesWithoutCounting(bool permanent)
    {
        // Arrange
        var item = NewStartItem();
        item.Attempts = 20;
        var queue = new FakeWorkerQueue { ItemsToClaim = [item] };
        var executions = new RecordingExecutionService
        {
            ExecuteQueuedStartException = new InvalidOperationException(
                permanent ? WorkItemFailureClassifier.StoredDefinitionVersionInvalidMessage : "transient host error"),
            MarkFailureException = new ExecutionOwnershipLostException()
        };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        var sut = CreateSut(provider, new WorkerRuntimeOptions { MaxAttempts = 20 });

        // Act
        await sut.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => queue.ReleaseWithoutCountingAttemptCallCount > 0, TimeSpan.FromSeconds(5));
        await sut.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Single(executions.EndedFailureCodes);
        Assert.Equal(1, queue.ReleaseWithoutCountingAttemptCallCount);
        Assert.Equal(0, queue.CompleteCallCount);
        Assert.Equal(1, executions.AbandonCalls);
        Assert.Equal(0, executions.EndOwnedSessionCalls);
    }

    /// <summary>
    /// 載せている実行への Cancel が、所有の喪失かほかの例外で適用できなければ、試行の上限でも Cancel の work item を Complete せず、試行に数えずに戻す。
    /// </summary>
    /// <param name="losesOwnership">所有の喪失なら true。ほかの例外なら false。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_WhenLocalCancelFails_ReleasesCancelWithoutCounting(bool losesOwnership)
    {
        // Arrange
        var start = NewStartItem();
        var queue = new FakeWorkerQueue { ItemsToClaim = [start] };
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executions = new RecordingExecutionService
        {
            AwaitLocalLoadGate = gate,
            CancelException = losesOwnership ? new ExecutionOwnershipLostException() : new InvalidOperationException("db is down")
        };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        var sut = CreateSut(provider, new WorkerRuntimeOptions { MaxAttempts = 20 });
        await sut.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => executions.ConcurrentAwaitLocalLoad == 1, TimeSpan.FromSeconds(5));
        var cancel = NewCancelItem(start.ExecutionId);
        cancel.Attempts = 20;

        // Act
        queue.ItemsToClaim = [start, cancel];
        await WaitUntilAsync(
            () => queue.ReleaseWithoutCountingAttemptCallCount > 0 || queue.CompleteCallCount > 0,
            TimeSpan.FromSeconds(5));
        var completedBeforeStartFinished = queue.CompleteCallCount;
        gate.SetResult();
        await sut.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(0, completedBeforeStartFinished);
        Assert.Equal(1, queue.ReleaseWithoutCountingAttemptCallCount);
    }

    /// <summary>
    /// 載せている実行への Cancel で、テナントの解決が例外になったら、試行の上限でも Cancel を適用せずに Complete せず、試行に数えずに戻す（要件2.2）。
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_WhenLocalCancelTenantLookupThrows_ReleasesCancelWithoutCounting()
    {
        // Arrange
        var start = NewStartItem();
        var queue = new FakeWorkerQueue { ItemsToClaim = [start] };
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executions = new RecordingExecutionService { AwaitLocalLoadGate = gate };
        var platformData = new StubPlatformDataAccess();
        await using var provider = BuildProvider(queue, executions, platformData);
        var sut = CreateSut(provider, new WorkerRuntimeOptions { MaxAttempts = 20 });
        await sut.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => executions.ConcurrentAwaitLocalLoad == 1, TimeSpan.FromSeconds(5));
        var cancel = NewCancelItem(start.ExecutionId);
        cancel.Attempts = 20;
        platformData.FindTenantException = new InvalidOperationException("db is down");

        // Act
        queue.ItemsToClaim = [start, cancel];
        await WaitUntilAsync(
            () => queue.ReleaseWithoutCountingAttemptCallCount > 0 || queue.CompleteCallCount > 0,
            TimeSpan.FromSeconds(5));
        var completedBeforeStartFinished = queue.CompleteCallCount;
        var cancelCallsBeforeStartFinished = executions.CancelCalls;
        gate.SetResult();
        await sut.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(0, completedBeforeStartFinished);
        Assert.Equal(0, cancelCallsBeforeStartFinished);
        Assert.True(queue.ReleaseWithoutCountingAttemptCallCount >= 1);
    }

    /// <summary>割り込まれた側の 2 回目の Cancel で所有を失っていたら、Start の work item を試行に数えずに戻し、ローカルの所有を捨てる。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenInterruptedCancelLosesOwnership_ReleasesWithoutCounting()
    {
        // Arrange
        var start = NewStartItem();
        var queue = new FakeWorkerQueue { ItemsToClaim = [start] };
        var executions = new RecordingExecutionService
        {
            AwaitLocalLoadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            CancelExceptionAfterFirst = new ExecutionOwnershipLostException()
        };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        var sut = CreateSut(provider);
        await sut.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => executions.ConcurrentAwaitLocalLoad == 1, TimeSpan.FromSeconds(5));

        // Act
        queue.ItemsToClaim = [start, NewCancelItem(start.ExecutionId)];
        await WaitUntilAsync(() => queue.ReleaseWithoutCountingAttemptCallCount > 0, TimeSpan.FromSeconds(5));
        await sut.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        // Assert: Complete されたのは Cancel の work item だけ。
        Assert.Equal(2, executions.CancelCalls);
        Assert.Equal(1, queue.CompleteCallCount);
        Assert.Equal(1, queue.ReleaseWithoutCountingAttemptCallCount);
        Assert.Equal(1, executions.AbandonCalls);
        Assert.Equal(0, executions.EndOwnedSessionCalls);
    }

    /// <summary>試行の上限の失敗は、テナントの文脈を設定し直してから記録する（文脈が無いと記録の処理が失敗し、Complete に届かない）。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenAttemptLimitReached_MarksWithinTenantContext()
    {
        // Arrange
        var item = new ExecutionWorkItemRow
        {
            WorkItemId = Guid.Parse("b2b2b2b2-b2b2-b2b2-b2b2-b2b2b2b2b2b2"),
            ExecutionId = Guid.Parse("c3c3c3c3-c3c3-c3c3-c3c3-c3c3c3c3c3c3"),
            Kind = ExecutionWorkItemKinds.Resume,
            Payload = JsonSerializer.Serialize(
                new ExecutionResumeWorkItemPayload(ExecutionResumeWorkItemModes.Recovery),
                ExecutionWorkItemPayloadJson.Options),
            AvailableAt = DateTime.UtcNow,
            Attempts = 20,
            CreatedAt = DateTime.UtcNow
        };
        var queue = new FakeWorkerQueue { ItemsToClaim = [item] };
        var tenantContext = new SettableTenantContextAccessor();
        var executions = new RecordingExecutionService
        {
            BeginGenerationToReturn = 1,
            RecoverException = new InvalidOperationException("transient host error"),
            TenantContext = tenantContext
        };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess(), tenantContext);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var sut = CreateSut(provider, new WorkerRuntimeOptions { MaxAttempts = 20 });

        // Act
        await sut.StartAsync(cts.Token);
        await WaitUntilAsync(() => queue.CompleteCallCount > 0, TimeSpan.FromSeconds(1.5));
        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal([TestTenantIds.T1TenantId], executions.MarkTenantIds.ToArray());
        Assert.Null(tenantContext.TenantId);
    }

    /// <summary>Resume の恒久 Restore 失敗は載荷済みでも Failed にする。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenResumePermanentRestoreFails_MarksFailed()
    {
        // Arrange
        var executionId = Guid.Parse("91919191-9191-9191-9191-919191919191");
        var workItemId = Guid.Parse("a1a1a1a1-a1a1-a1a1-a1a1-a1a1a1a1a1a1");
        var payload = JsonSerializer.Serialize(
            new ExecutionResumeWorkItemPayload(ExecutionResumeWorkItemModes.Recovery),
            ExecutionWorkItemPayloadJson.Options);
        var item = new ExecutionWorkItemRow
        {
            WorkItemId = workItemId,
            ExecutionId = executionId,
            Kind = ExecutionWorkItemKinds.Resume,
            Payload = payload,
            AvailableAt = DateTime.UtcNow,
            Attempts = 1,
            CreatedAt = DateTime.UtcNow
        };
        var queue = new FakeWorkerQueue { ItemsToClaim = [item] };
        var executions = new RecordingExecutionService
        {
            BeginGenerationToReturn = 1,
            RecoverException = new InvalidOperationException(
                WorkItemFailureClassifier.StoredDefinitionVersionInvalidMessage)
        };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var sut = CreateSut(provider);

        // Act
        await sut.StartAsync(cts.Token);
        await WaitUntilAsync(() => queue.CompleteCallCount > 0, TimeSpan.FromSeconds(1.5));
        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal(1, queue.CompleteCallCount);
        Assert.Equal(0, queue.ReleaseCallCount);
        Assert.Equal([NodeFailureCodes.ExecutionRestoreFailed], executions.EndedFailureCodes);
    }

    /// <summary>所有獲得失敗は試行上限でも Release し、Failed にしない。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenOwnershipMissAtMaxAttempts_ReleasesWithoutFailed()
    {
        // Arrange
        var executionId = Guid.Parse("12121212-1212-1212-1212-121212121212");
        var workItemId = Guid.Parse("13131313-1313-1313-1313-131313131313");
        var item = new ExecutionWorkItemRow
        {
            WorkItemId = workItemId,
            ExecutionId = executionId,
            Kind = ExecutionWorkItemKinds.Start,
            Payload = "{}",
            AvailableAt = DateTime.UtcNow,
            Attempts = 20,
            CreatedAt = DateTime.UtcNow
        };
        var queue = new FakeWorkerQueue { ItemsToClaim = [item] };
        var executions = new RecordingExecutionService { BeginGenerationToReturn = null };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var sut = CreateSut(provider, new WorkerRuntimeOptions { MaxAttempts = 20 });

        // Act
        await sut.StartAsync(cts.Token);
        await WaitUntilAsync(() => queue.ReleaseCallCount > 0, TimeSpan.FromSeconds(1.5));
        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.True(queue.ReleaseWithoutCountingAttemptCallCount >= 1);
        Assert.True(queue.ReleaseCallCount >= 1);
        Assert.Equal(0, queue.CompleteCallCount);
        Assert.Empty(executions.EndedFailureCodes);
    }

    /// <summary>
    /// 所有を取る前（所有の獲得）の例外は、試行の上限に達していても、実行を終わらせず、Complete もせずに数えずに戻す（要件2.2）。
    /// </summary>
    /// <param name="kind">work item の種類。</param>
    [Theory]
    [InlineData(ExecutionWorkItemKinds.Start)]
    [InlineData(ExecutionWorkItemKinds.Resume)]
    [InlineData(ExecutionWorkItemKinds.Cancel)]
    public async Task ExecuteAsync_WhenOwnershipAcquireThrowsAtMaxAttempts_ReleasesWithoutCounting(string kind)
    {
        // Arrange
        var queue = new FakeWorkerQueue { ItemsToClaim = [CreateItemAtMaxAttempts(kind)] };
        var executions = new RecordingExecutionService
        {
            BeginOwnedSessionException = new InvalidOperationException("db is down")
        };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());

        // Act
        await RunUntilReleasedAsync(provider, queue);

        // Assert
        AssertReleasedWithoutFailing(queue, executions);
    }

    /// <summary>テナントの解決の例外も、所有を取る前の例外として、試行の上限でも数えずに戻す（要件2.2）。</summary>
    /// <param name="kind">work item の種類。</param>
    [Theory]
    [InlineData(ExecutionWorkItemKinds.Start)]
    [InlineData(ExecutionWorkItemKinds.Resume)]
    [InlineData(ExecutionWorkItemKinds.Cancel)]
    public async Task ExecuteAsync_WhenTenantLookupThrowsAtMaxAttempts_ReleasesWithoutCounting(string kind)
    {
        // Arrange
        var queue = new FakeWorkerQueue { ItemsToClaim = [CreateItemAtMaxAttempts(kind)] };
        var executions = new RecordingExecutionService();
        var platformData = new StubPlatformDataAccess
        {
            FindTenantException = new InvalidOperationException("db is down")
        };
        await using var provider = BuildProvider(queue, executions, platformData);

        // Act
        await RunUntilReleasedAsync(provider, queue);

        // Assert
        AssertReleasedWithoutFailing(queue, executions);
        Assert.Equal(0, executions.BeginOwnedSessionCalls);
    }

    /// <summary>試行の上限に達した work item を作る。</summary>
    private static ExecutionWorkItemRow CreateItemAtMaxAttempts(string kind) =>
        new()
        {
            WorkItemId = Guid.NewGuid(),
            ExecutionId = Guid.NewGuid(),
            Kind = kind,
            Payload = "{}",
            AvailableAt = DateTime.UtcNow,
            Attempts = 20,
            CreatedAt = DateTime.UtcNow
        };

    /// <summary>上限 20 回の Worker を動かし、work item が戻されるまで待つ。</summary>
    private static async Task RunUntilReleasedAsync(ServiceProvider provider, FakeWorkerQueue queue)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var sut = CreateSut(provider, new WorkerRuntimeOptions { MaxAttempts = 20 });
        await sut.StartAsync(cts.Token);
        await WaitUntilAsync(() => queue.ReleaseWithoutCountingAttemptCallCount > 0, TimeSpan.FromSeconds(1.5));
        await sut.StopAsync(CancellationToken.None);
    }

    /// <summary>数えずに戻し、Complete も失敗の記録もしていないことを確かめる。</summary>
    private static void AssertReleasedWithoutFailing(FakeWorkerQueue queue, RecordingExecutionService executions)
    {
        Assert.True(queue.ReleaseWithoutCountingAttemptCallCount >= 1);
        Assert.Equal(0, queue.CompleteCallCount);
        Assert.Empty(executions.EndedFailureCodes);
        Assert.Equal(0, executions.CancelCalls);
    }

    /// <summary>所有 miss を MaxAttempts 回繰り返しても attempts は増えず Failed にしない。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenOwnershipMissRepeatsToMaxAttempts_DoesNotIncreaseAttemptsOrFail()
    {
        // Arrange
        var executionId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var workItemId = Guid.Parse("23232323-2323-2323-2323-232323232323");
        var item = new ExecutionWorkItemRow
        {
            WorkItemId = workItemId,
            ExecutionId = executionId,
            Kind = ExecutionWorkItemKinds.Start,
            Payload = "{}",
            AvailableAt = DateTime.UtcNow,
            Attempts = 0,
            CreatedAt = DateTime.UtcNow
        };
        var queue = new FakeWorkerQueue
        {
            ItemsToClaim = [item],
            RequeueOnReleaseWithoutCountingAttempt = true
        };
        var executions = new RecordingExecutionService { BeginGenerationToReturn = null };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var sut = CreateSut(provider, new WorkerRuntimeOptions { MaxAttempts = 3 });

        // Act
        await sut.StartAsync(cts.Token);
        await WaitUntilAsync(() => queue.ReleaseWithoutCountingAttemptCallCount >= 3, TimeSpan.FromSeconds(1.5));
        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.True(queue.ReleaseWithoutCountingAttemptCallCount >= 3);
        Assert.Equal(0, item.Attempts);
        Assert.Equal(0, queue.CompleteCallCount);
        Assert.Empty(executions.EndedFailureCodes);
    }

    /// <summary>不正 Start を Complete したあと、別の正常 Start が claim できる。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenPoisonStartCompletes_NextStartIsClaimed()
    {
        // Arrange
        var poisonExecutionId = Guid.Parse("14141414-1414-1414-1414-141414141414");
        var okExecutionId = Guid.Parse("15151515-1515-1515-1515-151515151515");
        var poisonWorkItemId = Guid.Parse("16161616-1616-1616-1616-161616161616");
        var okWorkItemId = Guid.Parse("17171717-1717-1717-1717-171717171717");
        using var inputDoc = JsonDocument.Parse("{}");
        var poisonPayload = JsonSerializer.Serialize(
            new ExecutionStartWorkItemPayload(
                poisonExecutionId,
                new StartExecutionRequest { DefinitionId = "bad", Input = inputDoc.RootElement }),
            ExecutionWorkItemPayloadJson.Options);
        var okPayload = JsonSerializer.Serialize(
            new ExecutionStartWorkItemPayload(
                okExecutionId,
                new StartExecutionRequest { DefinitionId = "ok", Input = inputDoc.RootElement }),
            ExecutionWorkItemPayloadJson.Options);
        var queue = new FakeWorkerQueue
        {
            ItemsToClaim =
            [
                new ExecutionWorkItemRow
                {
                    WorkItemId = poisonWorkItemId,
                    ExecutionId = poisonExecutionId,
                    Kind = ExecutionWorkItemKinds.Start,
                    Payload = poisonPayload,
                    AvailableAt = DateTime.UtcNow,
                    Attempts = 1,
                    CreatedAt = DateTime.UtcNow
                },
                new ExecutionWorkItemRow
                {
                    WorkItemId = okWorkItemId,
                    ExecutionId = okExecutionId,
                    Kind = ExecutionWorkItemKinds.Start,
                    Payload = okPayload,
                    AvailableAt = DateTime.UtcNow,
                    Attempts = 1,
                    CreatedAt = DateTime.UtcNow
                }
            ]
        };
        var executions = new RecordingExecutionService
        {
            BeginGenerationToReturn = 1,
            ExecuteQueuedStartFailOnce = true,
            ExecuteQueuedStartException = new InvalidOperationException(
                WorkItemFailureClassifier.StoredDefinitionVersionInvalidMessage)
        };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var sut = CreateSut(provider);

        // Act
        await sut.StartAsync(cts.Token);
        await WaitUntilAsync(() => queue.CompleteCallCount >= 2, TimeSpan.FromSeconds(2.5));
        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal(2, queue.CompleteCallCount);
        Assert.Equal(0, queue.ReleaseCallCount);
        Assert.Equal(2, executions.ExecuteQueuedStartCalls);
        Assert.Equal([NodeFailureCodes.ExecutionRestoreFailed], executions.EndedFailureCodes);
    }

    /// <summary>Resume(recovery) work item は RecoverExecution を呼ぶ。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenRecoveryResumeClaimed_CallsRecover()
    {
        // Arrange
        var executionId = Guid.Parse("70707070-7070-7070-7070-707070707070");
        var workItemId = Guid.Parse("80808080-8080-8080-8080-808080808080");
        var payload = JsonSerializer.Serialize(
            new ExecutionResumeWorkItemPayload(ExecutionResumeWorkItemModes.Recovery),
            ExecutionWorkItemPayloadJson.Options);
        var item = new ExecutionWorkItemRow
        {
            WorkItemId = workItemId,
            ExecutionId = executionId,
            Kind = ExecutionWorkItemKinds.Resume,
            Payload = payload,
            AvailableAt = DateTime.UtcNow,
            Attempts = 0,
            CreatedAt = DateTime.UtcNow
        };
        var queue = new FakeWorkerQueue { ItemsToClaim = [item] };
        var executions = new RecordingExecutionService { BeginGenerationToReturn = 1 };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var sut = CreateSut(provider);

        // Act
        await sut.StartAsync(cts.Token);
        await WaitUntilAsync(() => queue.CompleteCallCount > 0, TimeSpan.FromSeconds(1.5));
        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal(1, executions.RecoverCalls);
        Assert.Equal(1, queue.CompleteCallCount);
    }

    /// <summary>Cancel work item 成功時は CancelAsync と Complete が呼ばれる。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenCancelWorkItemClaimed_CompletesAfterCancel()
    {
        // Arrange
        var executionId = Guid.Parse("91919191-9191-9191-9191-919191919191");
        var workItemId = Guid.Parse("92929292-9292-9292-9292-929292929292");
        var item = new ExecutionWorkItemRow
        {
            WorkItemId = workItemId,
            ExecutionId = executionId,
            Kind = ExecutionWorkItemKinds.Cancel,
            Payload = "{}",
            AvailableAt = DateTime.UtcNow,
            Attempts = 0,
            CreatedAt = DateTime.UtcNow
        };
        var queue = new FakeWorkerQueue { ItemsToClaim = [item] };
        var executions = new RecordingExecutionService { BeginGenerationToReturn = 1 };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var sut = CreateSut(provider);

        // Act
        await sut.StartAsync(cts.Token);
        await WaitUntilAsync(() => queue.CompleteCallCount > 0, TimeSpan.FromSeconds(1.5));
        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal(1, executions.CancelCalls);
        Assert.Equal(1, queue.CompleteCallCount);
        Assert.Equal(0, executions.AwaitLocalLoadCalls);
    }

    /// <summary>Cancel work item の列の Actor と相関 ID を、CancelAsync の要求の文脈に渡す。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenCancelWorkItemHasAuditOrigin_PassesItToCancel()
    {
        // Arrange
        var executionId = Guid.Parse("91919191-9191-9191-9191-919191919191");
        var workItemId = Guid.Parse("92929292-9292-9292-9292-929292929292");
        var item = new ExecutionWorkItemRow
        {
            WorkItemId = workItemId,
            ExecutionId = executionId,
            Kind = ExecutionWorkItemKinds.Cancel,
            Payload = "{}",
            AvailableAt = DateTime.UtcNow,
            Attempts = 0,
            CreatedAt = DateTime.UtcNow,
            ActorKind = AuditActorKinds.User,
            ActorId = "11111111-1111-4111-8111-111111111111",
            CorrelationId = "trace-http-cancel"
        };
        var queue = new FakeWorkerQueue { ItemsToClaim = [item] };
        var executions = new RecordingExecutionService { BeginGenerationToReturn = 1 };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var sut = CreateSut(provider);

        // Act
        await sut.StartAsync(cts.Token);
        await WaitUntilAsync(() => queue.CompleteCallCount > 0, TimeSpan.FromSeconds(1.5));
        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal(
            new AuditOrigin(new AuditActor(AuditActorKinds.User, "11111111-1111-4111-8111-111111111111"), "trace-http-cancel"),
            executions.LastCancelContext?.AuditOrigin);
    }

    /// <summary>Event Resume work item は ResumeNodeAsync を呼ぶ。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenEventResumeClaimed_CallsResumeNode()
    {
        // Arrange
        var executionId = Guid.Parse("93939393-9393-9393-9393-939393939393");
        var workItemId = Guid.Parse("94949494-9494-9494-9494-949494949494");
        var payload = JsonSerializer.Serialize(
            new ExecutionResumeWorkItemPayload(
                ExecutionResumeWorkItemModes.Event,
                NodeId: "wait-1",
                EventName: "Go"),
            ExecutionWorkItemPayloadJson.Options);
        var item = new ExecutionWorkItemRow
        {
            WorkItemId = workItemId,
            ExecutionId = executionId,
            Kind = ExecutionWorkItemKinds.Resume,
            Payload = payload,
            AvailableAt = DateTime.UtcNow,
            Attempts = 0,
            CreatedAt = DateTime.UtcNow
        };
        var queue = new FakeWorkerQueue { ItemsToClaim = [item] };
        var executions = new RecordingExecutionService { BeginGenerationToReturn = 1 };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var sut = CreateSut(provider);

        // Act
        await sut.StartAsync(cts.Token);
        await WaitUntilAsync(() => queue.CompleteCallCount > 0, TimeSpan.FromSeconds(1.5));
        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal(1, executions.ResumeCalls);
        Assert.Equal(1, executions.AwaitLocalLoadCalls);
        Assert.Equal(1, queue.CompleteCallCount);
    }

    /// <summary>列が空の Resume work item は system を渡し、ペイロードの発行した実行も要求の文脈に渡す。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenEventResumeFromPublish_PassesSystemAndPublishingExecution()
    {
        // Arrange
        var executionId = Guid.Parse("93939393-9393-9393-9393-939393939393");
        var workItemId = Guid.Parse("94949494-9494-9494-9494-949494949494");
        var publishingExecutionId = Guid.Parse("95959595-9595-4595-8595-959595959595");
        var payload = JsonSerializer.Serialize(
            new ExecutionResumeWorkItemPayload(
                ExecutionResumeWorkItemModes.Event,
                NodeId: "wait-1",
                EventName: "Go",
                PublishingExecutionId: publishingExecutionId),
            ExecutionWorkItemPayloadJson.Options);
        var item = new ExecutionWorkItemRow
        {
            WorkItemId = workItemId,
            ExecutionId = executionId,
            Kind = ExecutionWorkItemKinds.Resume,
            Payload = payload,
            AvailableAt = DateTime.UtcNow,
            Attempts = 0,
            CreatedAt = DateTime.UtcNow
        };
        var queue = new FakeWorkerQueue { ItemsToClaim = [item] };
        var executions = new RecordingExecutionService { BeginGenerationToReturn = 1 };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var sut = CreateSut(provider);

        // Act
        await sut.StartAsync(cts.Token);
        await WaitUntilAsync(() => queue.CompleteCallCount > 0, TimeSpan.FromSeconds(1.5));
        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal(AuditOrigin.System, executions.LastResumeContext?.AuditOrigin);
        Assert.Equal(publishingExecutionId, executions.LastResumeContext?.PublishingExecutionId);
    }

    /// <summary>処理中例外は Release する。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenProcessThrows_ReleasesWorkItem()
    {
        // Arrange
        var executionId = Guid.Parse("95959595-9595-9595-9595-959595959595");
        var workItemId = Guid.Parse("96969696-9696-9696-9696-969696969696");
        var item = new ExecutionWorkItemRow
        {
            WorkItemId = workItemId,
            ExecutionId = executionId,
            Kind = ExecutionWorkItemKinds.Cancel,
            Payload = "{}",
            AvailableAt = DateTime.UtcNow,
            Attempts = 0,
            CreatedAt = DateTime.UtcNow
        };
        var queue = new FakeWorkerQueue { ItemsToClaim = [item] };
        var executions = new RecordingExecutionService
        {
            BeginGenerationToReturn = 1,
            CancelException = new InvalidOperationException("cancel failed")
        };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var sut = CreateSut(provider);

        // Act
        await sut.StartAsync(cts.Token);
        await WaitUntilAsync(() => queue.ReleaseCallCount > 0, TimeSpan.FromSeconds(1.5));
        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal(1, queue.ReleaseCallCount);
        Assert.Equal(0, queue.CompleteCallCount);
    }

    /// <summary>未分類の処理例外はエラー監視へ報告する。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenProcessThrowsUnclassified_ReportsUnexpectedException()
    {
        // Arrange
        var executionId = Guid.Parse("acacacac-acac-acac-acac-acacacacacac");
        var workItemId = Guid.Parse("adadadad-adad-adad-adad-adadadadadad");
        var item = new ExecutionWorkItemRow
        {
            WorkItemId = workItemId,
            ExecutionId = executionId,
            Kind = ExecutionWorkItemKinds.Cancel,
            Payload = "{}",
            AvailableAt = DateTime.UtcNow,
            Attempts = 0,
            CreatedAt = DateTime.UtcNow
        };
        var queue = new FakeWorkerQueue { ItemsToClaim = [item] };
        var thrown = new InvalidOperationException("cancel failed");
        var executions = new RecordingExecutionService
        {
            BeginGenerationToReturn = 1,
            CancelException = thrown
        };
        var reporter = new RecordingUnexpectedExceptionReporter();
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var sut = CreateSut(provider, unexpectedExceptions: reporter);

        // Act
        await sut.StartAsync(cts.Token);
        await WaitUntilAsync(() => reporter.Reports.Count > 0, TimeSpan.FromSeconds(1.5));
        await sut.StopAsync(CancellationToken.None);

        // Assert
        var report = Assert.Single(reporter.Reports);
        Assert.Same(thrown, report.Exception);
        Assert.Equal(TestTenantIds.T1TenantId, report.Tags.TenantId);
        Assert.Equal(executionId.ToString("D"), report.Tags.ExecutionId);
        Assert.Equal(workItemId, report.Tags.WorkItemId);
        Assert.Null(report.Tags.TraceId);
    }

    /// <summary>恒久 Restore 失敗は契約上の終端でありエラー監視へ送らない。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenPermanentRestoreFails_DoesNotReport()
    {
        // Arrange
        var executionId = Guid.Parse("aeaeaeae-aeae-aeae-aeae-aeaeaeaeaeae");
        var workItemId = Guid.Parse("afafafaf-afaf-afaf-afaf-afafafafafaf");
        using var inputDoc = JsonDocument.Parse("{}");
        var payload = JsonSerializer.Serialize(
            new ExecutionStartWorkItemPayload(
                executionId,
                new StartExecutionRequest { DefinitionId = "d1", Input = inputDoc.RootElement }),
            ExecutionWorkItemPayloadJson.Options);
        var item = new ExecutionWorkItemRow
        {
            WorkItemId = workItemId,
            ExecutionId = executionId,
            Kind = ExecutionWorkItemKinds.Start,
            Payload = payload,
            AvailableAt = DateTime.UtcNow,
            Attempts = 1,
            CreatedAt = DateTime.UtcNow
        };
        var queue = new FakeWorkerQueue { ItemsToClaim = [item] };
        var executions = new RecordingExecutionService
        {
            BeginGenerationToReturn = 3,
            ExecuteQueuedStartException = new InvalidOperationException(
                WorkItemFailureClassifier.StoredDefinitionVersionInvalidMessage)
        };
        var reporter = new RecordingUnexpectedExceptionReporter();
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var sut = CreateSut(provider, unexpectedExceptions: reporter);

        // Act
        await sut.StartAsync(cts.Token);
        await WaitUntilAsync(() => queue.CompleteCallCount > 0, TimeSpan.FromSeconds(1.5));
        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.Empty(reporter.Reports);
        Assert.Equal([NodeFailureCodes.ExecutionRestoreFailed], executions.EndedFailureCodes);
    }

    /// <summary>適用せずに片付ける work item の種類。Cancel は含まない。</summary>
    public static TheoryData<string> LifecycleWorkItems => ["start", "resume", "child-completed", "delay-completed", "recovery"];

    /// <summary>一時停止中のテナントの開始と再開は、適用も Complete もせず、試行に数えずに約 1 分後へ戻し、ログを残す。</summary>
    [Theory]
    [MemberData(nameof(LifecycleWorkItems))]
    public async Task ExecuteAsync_WhenTenantSuspended_HoldsLifecycleItem(string kind)
    {
        // Arrange
        var item = NewLifecycleItem(kind);
        var queue = new FakeWorkerQueue { ItemsToClaim = [item] };
        var logger = new EventIdLogger();

        // Act
        var executions = await RunUntilSettledAsync(queue, TenantLifecycle.Suspended, logger);

        // Assert
        Assert.Equal(0, queue.CompleteCallCount);
        Assert.Equal(1, queue.ReleaseWithoutCountingAttemptCallCount);
        Assert.Equal(0, item.Attempts);
        Assert.InRange(queue.LastReleaseDelay, TimeSpan.FromSeconds(50), TimeSpan.FromSeconds(60));
        Assert.Equal(0, executions.BeginOwnedSessionCalls);
        Assert.Equal(LogLevel.Information, Assert.Single(logger.Entries, entry => entry.Id == 70025).Level);
    }

    /// <summary>停止を解除すると、保留していた再開が、取り直したときに適用される。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenTenantReactivated_AppliesHeldResume()
    {
        // Arrange
        var queue = new FakeWorkerQueue { ItemsToClaim = [NewEventResumeItem()], RequeueOnReleaseWithoutCountingAttempt = true };
        var executions = new RecordingExecutionService();
        var platform = new StubPlatformDataAccess { TenantToReturn = TenantIn(TenantLifecycle.Suspended) };
        await using var provider = BuildProvider(queue, executions, platform);
        using var sut = CreateSut(provider);
        await sut.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => queue.ReleaseWithoutCountingAttemptCallCount > 0, TimeSpan.FromSeconds(5));
        var completedWhileSuspended = queue.CompleteCallCount;

        // Act
        platform.TenantToReturn = TenantIn(TenantLifecycle.Active);
        await WaitUntilAsync(() => queue.CompleteCallCount > 0, TimeSpan.FromSeconds(5));
        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal(0, completedWhileSuspended);
        Assert.Equal(1, queue.CompleteCallCount);
        Assert.Equal(1, executions.BeginOwnedSessionCalls);
    }

    /// <summary>アーカイブ済みのテナントの開始と再開は、適用せずに Complete し、Warning のログを残す。</summary>
    [Theory]
    [MemberData(nameof(LifecycleWorkItems))]
    public async Task ExecuteAsync_WhenTenantArchived_CompletesLifecycleItemWithWarning(string kind)
    {
        // Arrange
        var queue = new FakeWorkerQueue { ItemsToClaim = [NewLifecycleItem(kind)] };
        var logger = new EventIdLogger();

        // Act
        var executions = await RunUntilSettledAsync(queue, TenantLifecycle.Archived, logger);

        // Assert
        Assert.Equal(1, queue.CompleteCallCount);
        Assert.Equal(0, queue.ReleaseWithoutCountingAttemptCallCount);
        Assert.Equal(0, executions.BeginOwnedSessionCalls);
        Assert.Equal(LogLevel.Warning, Assert.Single(logger.Entries, entry => entry.Id == 70026).Level);
    }

    /// <summary>Cancel は実行を止める操作なので、一時停止中でもアーカイブ済みでも適用する。</summary>
    [Theory]
    [InlineData(TenantLifecycle.Suspended)]
    [InlineData(TenantLifecycle.Archived)]
    public async Task ExecuteAsync_WhenTenantNotActive_AppliesCancel(TenantLifecycle lifecycle)
    {
        // Arrange
        var queue = new FakeWorkerQueue { ItemsToClaim = [NewCancelItem(Guid.NewGuid())] };

        // Act
        var executions = await RunUntilSettledAsync(queue, lifecycle, new EventIdLogger());

        // Assert
        Assert.Equal(1, queue.CompleteCallCount);
        Assert.Equal(1, executions.BeginOwnedSessionCalls);
        Assert.Equal(1, executions.CancelCalls);
    }

    /// <summary>実行かテナントが見つからない work item は、適用せずに Complete し、Warning のログを残す。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenTenantMissing_LogsWarning()
    {
        // Arrange
        var queue = new FakeWorkerQueue { ItemsToClaim = [NewEventResumeItem()] };
        var logger = new EventIdLogger();

        // Act
        await RunUntilSettledAsync(queue, lifecycle: null, logger);

        // Assert
        Assert.Equal(1, queue.CompleteCallCount);
        Assert.Equal(LogLevel.Warning, Assert.Single(logger.Entries, entry => entry.Id == 70027).Level);
    }

    /// <summary>指定した状態のテナントで Worker を動かし、work item が戻されるか Complete されるまで待って止める。</summary>
    private static async Task<RecordingExecutionService> RunUntilSettledAsync(
        FakeWorkerQueue queue,
        TenantLifecycle? lifecycle,
        EventIdLogger logger)
    {
        var executions = new RecordingExecutionService();
        await using var provider = BuildProvider(
            queue,
            executions,
            new StubPlatformDataAccess { TenantToReturn = lifecycle is { } value ? TenantIn(value) : null });
        using var sut = CreateSut(provider, logger: logger);
        await sut.StartAsync(CancellationToken.None);
        await WaitUntilAsync(
            () => queue.CompleteCallCount > 0 || queue.ReleaseWithoutCountingAttemptCallCount > 0,
            TimeSpan.FromSeconds(5));
        await sut.StopAsync(CancellationToken.None);
        return executions;
    }

    private static ExecutionTenantLookup TenantIn(TenantLifecycle lifecycle) =>
        new(TestTenantIds.T1TenantId, "t1", lifecycle);

    /// <summary><see cref="LifecycleWorkItems"/> の種類に応じた work item を作る。</summary>
    private static ExecutionWorkItemRow NewLifecycleItem(string kind) =>
        kind switch
        {
            "start" => NewStartItem(),
            "resume" => NewEventResumeItem(),
            "child-completed" => NewEventResumeItem(eventName: ExecutionWaitEventNames.ChildCompleted),
            "delay-completed" => NewEventResumeItem(eventName: ExecutionWaitEventNames.DelayCompleted),
            "recovery" => NewRecoveryItem(),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "未知の種類です。")
        };

    /// <summary>所有の期限切れを引き継ぐ Resume（<c>mode=recovery</c>）の work item を作る。</summary>
    private static ExecutionWorkItemRow NewRecoveryItem()
    {
        var item = NewEventResumeItem();
        item.Payload = """{"mode":"recovery"}""";
        return item;
    }

    /// <summary>出たログの番号とレベルを控えるロガー。</summary>
    private sealed class EventIdLogger : ILogger<ExecutionWorkItemWorkerHostedService>
    {
        public System.Collections.Concurrent.ConcurrentQueue<(int Id, LogLevel Level)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Enqueue((eventId.Id, logLevel));
    }

    /// <summary>不正な Resume payload は Release する。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenResumePayloadInvalid_ReleasesWorkItem()
    {
        // Arrange
        var executionId = Guid.Parse("99999999-9999-9999-9999-999999999991");
        var workItemId = Guid.Parse("99999999-9999-9999-9999-999999999992");
        var item = new ExecutionWorkItemRow
        {
            WorkItemId = workItemId,
            ExecutionId = executionId,
            Kind = ExecutionWorkItemKinds.Resume,
            Payload = "{}",
            AvailableAt = DateTime.UtcNow,
            Attempts = 0,
            CreatedAt = DateTime.UtcNow
        };
        var queue = new FakeWorkerQueue { ItemsToClaim = [item] };
        var executions = new RecordingExecutionService { BeginGenerationToReturn = 1 };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var sut = CreateSut(provider);

        // Act
        await sut.StartAsync(cts.Token);
        await WaitUntilAsync(() => queue.ReleaseCallCount > 0, TimeSpan.FromSeconds(1.5));
        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal(1, queue.ReleaseCallCount);
        Assert.Equal(0, queue.CompleteCallCount);
    }

    /// <summary>heartbeat で lease 更新失敗すると処理を中断する。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenHeartbeatLeaseRenewFails_AbandonsSession()
    {
        // Arrange
        var executionId = Guid.Parse("99999999-9999-9999-9999-999999999993");
        var workItemId = Guid.Parse("99999999-9999-9999-9999-999999999994");
        var item = new ExecutionWorkItemRow
        {
            WorkItemId = workItemId,
            ExecutionId = executionId,
            Kind = ExecutionWorkItemKinds.Cancel,
            Payload = "{}",
            AvailableAt = DateTime.UtcNow,
            Attempts = 0,
            CreatedAt = DateTime.UtcNow
        };
        var queue = new FakeWorkerQueue { ItemsToClaim = [item], RenewLeaseResult = false };
        var executions = new RecordingExecutionService
        {
            BeginGenerationToReturn = 1,
            CancelDelay = TimeSpan.FromSeconds(25)
        };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var sut = CreateSut(provider);

        // Act
        await sut.StartAsync(cts.Token);
        await WaitUntilAsync(() => executions.AbandonCalls > 0, TimeSpan.FromSeconds(30));
        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.True(executions.AbandonCalls >= 1);
    }

    /// <summary>claim 反復例外でもポーリングを継続する。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenClaimThrows_ContinuesAfterRetryDelay()
    {
        // Arrange
        var queue = new FakeWorkerQueue { ThrowOnClaim = true };
        var executions = new RecordingExecutionService();
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
        var sut = CreateSut(provider);

        // Act
        await sut.StartAsync(cts.Token);
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(300), CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            // ignore
        }

        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.True(queue.ClaimCallCount >= 1);
    }

    /// <summary>セッション終了失敗時は Abandon にフォールバックする。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenEndOwnedSessionThrows_AbandonsSession()
    {
        // Arrange
        var executionId = Guid.Parse("99999999-9999-9999-9999-999999999995");
        var workItemId = Guid.Parse("99999999-9999-9999-9999-999999999996");
        var item = new ExecutionWorkItemRow
        {
            WorkItemId = workItemId,
            ExecutionId = executionId,
            Kind = ExecutionWorkItemKinds.Cancel,
            Payload = "{}",
            AvailableAt = DateTime.UtcNow,
            Attempts = 0,
            CreatedAt = DateTime.UtcNow
        };
        var queue = new FakeWorkerQueue { ItemsToClaim = [item] };
        var executions = new RecordingExecutionService
        {
            BeginGenerationToReturn = 1,
            EndOwnedSessionException = new InvalidOperationException("end failed")
        };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var sut = CreateSut(provider);

        // Act
        await sut.StartAsync(cts.Token);
        await WaitUntilAsync(() => executions.AbandonCalls > 0, TimeSpan.FromSeconds(1.5));
        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.True(executions.AbandonCalls >= 1);
        Assert.Equal(1, queue.CompleteCallCount);
    }

    /// <summary>heartbeat 例外でも処理 CTS をキャンセルする。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenHeartbeatThrows_AbandonsSession()
    {
        // Arrange
        var executionId = Guid.Parse("99999999-9999-9999-9999-999999999997");
        var workItemId = Guid.Parse("99999999-9999-9999-9999-999999999998");
        var item = new ExecutionWorkItemRow
        {
            WorkItemId = workItemId,
            ExecutionId = executionId,
            Kind = ExecutionWorkItemKinds.Cancel,
            Payload = "{}",
            AvailableAt = DateTime.UtcNow,
            Attempts = 0,
            CreatedAt = DateTime.UtcNow
        };
        var queue = new FakeWorkerQueue
        {
            ItemsToClaim = [item],
            RenewLeaseException = new InvalidOperationException("renew boom")
        };
        var executions = new RecordingExecutionService
        {
            BeginGenerationToReturn = 1,
            CancelDelay = TimeSpan.FromSeconds(25)
        };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var sut = CreateSut(provider);

        // Act
        await sut.StartAsync(cts.Token);
        await WaitUntilAsync(() => executions.AbandonCalls > 0, TimeSpan.FromSeconds(30));
        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.True(executions.AbandonCalls >= 1);
    }

    /// <summary>未知の work item kind は Start/Resume/Cancel の claim 対象外のため処理されない。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenKindUnknown_DoesNotClaimOrRelease()
    {
        // Arrange
        var executionId = Guid.Parse("aaaaaaaa-1111-1111-1111-111111111111");
        var workItemId = Guid.Parse("bbbbbbbb-2222-2222-2222-222222222222");
        var item = new ExecutionWorkItemRow
        {
            WorkItemId = workItemId,
            ExecutionId = executionId,
            Kind = "unknown-kind",
            Payload = "{}",
            AvailableAt = DateTime.UtcNow,
            Attempts = 0,
            CreatedAt = DateTime.UtcNow
        };
        var queue = new FakeWorkerQueue { ItemsToClaim = [item] };
        var executions = new RecordingExecutionService { BeginGenerationToReturn = 1 };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
        var sut = CreateSut(provider);

        // Act
        await sut.StartAsync(cts.Token);
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250), CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            // ignore
        }

        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal(0, queue.ReleaseCallCount);
        Assert.Equal(0, queue.CompleteCallCount);
        Assert.Equal(0, executions.BeginOwnedSessionCalls);
    }

    /// <summary>未知の resume mode は Release する。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenResumeModeUnknown_ReleasesWorkItem()
    {
        // Arrange
        var executionId = Guid.Parse("cccccccc-3333-3333-3333-333333333333");
        var workItemId = Guid.Parse("dddddddd-4444-4444-4444-444444444444");
        var payload = JsonSerializer.Serialize(
            new ExecutionResumeWorkItemPayload("weird-mode", null, null, null),
            ExecutionWorkItemPayloadJson.Options);
        var item = new ExecutionWorkItemRow
        {
            WorkItemId = workItemId,
            ExecutionId = executionId,
            Kind = ExecutionWorkItemKinds.Resume,
            Payload = payload,
            AvailableAt = DateTime.UtcNow,
            Attempts = 0,
            CreatedAt = DateTime.UtcNow
        };
        var queue = new FakeWorkerQueue { ItemsToClaim = [item] };
        var executions = new RecordingExecutionService { BeginGenerationToReturn = 1 };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var sut = CreateSut(provider);

        // Act
        await sut.StartAsync(cts.Token);
        await WaitUntilAsync(() => queue.ReleaseCallCount > 0, TimeSpan.FromSeconds(1.5));
        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal(1, queue.ReleaseCallCount);
    }

    /// <summary>event resume で nodeId/eventName 欠落は Release する。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenEventResumeMissingFields_ReleasesWorkItem()
    {
        // Arrange
        var executionId = Guid.Parse("eeeeeeee-5555-5555-5555-555555555555");
        var workItemId = Guid.Parse("ffffffff-6666-6666-6666-666666666666");
        var payload = JsonSerializer.Serialize(
            new ExecutionResumeWorkItemPayload(ExecutionResumeWorkItemModes.Event, null, null, null),
            ExecutionWorkItemPayloadJson.Options);
        var item = new ExecutionWorkItemRow
        {
            WorkItemId = workItemId,
            ExecutionId = executionId,
            Kind = ExecutionWorkItemKinds.Resume,
            Payload = payload,
            AvailableAt = DateTime.UtcNow,
            Attempts = 0,
            CreatedAt = DateTime.UtcNow
        };
        var queue = new FakeWorkerQueue { ItemsToClaim = [item] };
        var executions = new RecordingExecutionService { BeginGenerationToReturn = 1 };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var sut = CreateSut(provider);

        // Act
        await sut.StartAsync(cts.Token);
        await WaitUntilAsync(() => queue.ReleaseCallCount > 0, TimeSpan.FromSeconds(1.5));
        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal(1, queue.ReleaseCallCount);
    }

    /// <summary>MaxConcurrency=2 のとき 2 件の Start が同時に AwaitLoad へ入る。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenMaxConcurrencyIsTwo_ProcessesTwoStartsInParallel()
    {
        // Arrange
        var firstId = Guid.Parse("11111111-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var secondId = Guid.Parse("22222222-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        using var inputDoc = JsonDocument.Parse("{}");
        var payload = JsonSerializer.Serialize(
            new ExecutionStartWorkItemPayload(
                firstId,
                new StartExecutionRequest { DefinitionId = "d1", Input = inputDoc.RootElement }),
            ExecutionWorkItemPayloadJson.Options);
        var queue = new FakeWorkerQueue
        {
            ItemsToClaim =
            [
                new ExecutionWorkItemRow
                {
                    WorkItemId = Guid.Parse("11111111-0000-0000-0000-000000000001"),
                    ExecutionId = firstId,
                    Kind = ExecutionWorkItemKinds.Start,
                    Payload = payload,
                    AvailableAt = DateTime.UtcNow,
                    Attempts = 0,
                    CreatedAt = DateTime.UtcNow
                },
                new ExecutionWorkItemRow
                {
                    WorkItemId = Guid.Parse("22222222-0000-0000-0000-000000000002"),
                    ExecutionId = secondId,
                    Kind = ExecutionWorkItemKinds.Start,
                    Payload = payload,
                    AvailableAt = DateTime.UtcNow,
                    Attempts = 0,
                    CreatedAt = DateTime.UtcNow
                }
            ]
        };
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executions = new RecordingExecutionService
        {
            BeginGenerationToReturn = 1,
            AwaitLocalLoadGate = gate
        };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        // 処理中の item は停止トークンで Complete まで取り消される。停止トークンは 2 つの待機の合計より長くし、
        // 遅い CI で待機中に失効して 2 件目の Complete が落ちないようにする。待機は条件成立で即座に抜ける。
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var sut = CreateSut(provider, new WorkerRuntimeOptions { MaxConcurrency = 2 });

        // Act
        await sut.StartAsync(cts.Token);
        await WaitUntilAsync(() => executions.ConcurrentAwaitLocalLoadPeak >= 2, TimeSpan.FromSeconds(5));
        gate.TrySetResult();
        await WaitUntilAsync(() => queue.CompleteCallCount >= 2, TimeSpan.FromSeconds(5));
        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal(2, executions.ExecuteQueuedStartCalls);
        Assert.True(executions.ConcurrentAwaitLocalLoadPeak >= 2);
        Assert.Equal(2, queue.CompleteCallCount);
        Assert.Equal(0, queue.ReleaseCallCount);
    }

    /// <summary>
    /// 同じ親への child.completed の Resume が 2 件同時に取れても、このプロセスで所有のセッションを重ねず、
    /// 2 件目を試行に数えずに戻し、1 件目のセッションが終わった後に処理する
    /// （先に終わったセッションの解放で、動いているもう一方の所有が消えないようにする）。
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_WhenTwoResumesForSameExecutionClaimed_ProcessesSecondAfterFirstSessionEnds()
    {
        // Arrange
        var parentExecutionId = Guid.Parse("31313131-3131-3131-3131-313131313131");
        var firstWorkItemId = Guid.Parse("31313131-0000-0000-0000-000000000001");
        var secondWorkItemId = Guid.Parse("31313131-0000-0000-0000-000000000002");
        var payload = JsonSerializer.Serialize(
            new ExecutionResumeWorkItemPayload(
                ExecutionResumeWorkItemModes.Event,
                NodeId: "join-1",
                EventName: ExecutionWaitEventNames.ChildCompleted),
            ExecutionWorkItemPayloadJson.Options);
        var secondItem = new ExecutionWorkItemRow
        {
            WorkItemId = secondWorkItemId,
            ExecutionId = parentExecutionId,
            Kind = ExecutionWorkItemKinds.Resume,
            Payload = payload,
            AvailableAt = DateTime.UtcNow,
            Attempts = 0,
            CreatedAt = DateTime.UtcNow
        };
        // 偽のキューは戻した時刻（available_at）を見ないので、戻した 2 件目はすぐに取り直される。
        var queue = new FakeWorkerQueue
        {
            RequeueOnReleaseWithoutCountingAttempt = true,
            ItemsToClaim =
            [
                new ExecutionWorkItemRow
                {
                    WorkItemId = firstWorkItemId,
                    ExecutionId = parentExecutionId,
                    Kind = ExecutionWorkItemKinds.Resume,
                    Payload = payload,
                    AvailableAt = DateTime.UtcNow,
                    Attempts = 0,
                    CreatedAt = DateTime.UtcNow
                },
                secondItem
            ]
        };
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executions = new RecordingExecutionService
        {
            BeginGenerationToReturn = 1,
            AwaitLocalLoadGate = gate
        };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var sut = CreateSut(provider, new WorkerRuntimeOptions { MaxConcurrency = 2 });

        // Act
        await sut.StartAsync(cts.Token);
        await WaitUntilAsync(
            () => executions.AwaitLocalLoadCalls >= 1 && queue.ReleaseWithoutCountingAttemptCallCount >= 1,
            TimeSpan.FromSeconds(5));
        var beginCallsWhileFirstInFlight = executions.BeginOwnedSessionCalls;
        var endCallsWhileFirstInFlight = executions.EndOwnedSessionCalls;
        gate.TrySetResult();
        await WaitUntilAsync(() => queue.CompleteCallCount >= 2, TimeSpan.FromSeconds(5));
        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal(1, beginCallsWhileFirstInFlight);
        Assert.Equal(0, endCallsWhileFirstInFlight);
        Assert.True(queue.ReleaseWithoutCountingAttemptCallCount >= 1);
        Assert.Equal(1, secondItem.Attempts);
        Assert.Equal(2, executions.ResumeCalls);
        Assert.Equal(2, executions.BeginOwnedSessionCalls);
        Assert.Equal(2, executions.EndOwnedSessionCalls);
        Assert.Equal(1, executions.OpenSessionPeak);
        Assert.Equal(2, queue.CompleteCallCount);
    }

    /// <summary>
    /// 同じ実行を処理中なので戻そうとした work item を戻せなくても、例外をスロットの外へ出さず、
    /// 処理中の 1 件目はそのまま終える（2 件目は処理せず、lease が切れた後の取り直しに任せる）。
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_WhenBusyExecutionReleaseThrows_KeepsFirstSessionAndSkipsSecond()
    {
        // Arrange
        var parentExecutionId = Guid.Parse("32323232-3232-3232-3232-323232323232");
        var payload = JsonSerializer.Serialize(
            new ExecutionResumeWorkItemPayload(
                ExecutionResumeWorkItemModes.Event,
                NodeId: "join-1",
                EventName: ExecutionWaitEventNames.ChildCompleted),
            ExecutionWorkItemPayloadJson.Options);
        var queue = new FakeWorkerQueue
        {
            ReleaseWithoutCountingAttemptException = new InvalidOperationException("release failed"),
            ItemsToClaim =
            [
                new ExecutionWorkItemRow
                {
                    WorkItemId = Guid.Parse("32323232-0000-0000-0000-000000000001"),
                    ExecutionId = parentExecutionId,
                    Kind = ExecutionWorkItemKinds.Resume,
                    Payload = payload,
                    AvailableAt = DateTime.UtcNow,
                    Attempts = 0,
                    CreatedAt = DateTime.UtcNow
                },
                new ExecutionWorkItemRow
                {
                    WorkItemId = Guid.Parse("32323232-0000-0000-0000-000000000002"),
                    ExecutionId = parentExecutionId,
                    Kind = ExecutionWorkItemKinds.Resume,
                    Payload = payload,
                    AvailableAt = DateTime.UtcNow,
                    Attempts = 0,
                    CreatedAt = DateTime.UtcNow
                }
            ]
        };
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executions = new RecordingExecutionService
        {
            BeginGenerationToReturn = 1,
            AwaitLocalLoadGate = gate
        };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var sut = CreateSut(provider, new WorkerRuntimeOptions { MaxConcurrency = 2 });

        // Act
        await sut.StartAsync(cts.Token);
        await WaitUntilAsync(
            () => executions.AwaitLocalLoadCalls >= 1 && queue.ReleaseWithoutCountingAttemptCallCount >= 1,
            TimeSpan.FromSeconds(5));
        gate.TrySetResult();
        await WaitUntilAsync(() => queue.CompleteCallCount >= 1, TimeSpan.FromSeconds(5));
        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal(1, queue.ReleaseWithoutCountingAttemptCallCount);
        Assert.Equal(1, executions.BeginOwnedSessionCalls);
        Assert.Equal(1, executions.EndOwnedSessionCalls);
        Assert.Equal(1, executions.ResumeCalls);
        Assert.Equal(1, queue.CompleteCallCount);
    }

    /// <summary>Start 所有中の Cancel は Engine CancelAsync を先に呼び、その後に Cancel item を Complete する。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenCancelClaimedWhileStartOwned_CancelsProcessCtsWithoutSecondSession()
    {
        // Arrange
        var executionId = Guid.Parse("abababab-abab-abab-abab-abababababab");
        var startWorkItemId = Guid.Parse("cdcdcdcd-cdcd-cdcd-cdcd-cdcdcdcdcdcd");
        var cancelWorkItemId = Guid.Parse("efefefef-efef-efef-efef-efefefefefef");
        using var inputDoc = JsonDocument.Parse("{}");
        var payload = JsonSerializer.Serialize(
            new ExecutionStartWorkItemPayload(
                executionId,
                new StartExecutionRequest { DefinitionId = "d1", Input = inputDoc.RootElement }),
            ExecutionWorkItemPayloadJson.Options);
        var operationLog = new List<string>();
        var queue = new FakeWorkerQueue
        {
            OperationLog = operationLog,
            ItemsToClaim =
            [
                new ExecutionWorkItemRow
                {
                    WorkItemId = startWorkItemId,
                    ExecutionId = executionId,
                    Kind = ExecutionWorkItemKinds.Start,
                    Payload = payload,
                    AvailableAt = DateTime.UtcNow,
                    Attempts = 0,
                    CreatedAt = DateTime.UtcNow
                }
            ]
        };
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executions = new RecordingExecutionService
        {
            OperationLog = operationLog,
            BeginGenerationToReturn = 1,
            AwaitLocalLoadGate = gate
        };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var sut = CreateSut(provider);

        // Act
        await sut.StartAsync(cts.Token);
        await WaitUntilAsync(() => executions.AwaitLocalLoadCalls >= 1, TimeSpan.FromSeconds(2));
        queue.ItemsToClaim.Add(new ExecutionWorkItemRow
        {
            WorkItemId = cancelWorkItemId,
            ExecutionId = executionId,
            Kind = ExecutionWorkItemKinds.Cancel,
            Payload = "{}",
            AvailableAt = DateTime.UtcNow,
            Attempts = 0,
            CreatedAt = DateTime.UtcNow
        });
        await WaitUntilAsync(() => queue.CompleteCallCount >= 2, TimeSpan.FromSeconds(2.5));
        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal(1, executions.BeginOwnedSessionCalls);
        Assert.True(executions.CancelCalls >= 1);
        Assert.Equal(2, queue.CompleteCallCount);
        Assert.Equal(0, queue.ReleaseCallCount);
        var cancelIndex = operationLog.IndexOf("cancel");
        var cancelCompleteIndex = operationLog.IndexOf($"complete:{cancelWorkItemId:D}");
        Assert.True(cancelIndex >= 0);
        Assert.True(cancelCompleteIndex >= 0);
        Assert.True(cancelIndex < cancelCompleteIndex);
    }

    /// <summary>AwaitLoad が無進捗相当で戻っても Complete し Release しない。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenAwaitLoadReturnsAfterNoProgress_CompletesWithoutRelease()
    {
        // Arrange
        var executionId = Guid.Parse("12121212-1212-1212-1212-121212121212");
        var workItemId = Guid.Parse("34343434-3434-3434-3434-343434343434");
        using var inputDoc = JsonDocument.Parse("{}");
        var payload = JsonSerializer.Serialize(
            new ExecutionStartWorkItemPayload(
                executionId,
                new StartExecutionRequest { DefinitionId = "d1", Input = inputDoc.RootElement }),
            ExecutionWorkItemPayloadJson.Options);
        var queue = new FakeWorkerQueue
        {
            ItemsToClaim =
            [
                new ExecutionWorkItemRow
                {
                    WorkItemId = workItemId,
                    ExecutionId = executionId,
                    Kind = ExecutionWorkItemKinds.Start,
                    Payload = payload,
                    AvailableAt = DateTime.UtcNow,
                    Attempts = 0,
                    CreatedAt = DateTime.UtcNow
                }
            ]
        };
        var executions = new RecordingExecutionService
        {
            BeginGenerationToReturn = 1,
            AwaitLocalLoadDelay = TimeSpan.FromMilliseconds(80)
        };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var sut = CreateSut(provider);

        // Act
        await sut.StartAsync(cts.Token);
        await WaitUntilAsync(() => queue.CompleteCallCount > 0, TimeSpan.FromSeconds(2));
        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal(1, queue.CompleteCallCount);
        Assert.Equal(0, queue.ReleaseCallCount);
        Assert.Equal(0, executions.CancelCalls);
    }

    /// <summary>停止の合図の後も処理中の work item を待ち、待機か終端に達したら Complete と所有の解放をしてから止まる。</summary>
    [Fact]
    public async Task StopAsync_WhenWorkItemInFlight_WaitsUntilCompleted()
    {
        // Arrange
        var queue = new FakeWorkerQueue { ItemsToClaim = [NewStartItem()] };
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executions = new RecordingExecutionService { AwaitLocalLoadGate = gate };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        var sut = CreateSut(provider);
        await sut.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => executions.ConcurrentAwaitLocalLoad == 1, TimeSpan.FromSeconds(5));

        // Act
        var stop = sut.StopAsync(CancellationToken.None);
        var stoppedBeforeCompletion = await Task.WhenAny(stop, Task.Delay(TimeSpan.FromMilliseconds(200))) == stop;
        gate.SetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.False(stoppedBeforeCompletion);
        Assert.Equal(1, queue.CompleteCallCount);
        Assert.Equal(1, executions.EndOwnedSessionCalls);
        Assert.Equal(0, executions.AbandonCalls);
    }

    /// <summary>ホストの停止の合図が来たら、自分の StopAsync が呼ばれる前でも新しい Start を取得しない。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenHostIsStopping_DrainsBeforeStopAsyncIsCalled()
    {
        // Arrange
        var queue = new FakeWorkerQueue { ItemsToClaim = [NewStartItem()] };
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executions = new RecordingExecutionService { AwaitLocalLoadGate = gate };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        var lifetime = new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance);
        var sut = CreateSut(provider, new WorkerRuntimeOptions { MaxConcurrency = 2 }, lifetime: lifetime);
        await sut.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => executions.ConcurrentAwaitLocalLoad == 1, TimeSpan.FromSeconds(5));
        // 2 周目の取得まで待ち、取得のループが次の周期を待っている間に止める（取得と停止が競合しないようにする）。
        await WaitUntilAsync(() => queue.ClaimCallCount >= 3, TimeSpan.FromSeconds(5));

        // Act
        lifetime.StopApplication();
        queue.ItemsToClaim = [.. queue.ItemsToClaim, NewStartItem()];
        await Task.Delay(TimeSpan.FromMilliseconds(1500));
        gate.SetResult();
        await sut.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(1, executions.ExecuteQueuedStartCalls);
        Assert.Equal(1, queue.CompleteCallCount);
    }

    /// <summary>ドレイン中は、空いているスロットがあっても新しい Start を取得しない。</summary>
    [Fact]
    public async Task StopAsync_WhileDraining_DoesNotClaimNewWorkItems()
    {
        // Arrange
        var queue = new FakeWorkerQueue { ItemsToClaim = [NewStartItem()] };
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executions = new RecordingExecutionService { AwaitLocalLoadGate = gate };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        var sut = CreateSut(provider, new WorkerRuntimeOptions { MaxConcurrency = 2 });
        await sut.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => executions.ConcurrentAwaitLocalLoad == 1, TimeSpan.FromSeconds(5));
        // 2 周目の取得まで待ち、取得のループが次の周期を待っている間に止める（取得と停止が競合しないようにする）。
        await WaitUntilAsync(() => queue.ClaimCallCount >= 3, TimeSpan.FromSeconds(5));

        // Act
        var stop = sut.StopAsync(CancellationToken.None);
        var claimCallsAtStop = queue.ClaimCallCount;
        queue.ItemsToClaim = [.. queue.ItemsToClaim, NewStartItem()];
        await Task.Delay(TimeSpan.FromMilliseconds(1500));
        gate.SetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(claimCallsAtStop, queue.ClaimCallCount);
        Assert.Equal(1, executions.ExecuteQueuedStartCalls);
    }

    /// <summary>ドレインの上限時間を過ぎたら、処理中の work item を打ち切って止まる。</summary>
    [Fact]
    public async Task StopAsync_WhenDrainTimeoutElapses_AbortsInFlightWorkItem()
    {
        // Arrange
        var queue = new FakeWorkerQueue { ItemsToClaim = [NewStartItem()] };
        var executions = new RecordingExecutionService
        {
            AwaitLocalLoadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        var sut = CreateSut(provider, new WorkerRuntimeOptions { DrainTimeout = TimeSpan.FromMilliseconds(100) });
        await sut.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => executions.ConcurrentAwaitLocalLoad == 1, TimeSpan.FromSeconds(5));

        // Act
        await sut.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(0, executions.ConcurrentAwaitLocalLoad);
        Assert.Equal(0, queue.CompleteCallCount);
    }

    /// <summary>
    /// 打ち切りでは、発火済みでないトークンで、所有の解放・Unload・work item の Release をこの順に行い、試行に数えない。
    /// 上限時間が 0 でも待たずに同じように手放す。
    /// </summary>
    /// <param name="drainTimeoutMs">ドレインの上限時間（ミリ秒）。</param>
    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public async Task StopAsync_WhenAborted_AbandonsOwnershipBeforeReleasingWorkItem(int drainTimeoutMs)
    {
        // Arrange
        var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var queue = new FakeWorkerQueue { ItemsToClaim = [NewStartItem()], AbandonLog = log };
        var executions = new RecordingExecutionService
        {
            AwaitLocalLoadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            AbandonLog = log
        };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        var sut = CreateSut(
            provider,
            new WorkerRuntimeOptions { DrainTimeout = TimeSpan.FromMilliseconds(drainTimeoutMs) });
        await sut.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => executions.ConcurrentAwaitLocalLoad == 1, TimeSpan.FromSeconds(5));

        // Act
        await sut.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(["end-ownership", "unload", "release"], log);
        Assert.Equal(1, queue.ReleaseWithoutCountingAttemptCallCount);
        Assert.Equal(0, queue.ItemsToClaim[0].Attempts);
    }

    /// <summary>打ち切りの途中で OperationCanceledException 以外の例外が出ても、失敗に数えずに手放す。</summary>
    [Fact]
    public async Task StopAsync_WhenAbortedWorkThrowsOtherException_AbandonsWithoutFailing()
    {
        // Arrange
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queue = new FakeWorkerQueue { ItemsToClaim = [NewStartItem()] };
        var executions = new RecordingExecutionService { AwaitLocalLoadGate = gate, AwaitLocalLoadIgnoresCancellation = true };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        var sut = CreateSut(provider, new WorkerRuntimeOptions { DrainTimeout = TimeSpan.Zero, MaxAttempts = 1 });
        await sut.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => executions.ConcurrentAwaitLocalLoad == 1, TimeSpan.FromSeconds(5));

        // Act
        var stop = sut.StopAsync(CancellationToken.None);
        await Task.Delay(TimeSpan.FromMilliseconds(200));
        gate.SetException(new InvalidOperationException("connection closed"));
        await stop.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(1, queue.ReleaseWithoutCountingAttemptCallCount);
        Assert.Empty(executions.EndedFailureCodes);
        Assert.Equal(0, queue.CompleteCallCount);
    }

    /// <summary>所有の解放に失敗しても、work item は Release して止まる。</summary>
    [Fact]
    public async Task StopAsync_WhenAbortedAndEndOwnershipFails_StillReleasesWorkItem()
    {
        // Arrange
        var queue = new FakeWorkerQueue { ItemsToClaim = [NewStartItem()] };
        var executions = new RecordingExecutionService
        {
            AwaitLocalLoadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            EndOwnedSessionException = new InvalidOperationException("end failed")
        };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        var sut = CreateSut(provider, new WorkerRuntimeOptions { DrainTimeout = TimeSpan.Zero });
        await sut.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => executions.ConcurrentAwaitLocalLoad == 1, TimeSpan.FromSeconds(5));

        // Act
        await sut.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(1, executions.AbandonCalls);
        Assert.Equal(1, queue.ReleaseWithoutCountingAttemptCallCount);
    }

    /// <summary>heartbeat の失敗で lease を失った後に打ち切られたら、ほかの Worker が取っているかもしれないので手放さない。</summary>
    [Fact]
    public async Task StopAsync_WhenLeaseLostBeforeAbort_DoesNotReleaseWorkItem()
    {
        // Arrange: heartbeat は 20 秒後に失敗する。処理はそれでも抜けず、打ち切りの後に抜ける
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queue = new FakeWorkerQueue { ItemsToClaim = [NewStartItem()], RenewLeaseResult = false };
        var executions = new RecordingExecutionService { AwaitLocalLoadGate = gate, AwaitLocalLoadIgnoresCancellation = true };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        var sut = CreateSut(provider, new WorkerRuntimeOptions { DrainTimeout = TimeSpan.Zero });
        await sut.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => queue.RenewLeaseCallCount > 0, TimeSpan.FromSeconds(30));

        // Act
        var stop = sut.StopAsync(CancellationToken.None);
        await Task.Delay(TimeSpan.FromMilliseconds(200));
        gate.SetCanceled();
        await stop.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(1, queue.RenewLeaseCallCount);
        Assert.Equal(0, queue.ReleaseCallCount);
        Assert.Equal(1, executions.AbandonCalls);
    }

    /// <summary>取得の失敗で再試行を待っている間に停止の合図が来ても、処理中の work item を待つ。</summary>
    [Fact]
    public async Task StopAsync_WhenClaimRetryPending_StillWaitsForInFlightWorkItem()
    {
        // Arrange
        var queue = new FakeWorkerQueue { ItemsToClaim = [NewStartItem()] };
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executions = new RecordingExecutionService { AwaitLocalLoadGate = gate };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        var sut = CreateSut(provider, new WorkerRuntimeOptions { MaxConcurrency = 2 });
        await sut.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => executions.ConcurrentAwaitLocalLoad == 1, TimeSpan.FromSeconds(5));
        queue.ThrowOnClaim = true;
        var claimCallsBeforeThrow = queue.ClaimCallCount;
        await WaitUntilAsync(() => queue.ClaimCallCount >= claimCallsBeforeThrow + 2, TimeSpan.FromSeconds(5));

        // Act
        var stop = sut.StopAsync(CancellationToken.None);
        var stoppedBeforeCompletion = await Task.WhenAny(stop, Task.Delay(TimeSpan.FromMilliseconds(200))) == stop;
        gate.SetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.False(stoppedBeforeCompletion);
        Assert.Equal(1, queue.CompleteCallCount);
    }

    /// <summary>処理中の work item が無ければ、上限時間を待たずにすぐ止まる。</summary>
    [Fact]
    public async Task StopAsync_WhenNothingInFlight_StopsImmediately()
    {
        // Arrange
        var queue = new FakeWorkerQueue();
        await using var provider = BuildProvider(queue, new RecordingExecutionService(), new StubPlatformDataAccess());
        var sut = CreateSut(provider);
        await sut.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => queue.ClaimCallCount >= 1, TimeSpan.FromSeconds(5));

        // Act
        var stop = sut.StopAsync(CancellationToken.None);

        // Assert
        await stop.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(stop.IsCompletedSuccessfully);
    }

    /// <summary>ドレイン中に届いた、載せている実行の Cancel を適用し、その実行を降ろして止まる。</summary>
    [Fact]
    public async Task StopAsync_WhenCancelForLoadedExecutionArrivesWhileDraining_AppliesCancel()
    {
        // Arrange
        var start = NewStartItem();
        var queue = new FakeWorkerQueue { ItemsToClaim = [start] };
        var executions = new RecordingExecutionService
        {
            AwaitLocalLoadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        var sut = CreateSut(provider);
        await sut.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => executions.ConcurrentAwaitLocalLoad == 1, TimeSpan.FromSeconds(5));

        // Act
        var stop = sut.StopAsync(CancellationToken.None);
        await WaitUntilAsync(() => queue.ClaimForExecutionsCallCount > 0, TimeSpan.FromSeconds(5));
        queue.ItemsToClaim = [start, NewCancelItem(start.ExecutionId)];
        await stop.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert: Cancel と Start の work item がどちらも Complete される
        Assert.True(executions.CancelCalls >= 1);
        Assert.Equal(2, queue.CompleteCallCount);
        Assert.Equal(0, queue.ReleaseCallCount);
        Assert.Equal(1, executions.BeginOwnedSessionCalls);
    }

    /// <summary>
    /// 割り込まれた側の 2 回目の Cancel が「すでに終端で Engine に無い」と断られても、Start の work item を Complete し、失敗にしない。
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_WhenInterruptedCancelFindsExecutionAlreadyTerminal_CompletesStartWorkItem()
    {
        // Arrange
        var start = NewStartItem();
        var queue = new FakeWorkerQueue { ItemsToClaim = [start] };
        var executions = new RecordingExecutionService
        {
            AwaitLocalLoadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            CancelExceptionAfterFirst = new ArgumentException("already terminal"),
            ExecutionStatus = ExecutionProjectionStatuses.Cancelled
        };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        var sut = CreateSut(provider);
        await sut.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => executions.ConcurrentAwaitLocalLoad == 1, TimeSpan.FromSeconds(5));

        // Act
        queue.ItemsToClaim = [start, NewCancelItem(start.ExecutionId)];
        await WaitUntilAsync(() => queue.CompleteCallCount >= 2, TimeSpan.FromSeconds(5));
        await sut.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(2, executions.CancelCalls);
        Assert.Equal(2, queue.CompleteCallCount);
        Assert.Equal(0, queue.ReleaseCallCount);
        Assert.Equal(1, executions.EndOwnedSessionCalls);
    }

    /// <summary>
    /// 再開の記録の間にローカルの Cancel の割り込みが入っても、記録が終わってから割り込みが効き、Cancel を適用し直して再開の work item を Complete する（要件2.2）。
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_WhenLocalCancelInterruptsResumeRecord_CompletesResumeAfterRecord()
    {
        // Arrange
        var resume = NewEventResumeItem();
        var queue = new FakeWorkerQueue { ItemsToClaim = [resume] };
        var resumeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executions = new RecordingExecutionService
        {
            ResumeGate = resumeGate,
            AwaitLocalLoadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        var sut = CreateSut(provider);
        await sut.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => executions.ResumeCalls == 1, TimeSpan.FromSeconds(5));

        // Act
        queue.ItemsToClaim = [resume, NewCancelItem(resume.ExecutionId)];
        await WaitUntilAsync(() => queue.CompleteCallCount >= 1, TimeSpan.FromSeconds(5));
        var completedBeforeRecordFinished = queue.CompleteCallCount;
        resumeGate.SetResult();
        await WaitUntilAsync(() => queue.CompleteCallCount >= 2, TimeSpan.FromSeconds(5));
        await sut.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        // Assert: 記録の間に Complete されたのは Cancel の work item だけ。記録の後に Cancel を適用し直して、再開の work item も Complete する。
        Assert.Equal(1, completedBeforeRecordFinished);
        Assert.Equal(2, queue.CompleteCallCount);
        Assert.Equal(2, executions.CancelCalls);
        Assert.Equal(0, queue.ReleaseCallCount);
    }

    /// <summary>
    /// 再開の記録が上限を超えて <see cref="TimeoutException"/> になったら、lease の喪失と取り違えず、失敗として試行に数えて Release し、所有のセッションを終える。
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_WhenResumeRecordTimesOut_ReleasesCountingAttemptAndEndsSession()
    {
        // Arrange
        var resume = NewEventResumeItem();
        var queue = new FakeWorkerQueue { ItemsToClaim = [resume] };
        var resumeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        resumeGate.SetException(new TimeoutException("applied resume record exceeded the limit"));
        var executions = new RecordingExecutionService { ResumeGate = resumeGate };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        var sut = CreateSut(provider);

        // Act
        await sut.StartAsync(CancellationToken.None);
        await WaitUntilAsync(
            () => queue.ReleaseCallCount > 0 && executions.EndOwnedSessionCalls > 0,
            TimeSpan.FromSeconds(5));
        await sut.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(1, queue.ReleaseCallCount);
        Assert.Equal(0, queue.ReleaseWithoutCountingAttemptCallCount);
        Assert.Equal(0, queue.CompleteCallCount);
        Assert.Equal(1, executions.EndOwnedSessionCalls);
    }

    /// <summary>2 回目の Cancel が断られても、実行が終端でなければ Start の work item を Complete せず Release する（別の異常を終端と取り違えない）。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenInterruptedCancelFailsForNonTerminalExecution_ReleasesStartWorkItem()
    {
        // Arrange
        var start = NewStartItem();
        var queue = new FakeWorkerQueue { ItemsToClaim = [start] };
        var executions = new RecordingExecutionService
        {
            AwaitLocalLoadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            CancelExceptionAfterFirst = new ArgumentException("no runtime checkpoint"),
            ExecutionStatus = ExecutionProjectionStatuses.Running
        };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        var sut = CreateSut(provider);
        await sut.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => executions.ConcurrentAwaitLocalLoad == 1, TimeSpan.FromSeconds(5));

        // Act
        queue.ItemsToClaim = [start, NewCancelItem(start.ExecutionId)];
        await WaitUntilAsync(() => executions.EndOwnedSessionCalls >= 1, TimeSpan.FromSeconds(5));
        await sut.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        // Assert: Complete されたのは Cancel の work item だけ。
        Assert.Equal(2, executions.CancelCalls);
        Assert.Equal(1, queue.CompleteCallCount);
        Assert.Equal(1, queue.ReleaseCallCount);
    }

    /// <summary>ドレイン中は、載せていない実行の Cancel を取得しない。</summary>
    [Fact]
    public async Task StopAsync_WhenCancelForOtherExecutionArrivesWhileDraining_DoesNotClaimIt()
    {
        // Arrange
        var start = NewStartItem();
        var queue = new FakeWorkerQueue { ItemsToClaim = [start] };
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executions = new RecordingExecutionService { AwaitLocalLoadGate = gate };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        var sut = CreateSut(provider);
        await sut.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => executions.ConcurrentAwaitLocalLoad == 1, TimeSpan.FromSeconds(5));

        // Act
        var stop = sut.StopAsync(CancellationToken.None);
        await WaitUntilAsync(() => queue.ClaimForExecutionsCallCount > 0, TimeSpan.FromSeconds(5));
        var other = NewCancelItem(Guid.NewGuid());
        queue.ItemsToClaim = [start, other];
        var claimCalls = queue.ClaimForExecutionsCallCount;
        await WaitUntilAsync(() => queue.ClaimForExecutionsCallCount > claimCalls, TimeSpan.FromSeconds(5));
        gate.SetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(0, other.Attempts);
        Assert.Equal(0, executions.CancelCalls);
        Assert.Equal(1, queue.CompleteCallCount);
    }

    /// <summary>ドレイン中に取った Cancel の実行がもう載っていなければ、載せ直さずに、試行に数えないで Release する。</summary>
    [Fact]
    public async Task StopAsync_WhenClaimedCancelIsNoLongerLoaded_ReleasesWithoutLoading()
    {
        // Arrange
        var queue = new FakeWorkerQueue { ItemsToClaim = [NewStartItem()] };
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executions = new RecordingExecutionService { AwaitLocalLoadGate = gate };
        await using var provider = BuildProvider(queue, executions, new StubPlatformDataAccess());
        var sut = CreateSut(provider);
        await sut.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => executions.ConcurrentAwaitLocalLoad == 1, TimeSpan.FromSeconds(5));
        queue.ForeignItemForDrainClaim = NewCancelItem(Guid.NewGuid());

        // Act
        var stop = sut.StopAsync(CancellationToken.None);
        await WaitUntilAsync(() => queue.ReleaseWithoutCountingAttemptCallCount > 0, TimeSpan.FromSeconds(5));
        gate.SetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(1, queue.ReleaseWithoutCountingAttemptCallCount);
        Assert.Equal(0, executions.CancelCalls);
        Assert.Equal(1, executions.BeginOwnedSessionCalls);
    }

    /// <summary>並列数の枠を使い切っていても、動いている実行への再開を、所有のセッションを重ねずに適用し、work item を Complete する。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenResumeArrivesForRunningExecution_AppliesWithoutSecondSession()
    {
        // Arrange
        var resumer = new FakeLoadedExecutionResumer();
        await using var run = await RunningStart.BeginAsync(resumer);
        var resume = NewEventResumeItem(run.Start.ExecutionId);

        // Act
        run.Queue.ItemsToClaim = [run.Start, resume];
        await WaitUntilAsync(() => run.Queue.CompleteCallCount > 0, TimeSpan.FromSeconds(5));
        var completedWhileRunning = run.Queue.CompleteCallCount;
        await run.FinishAsync();

        // Assert
        Assert.Equal(1, completedWhileRunning);
        Assert.Equal([(run.Start.ExecutionId, "wait-1", "Go", (Guid?)resume.WorkItemId)], resumer.Calls);
        Assert.Equal(1, run.Executions.BeginOwnedSessionCalls);
        Assert.Equal(0, run.Executions.ResumeCalls);
    }

    /// <summary>動いている実行への再開を適用できなかったら（降りたか、保存できなかった）、Complete せず、試行に数えずに戻す。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenLoadedResumeIsNotSaved_ReleasesWithoutCounting()
    {
        // Arrange
        await using var run = await RunningStart.BeginAsync(new FakeLoadedExecutionResumer { Result = () => Task.FromResult(false) });
        var resume = NewEventResumeItem(run.Start.ExecutionId);

        // Act
        run.Queue.ItemsToClaim = [run.Start, resume];
        await WaitUntilAsync(() => run.Queue.ReleaseWithoutCountingAttemptCallCount > 0, TimeSpan.FromSeconds(5));
        var completedWhileRunning = run.Queue.CompleteCallCount;
        await run.FinishAsync();

        // Assert
        Assert.Equal(0, completedWhileRunning);
        Assert.Equal(1, run.Queue.ReleaseWithoutCountingAttemptCallCount);
        Assert.Equal(0, resume.Attempts);
    }

    /// <summary>動いている実行への再開が例外になったら、試行の上限でも、実行を失敗にせず、再開も捨てずに、数えずに戻す。</summary>
    /// <param name="losesOwnership">所有の喪失なら true。ほかの例外なら false。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_WhenLoadedResumeThrowsAtMaxAttempts_ReleasesWithoutFailing(bool losesOwnership)
    {
        // Arrange
        Exception exception = losesOwnership ? new ExecutionOwnershipLostException() : new InvalidOperationException("db is down");
        await using var run = await RunningStart.BeginAsync(
            new FakeLoadedExecutionResumer { Result = () => Task.FromException<bool>(exception) });
        var resume = NewEventResumeItem(run.Start.ExecutionId);
        resume.Attempts = 20;

        // Act
        run.Queue.ItemsToClaim = [run.Start, resume];
        await WaitUntilAsync(() => run.Queue.ReleaseWithoutCountingAttemptCallCount > 0, TimeSpan.FromSeconds(5));
        var completedWhileRunning = run.Queue.CompleteCallCount;
        await run.FinishAsync();

        // Assert
        Assert.Equal(0, completedWhileRunning);
        Assert.Equal(1, run.Queue.ReleaseWithoutCountingAttemptCallCount);
        Assert.Empty(run.Executions.EndedFailureCodes);
    }

    /// <summary>一時停止中のテナントの実行へ再開が届いても、動いている実行を取り消さず、再開も捨てずに戻す。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenLoadedResumeTenantSuspended_ReleasesWithoutCancelling()
    {
        // Arrange
        var resumer = new FakeLoadedExecutionResumer();
        await using var run = await RunningStart.BeginAsync(resumer);
        run.Platform.TenantToReturn = run.Platform.TenantToReturn! with { Lifecycle = TenantLifecycle.Suspended };

        // Act
        run.Queue.ItemsToClaim = [run.Start, NewEventResumeItem(run.Start.ExecutionId)];
        await WaitUntilAsync(
            () => run.Queue.ReleaseWithoutCountingAttemptCallCount > 0 || run.Queue.CompleteCallCount > 0,
            TimeSpan.FromSeconds(5));
        var completedWhileRunning = run.Queue.CompleteCallCount;
        await run.FinishAsync();

        // Assert
        Assert.Equal(0, completedWhileRunning);
        Assert.Empty(resumer.Calls);
        Assert.Equal(0, run.Executions.CancelCalls);
    }

    /// <summary>一時停止中のテナントでも、動いている実行への Cancel は適用する。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenLoadedCancelTenantSuspended_AppliesCancel()
    {
        // Arrange
        await using var run = await RunningStart.BeginAsync(new FakeLoadedExecutionResumer());
        run.Platform.TenantToReturn = TenantIn(TenantLifecycle.Suspended);

        // Act
        run.Queue.ItemsToClaim = [run.Start, NewCancelItem(run.Start.ExecutionId)];
        await WaitUntilAsync(() => run.Queue.CompleteCallCount > 0, TimeSpan.FromSeconds(5));
        await run.FinishAsync();

        // Assert
        Assert.InRange(run.Executions.CancelCalls, 1, 2);
        Assert.Equal(0, run.Queue.ReleaseWithoutCountingAttemptCallCount);
    }

    /// <summary>分岐の子の終わりの通知は、所有のセッションを開いて処理するので、動いている実行へは適用せずに戻す。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenChildCompletedArrivesForRunningExecution_DoesNotApplyToEngine()
    {
        // Arrange
        var resumer = new FakeLoadedExecutionResumer();
        await using var run = await RunningStart.BeginAsync(resumer);

        // Act
        run.Queue.ItemsToClaim = [run.Start, NewEventResumeItem(run.Start.ExecutionId, ExecutionWaitEventNames.ChildCompleted)];
        await WaitUntilAsync(() => run.Queue.ReleaseWithoutCountingAttemptCallCount > 0, TimeSpan.FromSeconds(5));
        await run.FinishAsync();

        // Assert
        Assert.Empty(resumer.Calls);
        Assert.Equal(1, run.Queue.ReleaseWithoutCountingAttemptCallCount);
    }

    /// <summary>ドレイン中は、動いている実行への再開を取らない（新しい Action が始まり、ドレインが延びるため）。</summary>
    [Fact]
    public async Task StopAsync_WhileDraining_DoesNotClaimResumeOfRunningExecution()
    {
        // Arrange
        var resumer = new FakeLoadedExecutionResumer();
        await using var run = await RunningStart.BeginAsync(resumer);

        // Act
        var stop = run.Sut.StopAsync(CancellationToken.None);
        await Task.Delay(TimeSpan.FromMilliseconds(300));
        run.Queue.ItemsToClaim = [run.Start, NewEventResumeItem(run.Start.ExecutionId)];
        await Task.Delay(TimeSpan.FromMilliseconds(1200));
        run.Gate.SetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Empty(resumer.Calls);
        Assert.Equal(1, run.Queue.CompleteCallCount);
    }

    /// <summary>開始の work item を 1 つ動かしたままにした Worker（並列数は 1）。</summary>
    private sealed class RunningStart : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;

        private RunningStart(ILoadedExecutionResumer resumer)
        {
            Queue = new FakeWorkerQueue { ItemsToClaim = [Start] };
            Executions = new RecordingExecutionService { AwaitLocalLoadGate = Gate };
            _provider = BuildProvider(Queue, Executions, Platform, loadedResumer: resumer);
            Sut = CreateSut(_provider, new WorkerRuntimeOptions { MaxConcurrency = 1, MaxAttempts = 20 });
        }

        public ExecutionWorkItemRow Start { get; } = NewStartItem();

        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public FakeWorkerQueue Queue { get; }

        public RecordingExecutionService Executions { get; }

        public StubPlatformDataAccess Platform { get; } = new();

        public ExecutionWorkItemWorkerHostedService Sut { get; }

        public static async Task<RunningStart> BeginAsync(ILoadedExecutionResumer resumer)
        {
            var run = new RunningStart(resumer);
            await run.Sut.StartAsync(CancellationToken.None);
            await WaitUntilAsync(() => run.Executions.ConcurrentAwaitLocalLoad == 1, TimeSpan.FromSeconds(5));
            return run;
        }

        /// <summary>動かしていた開始を終わらせ、Worker を止める。</summary>
        public async Task FinishAsync()
        {
            Gate.TrySetResult();
            await Sut.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }

        public async ValueTask DisposeAsync()
        {
            Sut.Dispose();
            await _provider.DisposeAsync();
        }
    }

    /// <summary>すぐ取得できる Cancel の work item を作る。</summary>
    private static ExecutionWorkItemRow NewCancelItem(Guid executionId) =>
        new()
        {
            WorkItemId = Guid.NewGuid(),
            ExecutionId = executionId,
            Kind = ExecutionWorkItemKinds.Cancel,
            Payload = "{}",
            AvailableAt = DateTime.UtcNow,
            Attempts = 0,
            CreatedAt = DateTime.UtcNow
        };

    /// <summary>待機を再開する Resume（<c>mode=event</c>）の work item を作る。</summary>
    private static ExecutionWorkItemRow NewEventResumeItem(Guid? executionId = null, string eventName = "Go") =>
        new()
        {
            WorkItemId = Guid.NewGuid(),
            ExecutionId = executionId ?? Guid.NewGuid(),
            Kind = ExecutionWorkItemKinds.Resume,
            Payload = JsonSerializer.Serialize(
                new ExecutionResumeWorkItemPayload(ExecutionResumeWorkItemModes.Event, NodeId: "wait-1", EventName: eventName),
                ExecutionWorkItemPayloadJson.Options),
            AvailableAt = DateTime.UtcNow,
            Attempts = 0,
            CreatedAt = DateTime.UtcNow
        };

    /// <summary>すぐ取得できる Start の work item を作る。</summary>
    private static ExecutionWorkItemRow NewStartItem()
    {
        var executionId = Guid.NewGuid();
        using var inputDoc = JsonDocument.Parse("{}");
        return new ExecutionWorkItemRow
        {
            WorkItemId = Guid.NewGuid(),
            ExecutionId = executionId,
            Kind = ExecutionWorkItemKinds.Start,
            Payload = JsonSerializer.Serialize(
                new ExecutionStartWorkItemPayload(
                    executionId,
                    new StartExecutionRequest { DefinitionId = "d1", Input = inputDoc.RootElement }),
                ExecutionWorkItemPayloadJson.Options),
            AvailableAt = DateTime.UtcNow,
            Attempts = 0,
            CreatedAt = DateTime.UtcNow
        };
    }

    /// <summary>定期の掃除は、上限より長く残った Engine だけを降ろす。</summary>
    [Fact]
    public async Task SweepLeftoverEngines_UnloadsOnlyExpired()
    {
        // Arrange
        var expired = Guid.NewGuid();
        var recent = Guid.NewGuid();
        var ownership = new ExecutionOwnershipTracker();
        ownership.ClearLeavingEngine(expired, 1, DateTime.UtcNow.AddMinutes(-11));
        ownership.ClearLeavingEngine(recent, 1, DateTime.UtcNow);
        var (engine, unloads) = UnloadRecordingEngine.Create();
        await using var provider = BuildSweepProvider(engine, ownership);
        using var sut = CreateSut(provider);

        // Act
        sut.SweepLeftoverEngines();

        // Assert
        Assert.Equal([expired.ToString()], unloads.Attempted);
        Assert.Equal(1, ownership.GetEngineGenerationOrNull(recent));
    }

    /// <summary>1 件を降ろせなくても、残りの実行を降ろす。</summary>
    [Fact]
    public async Task SweepLeftoverEngines_WhenOneUnloadFails_ContinuesWithOthers()
    {
        // Arrange
        var failing = Guid.NewGuid();
        var other = Guid.NewGuid();
        var ownership = new ExecutionOwnershipTracker();
        ownership.ClearLeavingEngine(failing, 1, DateTime.UtcNow.AddMinutes(-11));
        ownership.ClearLeavingEngine(other, 1, DateTime.UtcNow.AddMinutes(-11));
        var (engine, unloads) = UnloadRecordingEngine.Create();
        unloads.FailingExecutionId = failing.ToString();
        await using var provider = BuildSweepProvider(engine, ownership);
        using var sut = CreateSut(provider);

        // Act
        sut.SweepLeftoverEngines();

        // Assert
        Assert.Equal(
            new[] { failing.ToString(), other.ToString() }.Order(),
            unloads.Attempted.Order());
    }

    /// <summary>掃除の準備に失敗しても例外を漏らさない。漏れると Worker のループごと止まる。</summary>
    [Fact]
    public async Task SweepLeftoverEngines_WhenCleanerCannotBeResolved_DoesNotThrow()
    {
        // Arrange
        await using var provider = new ServiceCollection().BuildServiceProvider();
        using var sut = CreateSut(provider);

        // Act
        var exception = Record.Exception(sut.SweepLeftoverEngines);

        // Assert
        Assert.Null(exception);
    }

    private static ServiceProvider BuildSweepProvider(IExecutionEngine engine, ExecutionOwnershipTracker ownership)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(engine);
        services.AddSingleton(ownership);
        services.AddScoped<LeftoverEngineCleaner>();
        return services.BuildServiceProvider();
    }

    /// <summary>どの実行も載っていると答え、降ろす呼び出しを記録するフェイクの Engine。</summary>
#pragma warning disable CA1852 // DispatchProxy は実行時に派生型を作るので、sealed にできない
    internal class UnloadRecordingEngine : DispatchProxy
#pragma warning restore CA1852
    {
        /// <summary>降ろそうとした実行。失敗したものも含む。</summary>
        public List<string> Attempted { get; } = [];

        /// <summary>降ろすときに例外にする実行。</summary>
        public string? FailingExecutionId { get; set; }

        /// <summary>Engine と、その記録を作る。</summary>
        internal static (IExecutionEngine Engine, UnloadRecordingEngine Recorder) Create()
        {
            var engine = Create<IExecutionEngine, UnloadRecordingEngine>();
            return (engine, (UnloadRecordingEngine)(object)engine);
        }

        /// <inheritdoc />
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var executionId = (string)args![0]!;
            switch (targetMethod!.Name)
            {
                case nameof(IExecutionEngine.GetSnapshot):
                    return new ExecutionSnapshot
                    {
                        ExecutionId = executionId,
                        WorkflowName = "wf",
                        ActiveStates = [],
                        IsCompleted = false,
                        IsCancelled = false,
                        IsFailed = false
                    };
                case nameof(IExecutionEngine.Abort):
                    // 手放すときは Abort してから Unload する。Abort は記録しない。
                    return null;
                case nameof(IExecutionEngine.Unload):
                    Attempted.Add(executionId);
                    return executionId == FailingExecutionId
                        ? throw new InvalidOperationException("unload failed")
                        : true;
                default:
                    throw new NotSupportedException(targetMethod.Name);
            }
        }
    }

    private static ServiceProvider BuildProvider(
        IExecutionWorkQueue queue,
        IExecutionService executions,
        IPlatformDataAccess platform,
        ITenantContextAccessor? tenantContext = null,
        ILoadedExecutionResumer? loadedResumer = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(queue);
        services.AddSingleton(loadedResumer ?? new FakeLoadedExecutionResumer { HasActiveWait = false });
        services.AddSingleton(platform);
        services.AddSingleton(tenantContext ?? new SettableTenantContextAccessor());
        services.AddSingleton(executions);
        return services.BuildServiceProvider();
    }

    private static ExecutionWorkItemWorkerHostedService CreateSut(
        IServiceProvider provider,
        WorkerRuntimeOptions? worker = null,
        IUnexpectedExceptionReporter? unexpectedExceptions = null,
        IHostApplicationLifetime? lifetime = null,
        ILogger<ExecutionWorkItemWorkerHostedService>? logger = null) =>
        new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            logger ?? NullLogger<ExecutionWorkItemWorkerHostedService>.Instance,
            new FixedIdGenerator(),
            Options.Create(worker ?? new WorkerRuntimeOptions()),
            unexpectedExceptions ?? NullUnexpectedExceptionReporter.Instance,
            TimeProvider.System,
            lifetime ?? new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance));

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow.Add(timeout);
        while (!predicate() && DateTime.UtcNow < deadline)
            await Task.Delay(20, CancellationToken.None);
    }

    private sealed class FixedIdGenerator : IIdGenerator
    {
        public Guid NewSequentialGuid() => Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        public Guid NewRandomGuid() => Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    }

    private sealed class StubPlatformDataAccess : IPlatformDataAccess
    {
        public ExecutionTenantLookup? TenantToReturn { get; set; } = new(
            TestTenantIds.T1TenantId,
            "t1",
            TenantLifecycle.Active);

        /// <summary>設定すると、実行のテナントの解決がこの例外で失敗する。</summary>
        public Exception? FindTenantException { get; set; }

        public Task<ExecutionTenantLookup?> FindExecutionTenantAsync(
            Guid executionId,
            CancellationToken cancellationToken) =>
            FindTenantException is { } exception
                ? Task.FromException<ExecutionTenantLookup?>(exception)
                : Task.FromResult(TenantToReturn);

        public Task<TenantRow?> FindTenantByKeyAsync(string tenantKey, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<TenantRow?> FindTenantByIdAsync(Guid tenantId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<TenantRow>> ListActiveTenantsAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<TenantLimitOverride>> ListTenantLimitOverridesAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<LoginCredentialLookup?> FindLoginCredentialAsync(
            string tenantKey,
            string username,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<LoginCredentialLookup?> FindUserPrincipalAsync(
            Guid tenantId,
            Guid principalId,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> TryUpdateUserPasswordHashAsync(
            Guid tenantId,
            Guid userId,
            string passwordHash,
            AuditRecord auditRecord,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ApiKeyCredentialLookup?> FindApiKeyCredentialAsync(
            string keyPrefix,
            string keyHash,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task TouchApiKeyLastUsedAsync(Guid apiKeyId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task EnsureDefaultTenantAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task EnsurePermissionCatalogAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> IsTenantAdminAsync(Guid principalId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<string>> ExpandPrincipalPermissionKeysAsync(
            Guid principalId,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<PrincipalRow?> FindPrincipalAsync(Guid principalId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<GroupSnapshot>> GetGroupSnapshotsForPrincipalAsync(
            Guid principalId,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class FakeWorkerQueue : IExecutionWorkQueue
    {
        private readonly HashSet<Guid> _claimed = [];

        // Worker は item を並行に処理するため、呼び出しカウンタは Interlocked で加算する（++ は加算が失われる）。
        private int _claimCallCount;
        private int _completeCallCount;
        private int _releaseCallCount;
        private int _releaseWithoutCountingAttemptCallCount;
        private int _renewLeaseCallCount;
        private int _claimForExecutionsCallCount;

        public List<ExecutionWorkItemRow> ItemsToClaim { get; set; } = [];
        public List<string>? OperationLog { get; set; }
        public int ClaimCallCount => Volatile.Read(ref _claimCallCount);
        public int CompleteCallCount => Volatile.Read(ref _completeCallCount);
        public int ReleaseCallCount => Volatile.Read(ref _releaseCallCount);
        public int ReleaseWithoutCountingAttemptCallCount => Volatile.Read(ref _releaseWithoutCountingAttemptCallCount);
        public bool RequeueOnReleaseWithoutCountingAttempt { get; set; }

        /// <summary>最後に試行に数えずに戻したとき、取り直せるまでの間隔。</summary>
        public TimeSpan LastReleaseDelay { get; private set; }

        /// <summary>設定すると、試行に数えずに戻す呼び出しがこの例外で失敗する。</summary>
        public Exception? ReleaseWithoutCountingAttemptException { get; set; }
        public bool RenewLeaseResult { get; set; } = true;
        public bool ThrowOnClaim { get; set; }
        public Exception? RenewLeaseException { get; set; }
        public int ClaimForExecutionsCallCount => Volatile.Read(ref _claimForExecutionsCallCount);

        /// <summary>実行 ID で絞った取得が 1 回だけ返す work item（取得の直後に実行が降りた場合の再現）。</summary>
        public ExecutionWorkItemRow? ForeignItemForDrainClaim { get; set; }
        public int RenewLeaseCallCount => Volatile.Read(ref _renewLeaseCallCount);

        /// <summary>手放す処理の呼び出しを、順に残す先。</summary>
        public System.Collections.Concurrent.ConcurrentQueue<string>? AbandonLog { get; set; }

        public Task EnqueueAsync(ExecutionWorkItemRow item, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task EnqueueAsync(ICoreUnitOfWork uow, ExecutionWorkItemRow item, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task EnqueueManyAsync(IReadOnlyList<ExecutionWorkItemRow> items, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task EnqueueManyAsync(
            ICoreUnitOfWork uow,
            IReadOnlyList<ExecutionWorkItemRow> items,
            CancellationToken ct) =>
            throw new NotImplementedException();

        public Task<IReadOnlyList<ExecutionWorkItemRow>> ClaimForExecutionsAsync(
            string leaseOwner,
            DateTime utcNow,
            TimeSpan leaseDuration,
            int limit,
            IReadOnlyList<string>? kinds,
            IReadOnlyCollection<Guid> executionIds,
            CancellationToken ct)
        {
            Interlocked.Increment(ref _claimForExecutionsCallCount);
            if (ForeignItemForDrainClaim is { } foreign)
            {
                ForeignItemForDrainClaim = null;
                return Task.FromResult<IReadOnlyList<ExecutionWorkItemRow>>([foreign]);
            }

            return ClaimCore(limit, kinds, executionIds);
        }

        public Task<IReadOnlyList<ExecutionWorkItemRow>> ClaimAsync(
            string leaseOwner,
            DateTime utcNow,
            TimeSpan leaseDuration,
            int limit,
            IReadOnlyList<string>? kinds,
            CancellationToken ct)
        {
            _ = leaseOwner;
            _ = utcNow;
            _ = leaseDuration;
            ct.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _claimCallCount);
            if (ThrowOnClaim)
                throw new InvalidOperationException("claim failed");

            return ClaimCore(limit, kinds, executionIds: null);
        }

        private Task<IReadOnlyList<ExecutionWorkItemRow>> ClaimCore(
            int limit,
            IReadOnlyList<string>? kinds,
            IReadOnlyCollection<Guid>? executionIds)
        {
            var pending = ItemsToClaim.Where(item =>
                !_claimed.Contains(item.WorkItemId)
                && (executionIds is null || executionIds.Contains(item.ExecutionId)));
            if (kinds is { Count: > 0 })
            {
                pending = pending.Where(item =>
                    kinds.Contains(item.Kind, StringComparer.Ordinal));
            }

            var batch = pending.Take(limit).ToList();
            foreach (var item in batch)
            {
                item.Attempts += 1;
                _claimed.Add(item.WorkItemId);
            }

            return Task.FromResult<IReadOnlyList<ExecutionWorkItemRow>>(batch);
        }

        public Task CompleteAsync(Guid workItemId, string leaseOwner, CancellationToken ct)
        {
            Interlocked.Increment(ref _completeCallCount);
            OperationLog?.Add($"complete:{workItemId:D}");
            return Task.CompletedTask;
        }

        public Task CompleteIncompleteStartItemsAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct) =>
            Task.CompletedTask;

        public Task<bool> RenewLeaseAsync(
            Guid workItemId,
            string leaseOwner,
            DateTime utcNow,
            TimeSpan leaseDuration,
            CancellationToken ct)
        {
            Interlocked.Increment(ref _renewLeaseCallCount);
            if (RenewLeaseException is { } renewEx)
                throw renewEx;
            return Task.FromResult(RenewLeaseResult);
        }

        public Task ReleaseAsync(
            Guid workItemId,
            string leaseOwner,
            DateTime availableAt,
            CancellationToken ct)
        {
            Interlocked.Increment(ref _releaseCallCount);
            return Task.CompletedTask;
        }

        public Task ReleaseWithoutCountingAttemptAsync(
            Guid workItemId,
            string leaseOwner,
            DateTime availableAt,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            LastReleaseDelay = availableAt - DateTime.UtcNow;
            Interlocked.Increment(ref _releaseWithoutCountingAttemptCallCount);
            if (ReleaseWithoutCountingAttemptException is { } releaseException)
                return Task.FromException(releaseException);
            AbandonLog?.Enqueue("release");
            Interlocked.Increment(ref _releaseCallCount);
            var item = ItemsToClaim.Find(row => row.WorkItemId == workItemId);
            if (item is not null && item.Attempts > 0)
                item.Attempts -= 1;
            if (RequeueOnReleaseWithoutCountingAttempt)
                _claimed.Remove(workItemId);
            return Task.CompletedTask;
        }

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

    /// <summary>載せている実行への再開を記録する。</summary>
    private sealed class FakeLoadedExecutionResumer : ILoadedExecutionResumer
    {
        /// <summary>載せている実行が、どれも待機を持つと答えるか。</summary>
        public bool HasActiveWait { get; init; } = true;

        /// <summary>適用の結果。例外にするときは、例外を返す Task。</summary>
        public Func<Task<bool>> Result { get; init; } = () => Task.FromResult(true);

        /// <summary>再開の呼び出し。</summary>
        public System.Collections.Concurrent.ConcurrentQueue<(Guid ExecutionId, string NodeId, string EventName, Guid? WorkItemId)> Calls { get; } = new();

        public IReadOnlyList<Guid> FindWithActiveWait(IReadOnlyCollection<Guid> executionIds) =>
            HasActiveWait ? [.. executionIds] : [];

        public Task<bool> TryResumeAsync(
            Guid executionId,
            string nodeId,
            string eventName,
            CommandRequestContext requestContext,
            CancellationToken ct)
        {
            Calls.Enqueue((executionId, nodeId, eventName, requestContext.WorkItemId));
            return Result();
        }
    }

    private sealed class RecordingExecutionService : IExecutionService
    {
        private int _awaitLocalInFlight;

        // Worker は item を並行に処理するため、呼び出しカウンタは Interlocked で加算する（++ は加算が失われる）。
        private int _beginOwnedSessionCalls;
        private int _endOwnedSessionCalls;
        private int _executeQueuedStartCalls;
        private int _awaitLocalLoadCalls;
        private int _cancelCalls;
        private int _recoverCalls;
        private int _resumeCalls;
        private int _abandonCalls;
        private int _concurrentAwaitLocalLoadPeak;
        private int _openSessions;
        private int _openSessionPeak;

        public long? BeginGenerationToReturn { get; set; } = 1;

        /// <summary>設定すると、所有の獲得がこの例外で失敗する。</summary>
        public Exception? BeginOwnedSessionException { get; set; }
        public int BeginOwnedSessionCalls => Volatile.Read(ref _beginOwnedSessionCalls);
        public int EndOwnedSessionCalls => Volatile.Read(ref _endOwnedSessionCalls);

        /// <summary>所有つきのセッションが同時に開いていた数の最大（開始の成功で増やし、終了で減らす）。</summary>
        public int OpenSessionPeak => Volatile.Read(ref _openSessionPeak);
        public int ExecuteQueuedStartCalls => Volatile.Read(ref _executeQueuedStartCalls);
        public int AwaitLocalLoadCalls => Volatile.Read(ref _awaitLocalLoadCalls);
        public int ConcurrentAwaitLocalLoad { get; private set; }
        public int ConcurrentAwaitLocalLoadPeak => Volatile.Read(ref _concurrentAwaitLocalLoadPeak);
        public int CancelCalls => Volatile.Read(ref _cancelCalls);
        public List<string>? OperationLog { get; set; }
        public int RecoverCalls => Volatile.Read(ref _recoverCalls);
        public int ResumeCalls => Volatile.Read(ref _resumeCalls);
        public int AbandonCalls => Volatile.Read(ref _abandonCalls);
        /// <summary>続けられない実行を終えるときに渡された失敗理由。Cancel の適用の途中なら null。</summary>
        public System.Collections.Concurrent.ConcurrentQueue<string?> EndedFailureCodes { get; } = new();

        /// <summary>続けられない実行を、この呼び出しで終端にできたことにするか。</summary>
        public bool EndUnrecoverableResult { get; set; } = true;

        /// <summary>設定すると、上限・恒久の失敗を記録したときのテナント ID を <see cref="MarkTenantIds"/> に残す。</summary>
        public ITenantContextAccessor? TenantContext { get; set; }

        /// <summary>上限・恒久の失敗を記録したときに見えたテナント ID（文脈が無ければ null）。</summary>
        public System.Collections.Concurrent.ConcurrentQueue<Guid?> MarkTenantIds { get; } = new();

        /// <summary>設定すると、上限・恒久の失敗の記録がこの例外で失敗する。</summary>
        public Exception? MarkFailureException { get; set; }
        public Exception? CancelException { get; set; }

        /// <summary>設定すると、2 回目以降の CancelAsync がこの例外を投げる。</summary>
        public Exception? CancelExceptionAfterFirst { get; set; }

        /// <summary>実行の投影の status。</summary>
        public string? ExecutionStatus { get; set; }

        public Task<string?> TryGetExecutionStatusByExecutionIdAsync(Guid executionId, CancellationToken ct) =>
            Task.FromResult(ExecutionStatus);

        public Exception? ExecuteQueuedStartException { get; set; }
        public bool ExecuteQueuedStartFailOnce { get; set; }
        public Exception? RecoverException { get; set; }
        public Exception? EndOwnedSessionException { get; set; }
        public TimeSpan? CancelDelay { get; set; }
        public TimeSpan? AwaitLocalLoadDelay { get; set; }
        public TaskCompletionSource? AwaitLocalLoadGate { get; set; }

        /// <summary>true なら <see cref="AwaitLocalLoadGate"/> を待つ間、キャンセルを無視する。</summary>
        public bool AwaitLocalLoadIgnoresCancellation { get; set; }

        /// <summary>手放す処理の呼び出しを、順に残す先。</summary>
        public System.Collections.Concurrent.ConcurrentQueue<string>? AbandonLog { get; set; }

        public Task<long?> BeginOwnedSessionAsync(
            Guid executionId,
            string workerId,
            TimeSpan leaseDuration,
            CancellationToken ct)
        {
            Interlocked.Increment(ref _beginOwnedSessionCalls);
            if (BeginOwnedSessionException is { } exception)
                return Task.FromException<long?>(exception);

            if (BeginGenerationToReturn is not null)
            {
                var open = Interlocked.Increment(ref _openSessions);
                UpdatePeak(ref _openSessionPeak, open);
            }

            return Task.FromResult(BeginGenerationToReturn);
        }

        public Task<bool> RenewOwnedSessionLeaseAsync(
            Guid executionId,
            TimeSpan leaseDuration,
            CancellationToken ct) =>
            Task.FromResult(true);

        public Task EndOwnedSessionAsync(Guid executionId, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _endOwnedSessionCalls);
            Interlocked.Decrement(ref _openSessions);
            AbandonLog?.Enqueue("end-ownership");
            if (EndOwnedSessionException is { } endEx)
                throw endEx;
            return Task.CompletedTask;
        }

        /// <summary>true なら、ステップを保存できずに Engine を打ち切った実行として答える。</summary>
        public bool StepSaveFailed { get; set; }

        public bool HasStepSaveFailure(Guid executionId) => StepSaveFailed;

        public Task AbandonLocalOwnedSessionAsync(Guid executionId)
        {
            Interlocked.Increment(ref _abandonCalls);
            AbandonLog?.Enqueue("unload");
            return Task.CompletedTask;
        }

        public async Task AwaitLocalExecutionLoadAsync(
            Guid executionId,
            TimeSpan noProgressTimeout,
            CancellationToken ct)
        {
            _ = executionId;
            _ = noProgressTimeout;
            var inFlight = Interlocked.Increment(ref _awaitLocalInFlight);
            RecordConcurrentAwaitLocalLoadPeak(inFlight);
            ConcurrentAwaitLocalLoad = inFlight;
            Interlocked.Increment(ref _awaitLocalLoadCalls);
            try
            {
                if (AwaitLocalLoadGate is { } gate)
                    await gate.Task.WaitAsync(AwaitLocalLoadIgnoresCancellation ? CancellationToken.None : ct);
                if (AwaitLocalLoadDelay is { } delay)
                    await Task.Delay(delay, ct);
            }
            finally
            {
                ConcurrentAwaitLocalLoad = Interlocked.Decrement(ref _awaitLocalInFlight);
            }
        }

        /// <summary>同時実行数の最大値を記録する。並行する呼び出しが小さい値で上書きしないよう、比較と交換で更新する。</summary>
        private void RecordConcurrentAwaitLocalLoadPeak(int inFlight) =>
            UpdatePeak(ref _concurrentAwaitLocalLoadPeak, inFlight);

        /// <summary>最大値を記録する。並行する呼び出しが小さい値で上書きしないよう、比較と交換で更新する。</summary>
        private static void UpdatePeak(ref int peak, int inFlight)
        {
            var observed = Volatile.Read(ref peak);
            while (inFlight > observed)
            {
                var previous = Interlocked.CompareExchange(ref peak, inFlight, observed);
                if (previous == observed)
                    return;
                observed = previous;
            }
        }

        /// <summary>直近の ExecuteQueuedStartAsync に渡された枝の開始指定。</summary>
        public ForkBranchStartPayload? LastQueuedStartForkBranch { get; private set; }

        public Task ExecuteQueuedStartAsync(
            Guid executionId,
            StartExecutionRequest request,
            ForkBranchStartPayload? forkBranch,
            CancellationToken ct)
        {
            LastQueuedStartForkBranch = forkBranch;
            var call = Interlocked.Increment(ref _executeQueuedStartCalls);
            if (ExecuteQueuedStartException is { } startEx
                && (!ExecuteQueuedStartFailOnce || call == 1))
            {
                throw startEx;
            }
            return Task.CompletedTask;
        }

        public Task<bool> EndUnrecoverableAsync(Guid executionId, string? failureCode, CancellationToken ct)
        {
            EndedFailureCodes.Enqueue(failureCode);
            if (TenantContext is not null)
                MarkTenantIds.Enqueue(TenantContext.TenantId);
            return MarkFailureException is { } markEx
                ? Task.FromException<bool>(markEx)
                : Task.FromResult(EndUnrecoverableResult);
        }

        public async Task CancelAsync(
            string idOrUuid,
            string? idempotencyKey,
            CommandRequestContext requestContext,
            CancellationToken ct)
        {
            var cancelCall = Interlocked.Increment(ref _cancelCalls);
            LastCancelContext = requestContext;
            OperationLog?.Add("cancel");
            if (CancelException is { } cancelEx)
                throw cancelEx;
            if (cancelCall > 1 && CancelExceptionAfterFirst is { } secondEx)
                throw secondEx;
            if (CancelDelay is { } delay)
                await Task.Delay(delay, ct);
        }

        public Task RecoverExecutionAsync(
            Guid executionId,
            CommandRequestContext requestContext,
            CancellationToken ct)
        {
            Interlocked.Increment(ref _recoverCalls);
            if (RecoverException is { } recoverEx)
                throw recoverEx;
            return Task.CompletedTask;
        }

        public Task ResumeNodeAsync(
            string idOrUuid,
            string nodeId,
            string? resumeKey,
            string? idempotencyKey,
            CommandRequestContext requestContext,
            CancellationToken ct)
        {
            Interlocked.Increment(ref _resumeCalls);
            LastResumeContext = requestContext;
            // Engine に適用した後の記録は呼び出し元のキャンセルで打ち切らない（ExecutionWaitEventService と同じ）。
            return ResumeGate?.Task ?? Task.CompletedTask;
        }

        /// <summary>設定すると、ResumeNodeAsync がこれの完了まで戻らない。キャンセルは無視する（Engine に適用した後の記録の振る舞い）。</summary>
        public TaskCompletionSource? ResumeGate { get; set; }

        /// <summary>最後の CancelAsync に渡った要求の文脈。</summary>
        public CommandRequestContext? LastCancelContext { get; private set; }

        /// <summary>最後の ResumeNodeAsync に渡った要求の文脈。</summary>
        public CommandRequestContext? LastResumeContext { get; private set; }

        public Task<ExecutionResponse> StartAsync(
            StartExecutionRequest request,
            string? idempotencyKey,
            CommandRequestContext requestContext,
            CancellationToken ct) =>
            throw new NotImplementedException();

        public Task<PagedResult<ExecutionResponse>> ListPagedAsync(
            ExecutionListPageQuery query,
            CancellationToken ct) =>
            throw new NotImplementedException();

        public Task<ExecutionCountsResponse> CountAsync(ExecutionCountFilter filter, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ExecutionResponse> GetExecutionResponseAsync(string idOrUuid, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task EnsureExecutionExistsAsync(Guid executionId, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task<string> GetGraphJsonAsync(string idOrUuid, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task<ExecutionWaitsResponse> GetExecutionWaitsAsync(string idOrUuid, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task<string?> TryGetSnapshotGraphJsonByExecutionIdAsync(Guid executionId, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task PublishEventAsync(
            string idOrUuid,
            string eventName,
            string? idempotencyKey,
            CommandRequestContext requestContext,
            CancellationToken ct) =>
            throw new NotImplementedException();

        public Task PersistCheckpointKeepLoadedAsync(ExecutionRuntimeCheckpoint stepCheckpoint, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task PersistCheckpointAndUnloadAsync(Guid executionId, string nodeId, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task PersistCheckpointAndUnloadByEngineIdAsync(
            string engineExecutionId,
            string nodeId,
            CancellationToken ct) =>
            throw new NotImplementedException();

        public Task UpdateProjectionAsync(Guid executionId, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task<ExecutionViewDto> GetExecutionViewAsync(string idOrUuid, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task<ExecutionViewDto> GetExecutionViewAtSeqAsync(
            string idOrUuid,
            long atSeq,
            CancellationToken ct) =>
            throw new NotImplementedException();

        public Task<ExecutionEventsResponseDto> ListEventsAsync(
            string idOrUuid,
            long afterSeq,
            int limit,
            CancellationToken ct) =>
            throw new NotImplementedException();
    }
}
