using Microsoft.Extensions.Logging.Abstractions;
using Statevia.Core.Actions.Abstractions.Execution;
using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Execution;
using Statevia.Service.ActionHost.Execution;
using Statevia.Service.ActionHost.Modules;
using System.Text.Json;

namespace Statevia.Service.ActionHost.Tests;

/// <summary><see cref="ActionHostExecutor"/> の単体テスト。</summary>
public sealed class ActionHostExecutorTests
{
    /// <summary>期限切れ deadline は DeadlineExceeded を返す。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenDeadlinePassed_ReturnsDeadlineExceeded()
    {
        // Arrange
        var executor = CreateExecutor(CreateEchoRegistration("test.module.echo"));

        // Act
        var result = await executor.ExecuteAsync(
            new ActionExecutionRequest
            {
                IdempotencyKey = "v1:test",
                Occurrence = 1,
                DeliveryCount = 1,
                ExecutionId = "exec-deadline",
                StateName = "Echo",
                ActionId = "test.module.echo",
                TenantId = "00000000-0000-4000-8000-000000000001",
                Deadline = DateTimeOffset.UtcNow.AddSeconds(-5),
            },
            CancellationToken.None);

        // Assert
        Assert.False(result.Success);
        Assert.Equal("DeadlineExceeded", result.ErrorCode);
    }

    /// <summary>builtin event.publish は Host に未登録のため成功しない（PublishTopic stub 成功を防ぐ）。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenBuiltinEventPublishIsUnknown_ReturnsUnknownAction()
    {
        // Arrange
        var executor = CreateExecutor(CreateEchoRegistration("test.module.echo"));

        // Act
        var result = await executor.ExecuteAsync(
            new ActionExecutionRequest
            {
                IdempotencyKey = "v1:test",
                Occurrence = 1,
                DeliveryCount = 1,
                ExecutionId = "exec-publish",
                StateName = "Publish",
                ActionId = "statevia.action.builtin.event.publish",
                TenantId = "00000000-0000-4000-8000-000000000001",
            },
            CancellationToken.None);

        // Assert
        Assert.False(result.Success);
        Assert.Equal("UnknownAction", result.ErrorCode);
        Assert.Contains("statevia.action.builtin.event.publish", result.ErrorMessage, StringComparison.Ordinal);
    }

    /// <summary>将来の deadline は CancelAfter を設定したうえで実行を完了できる。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenDeadlineInFuture_CompletesSuccessfully()
    {
        // Arrange
        var executor = CreateExecutor(CreateEchoRegistration("test.module.echo"));
        var input = JsonSerializer.SerializeToElement(new { message = "with-deadline" });

        // Act
        var result = await executor.ExecuteAsync(
            new ActionExecutionRequest
            {
                IdempotencyKey = "v1:test",
                Occurrence = 1,
                DeliveryCount = 1,
                ExecutionId = "exec-future-deadline",
                StateName = "Echo",
                ActionId = "test.module.echo",
                TenantId = "00000000-0000-4000-8000-000000000001",
                Deadline = DateTimeOffset.UtcNow.AddMinutes(5),
                Input = input,
            },
            CancellationToken.None);

        // Assert
        Assert.True(result.Success);
        Assert.NotNull(result.Output);
        Assert.Equal("with-deadline", result.Output.Value.GetProperty("message").GetString());
    }

    /// <summary>JsonElement 出力はそのまま Output に載る。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenOutputIsJsonElement_ReturnsSameElement()
    {
        // Arrange
        var executor = CreateExecutor(CreateJsonElementOutputRegistration("test.module.json"));

        // Act
        var result = await executor.ExecuteAsync(
            new ActionExecutionRequest
            {
                IdempotencyKey = "v1:test",
                Occurrence = 1,
                DeliveryCount = 1,
                ExecutionId = "exec-json-element",
                StateName = "Json",
                ActionId = "test.module.json",
                TenantId = "00000000-0000-4000-8000-000000000001",
            },
            CancellationToken.None);

        // Assert
        Assert.True(result.Success);
        Assert.NotNull(result.Output);
        Assert.Equal("direct", result.Output.Value.GetProperty("kind").GetString());
    }

