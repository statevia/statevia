using Statevia.Core.Actions.Abstractions.Catalog;
using Statevia.Core.Actions.Abstractions.Execution;
using Statevia.Service.Api.Application.Actions.Execution;

namespace Statevia.Service.Api.Tests.Application.Actions.Execution;

/// <summary><see cref="OutOfProcessBackend"/> の単体テスト。</summary>
public sealed class OutOfProcessBackendTests
{
    /// <summary>Mode と ProviderKey は OutOfProcess 契約を公開する。</summary>
    [Fact]
    public void Metadata_ExposesOutOfProcessContract()
    {
        // Arrange
        var sut = new OutOfProcessBackend(new RecordingActionHostExecutionClient());

        // Act / Assert
        Assert.Equal(ActionExecutionMode.OutOfProcess, sut.Mode);
        Assert.Equal("action-host", sut.ProviderKey);
    }

    /// <summary>Action Host クライアントへ委譲する。</summary>
    [Fact]
    public async Task ExecuteAsync_DelegatesToClient()
    {
        // Arrange
        var client = new RecordingActionHostExecutionClient();
        var sut = new OutOfProcessBackend(client);
        var request = new ActionExecutionRequest
        {
            IdempotencyKey = "v1:test",
            Occurrence = 1,
            DeliveryCount = 1,
            ExecutionId = "exec-oop-1",
            StateName = "Echo",
            ActionId = "test.module.echo",
            TenantId = ActionExecutionTestSupport.DefaultTenantId.ToString("D"),
        };
        var invocation = new ActionBackendInvocation(request, RuntimeInput: new { value = 1 });

        // Act
        var result = await sut.ExecuteAsync(invocation, CancellationToken.None);

        // Assert
        Assert.True(result.Success);
        Assert.NotNull(client.LastRequest);
        Assert.NotNull(client.LastRequest!.Input);
    }

    /// <summary>作者の timeoutSeconds を、送る時点からの期限にする。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenTimeoutRecommended_SetsDeadline()
    {
        // Arrange
        var recommendation = new ActionResourceRecommendation(TimeoutSeconds: 15);

        // Act
        var deadline = await RunAndGetDeadlineAsync(recommendation);

        // Assert
        Assert.Equal(Now.AddSeconds(15), deadline);
    }

    /// <summary>作者が timeoutSeconds を書かなければ、cpu と memoryMiB があっても期限を付けない。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenTimeoutNotRecommended_LeavesDeadlineUnset()
    {
        // Arrange
        var recommendation = new ActionResourceRecommendation(Cpu: 1, MemoryMiB: 128);

        // Act
        var deadline = await RunAndGetDeadlineAsync(recommendation);

        // Assert
        Assert.Null(deadline);
    }

    /// <summary>既に期限があれば、作者の期限と比べて早いほうを使う。</summary>
    [Theory]
    [InlineData(5, 5)]
    [InlineData(60, 15)]
    public async Task ExecuteAsync_WhenDeadlineAlreadySet_UsesEarlier(int existingSeconds, int expectedSeconds)
    {
        // Arrange
        var recommendation = new ActionResourceRecommendation(TimeoutSeconds: 15);

        // Act
        var deadline = await RunAndGetDeadlineAsync(recommendation, Now.AddSeconds(existingSeconds));

        // Assert
        Assert.Equal(Now.AddSeconds(expectedSeconds), deadline);
    }

    /// <summary>作者の timeoutSeconds がコード絶対天井（1 時間）を超えれば、天井まで下げる。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenTimeoutAboveCodeCeiling_CapsDeadline()
    {
        // Arrange
        var recommendation = new ActionResourceRecommendation(TimeoutSeconds: int.MaxValue);

        // Act
        var deadline = await RunAndGetDeadlineAsync(recommendation);

        // Assert
        Assert.Equal(Now.AddHours(1), deadline);
    }

    private static readonly DateTimeOffset Now = new(2026, 12, 30, 0, 0, 0, TimeSpan.Zero);

    /// <summary>推奨値を宣言した Action を 1 回送り、Action Host へ渡った期限を返す。</summary>
    private static async Task<DateTimeOffset?> RunAndGetDeadlineAsync(
        ActionResourceRecommendation recommendation,
        DateTimeOffset? existingDeadline = null)
    {
        var client = new RecordingActionHostExecutionClient();
        var sut = new OutOfProcessBackend(client, timeProvider: new FixedClock());
        var request = new ActionExecutionRequest
        {
            IdempotencyKey = "v1:test",
            Occurrence = 1,
            DeliveryCount = 1,
            ExecutionId = "exec-oop-deadline",
            StateName = "Echo",
            ActionId = "test.module.action",
            TenantId = ActionExecutionTestSupport.DefaultTenantId.ToString("D"),
            Deadline = existingDeadline,
        };
        await sut.ExecuteAsync(
            new ActionBackendInvocation(request, RuntimeInput: null, RecommendedResources.CreateRegistration(recommendation)),
            CancellationToken.None);
        return client.LastRequest!.Deadline;
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class RecordingActionHostExecutionClient : IActionHostExecutionClient
    {
        public ActionExecutionRequest? LastRequest { get; private set; }

        public Task<ActionExecutionResult> ExecuteAsync(
            ActionExecutionRequest request,
            CancellationToken cancellationToken)
        {
            LastRequest = request;
            return Task.FromResult(new ActionExecutionResult { Success = true });
        }
    }
}
