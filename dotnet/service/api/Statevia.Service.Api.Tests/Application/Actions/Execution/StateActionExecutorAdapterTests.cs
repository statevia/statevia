using Statevia.Core.Actions.Abstractions.Execution;
using Statevia.Core.Application.Services;
using Statevia.Core.Engine.Abstractions;
using Statevia.Service.Api.Application.Actions.Execution;

namespace Statevia.Service.Api.Tests.Application.Actions.Execution;

/// <summary><see cref="StateActionExecutorAdapter"/> の単体テスト。</summary>
public sealed class StateActionExecutorAdapterTests
{
    private sealed class StubActionExecutor : IActionExecutor
    {
        private readonly ActionExecutionResult _result;

        public StubActionExecutor(ActionExecutionResult result) => _result = result;

        public Task<ActionExecutionResult> ExecuteAsync(
            ActionExecutionRequest request,
            StateContext stateContext,
            object? runtimeInput,
            CancellationToken cancellationToken)
        {
            LastRequest = request;
            return Task.FromResult(_result);
        }

        public ActionExecutionRequest? LastRequest { get; private set; }
    }

    private static StateContext CreateContext() =>
        new()
        {
            IdempotencyKey = "v1:test",
            Occurrence = 1,
            DeliveryCount = 1,
            Events = null!,
            Store = null!,
            ExecutionId = "exec-1",
            StateName = "A",
        };

    /// <summary>成功結果の RuntimeOutput を返す。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenSuccess_ReturnsRuntimeOutput()
    {
        // Arrange
        var expected = new { value = 42 };
        var sut = new StateActionExecutorAdapter(
            "test.action",
            resolvedModuleVersion: null,
            ActionExecutionTestSupport.DefaultTenantId.ToString("D"),
            new StubActionExecutor(new ActionExecutionResult
            {
                Success = true,
                RuntimeOutput = expected,
            }),
            new ExecutionOwnershipTracker());
        var ctx = CreateContext();

        // Act
        var output = await sut.ExecuteAsync(ctx, null, CancellationToken.None);

        // Assert
        Assert.Same(expected, output);
    }

    /// <summary>失敗結果は公開コードを持つ StateExecutionFailedException に変換し、結果の本文は例外に載せない。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenFailure_ThrowsStateExecutionFailedExceptionWithoutMessage()
    {
        // Arrange
        const string internalMessage = "Docker sandbox execution timed out at host-7.";
        var sut = new StateActionExecutorAdapter(
            "test.action",
            resolvedModuleVersion: null,
            ActionExecutionTestSupport.DefaultTenantId.ToString("D"),
            new StubActionExecutor(new ActionExecutionResult
            {
                Success = false,
                ErrorCode = "SandboxTimeout",
                ErrorMessage = internalMessage,
            }),
            new ExecutionOwnershipTracker());
        var ctx = CreateContext();

        // Act
        var ex = await Assert.ThrowsAsync<StateExecutionFailedException>(
            () => sut.ExecuteAsync(ctx, null, CancellationToken.None));

        // Assert
        Assert.Equal(NodeFailureCodes.ActionTimeout, ex.Failure.Code);
        Assert.DoesNotContain(internalMessage, ex.Message, StringComparison.Ordinal);
        Assert.Null(ex.InnerException);
    }

    /// <summary>冪等キー・Occurrence・DeliveryCount と、この Worker が持つ所有の世代を要求に載せる。所有の無い実行では世代を載せない。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_PassesDeliveryIdentityAndOwnerGeneration(bool owned)
    {
        // Arrange
        var executionId = Guid.NewGuid();
        var ownership = new ExecutionOwnershipTracker();
        if (owned)
            ownership.Set(executionId, "worker-1", ownerGeneration: 7, checkpointSeq: 1);
        var executor = new StubActionExecutor(new ActionExecutionResult { Success = true });
        var sut = new StateActionExecutorAdapter(
            "test.action",
            resolvedModuleVersion: null,
            ActionExecutionTestSupport.DefaultTenantId.ToString("D"),
            executor,
            ownership);
        var ctx = new StateContext
        {
            IdempotencyKey = "v1:abc",
            Occurrence = 3,
            DeliveryCount = 2,
            Events = null!,
            Store = null!,
            ExecutionId = executionId.ToString("D"),
            StateName = "A",
        };

        // Act
        await sut.ExecuteAsync(ctx, null, CancellationToken.None);

        // Assert
        var request = executor.LastRequest!;
        Assert.Equal(("v1:abc", 3, 2), (request.IdempotencyKey, request.Occurrence, request.DeliveryCount));
        Assert.Equal(owned ? 7L : null, request.OwnerGeneration);
    }
}
