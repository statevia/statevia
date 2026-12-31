using Microsoft.Extensions.DependencyInjection;
using Statevia.Core.Actions.Abstractions.Catalog;
using Statevia.Core.Actions.Abstractions.Execution;
using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Execution;
using Statevia.Service.Api.Application.Actions.Execution;

namespace Statevia.Service.Api.Tests.Application.Actions.Execution;

/// <summary><see cref="InProcessBackend"/> の単体テスト。</summary>
public sealed class InProcessBackendTests
{
    private sealed class EchoState : IState<object?, object?>
    {
        public Task<object?> ExecuteAsync(StateContext ctx, object? input, CancellationToken ct) =>
            Task.FromResult(input);
    }

    private static ActionRegistration CreateRegistration(bool withFactory = true)
    {
        var descriptor = new ActionDescriptor
        {
            ActionId = "test.action",
            ModuleId = "test.module",
            Version = "1.0.0",
            Source = ActionSourceKind.Builtin,
            Visibility = ActionVisibility.Builtin,
        };
        var entry = withFactory
            ? new ActionCatalogEntry(InProcessFactory: _ => DefaultStateExecutor.Create(new EchoState()))
            : new ActionCatalogEntry(InProcessFactory: null!);
        return new ActionRegistration(descriptor, entry);
    }

    private static ActionBackendInvocation CreateInvocation(
        ActionRegistration registration,
        StateContext stateContext,
        object? runtimeInput)
    {
        var request = new ActionExecutionRequest
        {
            IdempotencyKey = "v1:test",
            Occurrence = 1,
            DeliveryCount = 1,
            ExecutionId = "exec-1",
            StateName = "A",
            ActionId = registration.Descriptor.ActionId,
            TenantId = ActionExecutionTestSupport.DefaultTenantId.ToString("D"),
        };
        return new ActionBackendInvocation(request, runtimeInput, registration, stateContext);
    }

    private static StateContext CreateStateContext() => new()
    {
        IdempotencyKey = "v1:test",
        Occurrence = 1,
        DeliveryCount = 1,
        Events = null!,
        Store = null!,
        ExecutionId = "exec-1",
        StateName = "A",
    };

    /// <summary>Mode と ProviderKey は InProcess 契約を公開する。</summary>
    [Fact]
    public void Metadata_ExposesInProcessContract()
    {
        // Arrange
        using var provider = new ServiceCollection().BuildServiceProvider();
        var sut = new InProcessBackend(provider);

        // Act / Assert
        Assert.Equal(ActionExecutionMode.InProcess, sut.Mode);
        Assert.Equal("in-process", sut.ProviderKey);
    }

    /// <summary>InProcessFactory 経由で状態実行器を呼び出し、結果を RuntimeOutput に詰める。</summary>
    [Fact]
    public async Task ExecuteAsync_WithFactory_ReturnsExecutorOutput()
    {
        // Arrange
        using var provider = new ServiceCollection().BuildServiceProvider();
        var sut = new InProcessBackend(provider);
        var invocation = CreateInvocation(CreateRegistration(), CreateStateContext(), runtimeInput: 7);

        // Act
        var result = await sut.ExecuteAsync(invocation, CancellationToken.None);

        // Assert
        Assert.True(result.Success);
        Assert.Equal(7, result.RuntimeOutput);
    }

    /// <summary>InProcessFactory 未設定は InvalidOperationException。</summary>
    [Fact]
    public async Task ExecuteAsync_WithoutFactory_Throws()
    {
        // Arrange
        using var provider = new ServiceCollection().BuildServiceProvider();
        var sut = new InProcessBackend(provider);
        var invocation = CreateInvocation(
            CreateRegistration(withFactory: false),
            CreateStateContext(),
            runtimeInput: null);

        // Act / Assert
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.ExecuteAsync(invocation, CancellationToken.None));
    }

    /// <summary>登録情報が無い呼び出しは InvalidOperationException。</summary>
    [Fact]
    public async Task ExecuteAsync_WithoutRegistration_Throws()
    {
        // Arrange
        using var provider = new ServiceCollection().BuildServiceProvider();
        var sut = new InProcessBackend(provider);
        var request = new ActionExecutionRequest
        {
            IdempotencyKey = "v1:test",
            Occurrence = 1,
            DeliveryCount = 1,
            ExecutionId = "exec-1",
            StateName = "A",
            ActionId = "test.action",
            TenantId = ActionExecutionTestSupport.DefaultTenantId.ToString("D"),
        };
        var invocation = new ActionBackendInvocation(request, RuntimeInput: null);

        // Act / Assert
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.ExecuteAsync(invocation, CancellationToken.None));
    }

    /// <summary>状態コンテキストが無い呼び出しは InvalidOperationException。</summary>
    [Fact]
    public async Task ExecuteAsync_WithoutStateContext_Throws()
    {
        // Arrange
        using var provider = new ServiceCollection().BuildServiceProvider();
        var sut = new InProcessBackend(provider);
        var registration = CreateRegistration();
        var request = new ActionExecutionRequest
        {
            IdempotencyKey = "v1:test",
            Occurrence = 1,
            DeliveryCount = 1,
            ExecutionId = "exec-1",
            StateName = "A",
            ActionId = registration.Descriptor.ActionId,
            TenantId = ActionExecutionTestSupport.DefaultTenantId.ToString("D"),
        };
        var invocation = new ActionBackendInvocation(request, RuntimeInput: null, registration);

        // Act / Assert
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.ExecuteAsync(invocation, CancellationToken.None));
    }

    /// <summary>Action の中では所有の世代を読め、終わった後は残らない。</summary>
    [Fact]
    public async Task ExecuteAsync_ExposesOwnerGenerationOnlyDuringAction()
    {
        // Arrange
        using var provider = new ServiceCollection().BuildServiceProvider();
        var sut = new InProcessBackend(provider);
        long? seen = null;
        var descriptor = CreateRegistration().Descriptor;
        var registration = new ActionRegistration(
            descriptor,
            new ActionCatalogEntry(InProcessFactory: _ => new DefaultStateExecutor((_, _, _) =>
            {
                seen = ActionOwnershipScope.OwnerGeneration;
                return Task.FromResult<object?>(null);
            })));
        var invocation = new ActionBackendInvocation(
            new ActionExecutionRequest
            {
                IdempotencyKey = "v1:test",
                Occurrence = 1,
                DeliveryCount = 1,
                OwnerGeneration = 9,
                ExecutionId = "exec-1",
                StateName = "A",
                ActionId = descriptor.ActionId,
                TenantId = ActionExecutionTestSupport.DefaultTenantId.ToString("D"),
            },
            null,
            registration,
            CreateStateContext());

        // Act
        await sut.ExecuteAsync(invocation, CancellationToken.None);

        // Assert
        Assert.Equal(9, seen);
        Assert.Null(ActionOwnershipScope.OwnerGeneration);
    }
}
