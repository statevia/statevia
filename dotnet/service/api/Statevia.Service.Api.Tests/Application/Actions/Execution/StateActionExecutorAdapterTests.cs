using Statevia.Core.Actions.Abstractions.Execution;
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
            CancellationToken cancellationToken) =>
            Task.FromResult(_result);
    }

    private static StateContext CreateContext() =>
        new()
        {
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
            }));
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
            }));
        var ctx = CreateContext();

        // Act
        var ex = await Assert.ThrowsAsync<StateExecutionFailedException>(
            () => sut.ExecuteAsync(ctx, null, CancellationToken.None));

        // Assert
        Assert.Equal(ActionFailureMapper.TimeoutCode, ex.Failure.Code);
        Assert.DoesNotContain(internalMessage, ex.Message, StringComparison.Ordinal);
        Assert.Null(ex.InnerException);
    }
}