    /// <summary>NotSupportedException は ActionExecutionFailed を返す。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenActionThrowsNotSupported_ReturnsActionExecutionFailed()
    {
        // Arrange
        var executor = CreateExecutor(CreateNotSupportedRegistration("test.module.unsupported"));

        // Act
        var result = await executor.ExecuteAsync(
            new ActionExecutionRequest
            {
                IdempotencyKey = "v1:test",
                Occurrence = 1,
                DeliveryCount = 1,
                ExecutionId = "exec-unsupported",
                StateName = "Unsupported",
                ActionId = "test.module.unsupported",
                TenantId = "00000000-0000-4000-8000-000000000001",
            },
            CancellationToken.None);

        // Assert
        Assert.False(result.Success);
        Assert.Equal("ActionExecutionFailed", result.ErrorCode);
        Assert.Equal("not-supported", result.ErrorMessage);
    }

    /// <summary>実行中に期限が来た Action は中断し、取り消しではなく DeadlineExceeded を返す。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenDeadlinePassesDuringExecution_ReturnsDeadlineExceeded()
    {
        // Arrange
        var executor = CreateExecutor(CreateSlowRegistration("test.module.slow"));

        // Act
        var result = await executor.ExecuteAsync(
            new ActionExecutionRequest
            {
                IdempotencyKey = "v1:test",
                Occurrence = 1,
                DeliveryCount = 1,
                ExecutionId = "exec-deadline-running",
                StateName = "Slow",
                ActionId = "test.module.slow",
                TenantId = "00000000-0000-4000-8000-000000000001",
                Deadline = DateTimeOffset.UtcNow.AddMilliseconds(300),
            },
            CancellationToken.None);

        // Assert
        Assert.Equal((false, "DeadlineExceeded"), (result.Success, result.ErrorCode));
    }

    /// <summary>期限が来て呼び出し側のトークンも取り消されていれば、Cancelled ではなく DeadlineExceeded を返す。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenCallerCancelledByPassedDeadline_ReturnsDeadlineExceeded()
    {
        // Arrange
        var executor = CreateExecutor(CreateSlowRegistration("test.module.slow"));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        // Act
        var result = await executor.ExecuteAsync(
            new ActionExecutionRequest
            {
                IdempotencyKey = "v1:test",
                Occurrence = 1,
                DeliveryCount = 1,
                ExecutionId = "exec-deadline-and-cancel",
                StateName = "Slow",
                ActionId = "test.module.slow",
                TenantId = "00000000-0000-4000-8000-000000000001",
                Deadline = DateTimeOffset.UtcNow.AddSeconds(-1),
            },
            cts.Token);

        // Assert
        Assert.Equal((false, "DeadlineExceeded"), (result.Success, result.ErrorCode));
    }

    /// <summary>識別情報の無い要求（古い版の呼び出し元）では、空のキーを渡さず、Action を呼ばずに失敗を返す。</summary>
    [Theory]
    [InlineData("", 1, 1)]
    [InlineData("v1:abc", 0, 1)]
    [InlineData("v1:abc", 1, 0)]
    public async Task ExecuteAsync_WithoutDeliveryIdentity_DoesNotInvokeAction(string key, int occurrence, int deliveryCount)
    {
        // Arrange
        var executor = CreateExecutor(CreateEchoRegistration("test.module.echo"));

        // Act
        var result = await executor.ExecuteAsync(
            new ActionExecutionRequest
            {
                IdempotencyKey = key,
                Occurrence = occurrence,
                DeliveryCount = deliveryCount,
                ExecutionId = "exec-old-caller",
                StateName = "Echo",
                ActionId = "test.module.echo",
                TenantId = "00000000-0000-4000-8000-000000000001",
            },
            CancellationToken.None);

        // Assert
        Assert.Equal((false, "InvalidDeliveryIdentity"), (result.Success, result.ErrorCode));
    }

