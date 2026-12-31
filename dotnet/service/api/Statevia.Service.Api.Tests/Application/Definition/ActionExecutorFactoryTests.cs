using Statevia.Core.Actions.Abstractions.Catalog;
using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Definition;
using Statevia.Service.Api.Application.Actions.Versioning;
using Statevia.Service.Api.Application.Definition;
using ActionExecutionTestSupport = Statevia.Service.Api.Tests.Application.Actions.Execution.ActionExecutionTestSupport;

namespace Statevia.Service.Api.Tests.Application.Definition;

/// <summary><see cref="ActionExecutorFactory"/> の単体テスト。</summary>
public sealed class ActionExecutorFactoryTests
{
    private static (ActionExecutorFactory Factory, IActionCatalog Catalog) CreateSut(WorkflowDefinition definition)
    {
        var catalog = ActionExecutionTestSupport.CreateCatalogWithBuiltins();
        var provider = ActionExecutionTestSupport.CreateProvider(catalog);
        var bindings = ModuleActionCompileBinder.Bind(definition, catalog);
        return (new ActionExecutorFactory(definition, bindings.StateActionBindings, catalog, provider), catalog);
    }

    /// <summary>未定義の状態名を指定した場合は実行器を返さない。</summary>
    [Fact]
    public void GetExecutor_WhenStateNotFound_ReturnsNull()
    {
        // Arrange
        var def = new WorkflowDefinition
        {
            Name = "W",
            States = new Dictionary<string, StateDefinition>(),
        };
        var (sut, _) = CreateSut(def);

        // Act / Assert
        Assert.Null(sut.GetExecutor("missing"));
    }

    /// <summary>wait の State は Engine が待機として持つので、実行器を返さない。</summary>
    [Fact]
    public void GetExecutor_WhenStateHasWait_ReturnsNull()
    {
        // Arrange
        var def = new WorkflowDefinition
        {
            Name = "W",
            States = new Dictionary<string, StateDefinition>
            {
                ["A"] = new StateDefinition
                {
                    Wait = new WaitDefinition
                    {
                        Events = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["E"] = "Next"
                        }
                    },
                },
            },
        };
        var (sut, _) = CreateSut(def);

        // Act
        var executor = sut.GetExecutor("A");

        // Assert
        Assert.Null(executor);
    }

    /// <summary>wait.subscribe のみの State も、Engine が待機として持つので実行器を返さない。</summary>
    [Fact]
    public void GetExecutor_WhenStateHasWaitSubscribe_ReturnsNull()
    {
        // Arrange
        var def = new WorkflowDefinition
        {
            Name = "W",
            States = new Dictionary<string, StateDefinition>
            {
                ["A"] = new StateDefinition
                {
                    Wait = new WaitDefinition
                    {
                        Subscribe =
                        [
                            new WaitSubscribeEntry { Topic = "orders.paid", Next = "Next" }
                        ]
                    },
                },
            },
        };
        var (sut, _) = CreateSut(def);

        // Act
        var executor = sut.GetExecutor("A");

        // Assert
        Assert.Null(executor);
    }

    /// <summary>空白アクション名の状態では NoOp を実行できる。</summary>
    [Fact]
    public async Task GetExecutor_WhenStateActionWhitespace_ExecutesNoOp()
    {
        // Arrange
        var def = new WorkflowDefinition
        {
            Name = "W",
            States = new Dictionary<string, StateDefinition>
            {
                ["A"] = new StateDefinition
                {
                    Action = "  ",
                },
            },
        };
        var (sut, _) = CreateSut(def);
        var executor = sut.GetExecutor("A");
        var ctx = new StateContext
        {
            IdempotencyKey = "v1:test",
            Occurrence = 1,
            DeliveryCount = 1,
            Events = null!,
            Store = null!,
            ExecutionId = "exec-1",
            StateName = "A",
        };

        // Act
        var output = await executor!.ExecuteAsync(ctx, null, CancellationToken.None);

        // Assert
        Assert.Null(output);
    }

    /// <summary>未登録アクションを指定した状態では実行器を返さない。</summary>
    [Fact]
    public void GetExecutor_WhenActionUnknown_ReturnsNull()
    {
        // Arrange
        var def = new WorkflowDefinition
        {
            Name = "W",
            States = new Dictionary<string, StateDefinition>
            {
                ["A"] = new StateDefinition
                {
                    Action = "unknown.action",
                },
            },
        };
        var catalog = ActionExecutionTestSupport.CreateCatalogWithBuiltins();
        var provider = ActionExecutionTestSupport.CreateProvider(catalog);
        var sut = new ActionExecutorFactory(
            def,
            stateActionBindings: new Dictionary<string, StateActionBinding>(StringComparer.OrdinalIgnoreCase),
            catalog,
            provider);

        // Act / Assert
        Assert.Null(sut.GetExecutor("A"));
    }
}