    /// <summary>別プロセスの Host でも、要求の冪等キー・Occurrence・DeliveryCount・所有の世代が Action の実装に届く。</summary>
    [Fact]
    public async Task ExecuteAsync_ExposesDeliveryIdentityToAction()
    {
        // Arrange
        (string Key, int Occurrence, int DeliveryCount, long? OwnerGeneration)? seen = null;
        var executor = CreateExecutor(new LoadedActionRegistration(
            "test.module.identity",
            () => new DefaultStateExecutor((context, _, _) =>
            {
                seen = (context.IdempotencyKey, context.Occurrence, context.DeliveryCount, ActionOwnershipScope.OwnerGeneration);
                return Task.FromResult<object?>(null);
            }),
            "test.module"));

        // Act
        await executor.ExecuteAsync(
            new ActionExecutionRequest
            {
                IdempotencyKey = "v1:abc",
                Occurrence = 3,
                DeliveryCount = 2,
                OwnerGeneration = 7,
                ExecutionId = "exec-identity",
                StateName = "Identity",
                ActionId = "test.module.identity",
                TenantId = "00000000-0000-4000-8000-000000000001",
            },
            CancellationToken.None);

        // Assert
        Assert.Equal(("v1:abc", 3, 2, 7L), seen);
    }

    /// <summary>期限より前に呼び出し側が取り消した Action は Cancelled を返す。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenCancelledBeforeDeadline_ReturnsCancelled()
    {
        // Arrange
        var executor = CreateExecutor(CreateSlowRegistration("test.module.slow"));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        // Act
        var result = await executor.ExecuteAsync(
            new ActionExecutionRequest
            {
                IdempotencyKey = "v1:test",
                Occurrence = 1,
                DeliveryCount = 1,
                ExecutionId = "exec-cancel-before-deadline",
                StateName = "Slow",
                ActionId = "test.module.slow",
                TenantId = "00000000-0000-4000-8000-000000000001",
                Deadline = DateTimeOffset.UtcNow.AddMinutes(5),
            },
            cts.Token);

        // Assert
        Assert.Equal((false, "Cancelled"), (result.Success, result.ErrorCode));
    }

    /// <summary>キャンセル済みトークンは Cancelled を返す。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenCancellationRequested_ReturnsCancelled()
    {
        // Arrange
        var executor = CreateExecutor(CreateSlowRegistration("test.module.slow"));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        // Act
        var result = await executor.ExecuteAsync(
            new ActionExecutionRequest
            {
                IdempotencyKey = "v1:test",
                Occurrence = 1,
                DeliveryCount = 1,
                ExecutionId = "exec-cancel",
                StateName = "Slow",
                ActionId = "test.module.slow",
                TenantId = "00000000-0000-4000-8000-000000000001",
            },
            cts.Token);

        // Assert
        Assert.False(result.Success);
        Assert.Equal("Cancelled", result.ErrorCode);
    }

    /// <summary>Action 実行失敗は ActionExecutionFailed を返す。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenActionThrows_ReturnsActionExecutionFailed()
    {
        // Arrange
        var executor = CreateExecutor(CreateFailingRegistration("test.module.fail"));

        // Act
        var result = await executor.ExecuteAsync(
            new ActionExecutionRequest
            {
                IdempotencyKey = "v1:test",
                Occurrence = 1,
                DeliveryCount = 1,
                ExecutionId = "exec-fail",
                StateName = "Fail",
                ActionId = "test.module.fail",
                TenantId = "00000000-0000-4000-8000-000000000001",
            },
            CancellationToken.None);

        // Assert
        Assert.False(result.Success);
        Assert.Equal("ActionExecutionFailed", result.ErrorCode);
        Assert.Equal("boom", result.ErrorMessage);
    }

    /// <summary>非 JsonElement 出力は JSON にシリアライズされる。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenOutputIsPlainObject_SerializesToJson()
    {
        // Arrange
        var executor = CreateExecutor(CreateObjectOutputRegistration("test.module.object"));

        // Act
        var result = await executor.ExecuteAsync(
            new ActionExecutionRequest
            {
                IdempotencyKey = "v1:test",
                Occurrence = 1,
                DeliveryCount = 1,
                ExecutionId = "exec-object",
                StateName = "Object",
                ActionId = "test.module.object",
                TenantId = "00000000-0000-4000-8000-000000000001",
            },
            CancellationToken.None);

        // Assert
        Assert.True(result.Success);
        Assert.NotNull(result.Output);
        Assert.Equal("ok", result.Output.Value.GetProperty("status").GetString());
    }

    /// <summary>null 出力は Output なしで成功する。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenOutputIsNull_ReturnsSuccessWithoutOutput()
    {
        // Arrange
        var executor = CreateExecutor(CreateNullOutputRegistration("test.module.null"));

        // Act
        var result = await executor.ExecuteAsync(
            new ActionExecutionRequest
            {
                IdempotencyKey = "v1:test",
                Occurrence = 1,
                DeliveryCount = 1,
                ExecutionId = "exec-null",
                StateName = "Null",
                ActionId = "test.module.null",
                TenantId = "00000000-0000-4000-8000-000000000001",
            },
            CancellationToken.None);

        // Assert
        Assert.True(result.Success);
        Assert.Null(result.Output);
    }

    private static ActionHostExecutor CreateExecutor(LoadedActionRegistration registration)
    {
        var registry = new ActionHostActionRegistry();
        Assert.True(registry.TryRegister(registration));
        var baseline = new ProcessEnvironmentBaseline(new DictionaryProcessEnvironment());
        baseline.Capture();
        return new ActionHostExecutor(
            registry,
            NullLogger<ActionHostExecutor>.Instance,
            baseline,
            static () => { });
    }

    private static LoadedActionRegistration CreateEchoRegistration(string actionId) =>
        new(actionId, () => DefaultStateExecutor.Create(new EchoState()), "test.module");

    private static LoadedActionRegistration CreateSlowRegistration(string actionId) =>
        new(actionId, () => DefaultStateExecutor.Create(new SlowState()), "test.module");

    private static LoadedActionRegistration CreateFailingRegistration(string actionId) =>
        new(actionId, () => DefaultStateExecutor.Create(new FailingState()), "test.module");

    private static LoadedActionRegistration CreateObjectOutputRegistration(string actionId) =>
        new(actionId, () => DefaultStateExecutor.Create(new ObjectOutputState()), "test.module");

    private static LoadedActionRegistration CreateNullOutputRegistration(string actionId) =>
        new(actionId, () => DefaultStateExecutor.Create(new NullOutputState()), "test.module");

    private static LoadedActionRegistration CreateJsonElementOutputRegistration(string actionId) =>
        new(actionId, () => DefaultStateExecutor.Create(new JsonElementOutputState()), "test.module");

    private static LoadedActionRegistration CreateNotSupportedRegistration(string actionId) =>
        new(actionId, () => DefaultStateExecutor.Create(new NotSupportedState()), "test.module");

    private sealed class EchoState : IState<object?, object?>
    {
        public Task<object?> ExecuteAsync(StateContext ctx, object? input, CancellationToken ct) =>
            Task.FromResult(input);
    }

    private sealed class JsonElementOutputState : IState<object?, object?>
    {
        public Task<object?> ExecuteAsync(StateContext ctx, object? input, CancellationToken ct) =>
            Task.FromResult<object?>(JsonSerializer.SerializeToElement(new { kind = "direct" }));
    }

    private sealed class NotSupportedState : IState<object?, object?>
    {
        public Task<object?> ExecuteAsync(StateContext ctx, object? input, CancellationToken ct) =>
            throw new NotSupportedException("not-supported");
    }

    private sealed class SlowState : IState<object?, object?>
    {
        public async Task<object?> ExecuteAsync(StateContext ctx, object? input, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            return input;
        }
    }

    private sealed class FailingState : IState<object?, object?>
    {
        public Task<object?> ExecuteAsync(StateContext ctx, object? input, CancellationToken ct) =>
            throw new InvalidOperationException("boom");
    }

    private sealed class ObjectOutputState : IState<object?, object?>
    {
        public Task<object?> ExecuteAsync(StateContext ctx, object? input, CancellationToken ct) =>
            Task.FromResult<object?>(new { status = "ok" });
    }

    private sealed class NullOutputState : IState<object?, object?>
    {
        public Task<object?> ExecuteAsync(StateContext ctx, object? input, CancellationToken ct) =>
            Task.FromResult<object?>(null);
    }
}
