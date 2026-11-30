using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Definition;
using Statevia.Core.Engine.Execution;
using Statevia.Core.Engine.FSM;
using System.Text.Json;
using Xunit;

namespace Statevia.Core.Engine.Tests.Engine;

/// <summary>
/// 状態の実行が例外で終わったとき、Engine が Node に失敗理由（公開コードと許可引数）だけを残し、
/// 例外の本文を残さないことを検証する。
/// </summary>
public sealed class ExecutionEngineNodeFailureTests
{
    private const string SensitiveMessage = "connection=Host=db;Password=s3cr3t";

    /// <summary>コードを持たない例外で失敗すると、Node は引数なしの action.failed になり、本文はグラフに出ない。</summary>
    [Fact]
    public async Task Start_StateThrowsPlainException_RecordsGenericFailureWithoutMessage()
    {
        // Arrange
        var engine = ExecutionEngineTestHarness.Create(maxParallelism: 1);
        var definition = CreateDefinition(_ => new InvalidOperationException(SensitiveMessage));

        // Act
        var json = await RunUntilFailedAsync(engine, definition);

        // Assert
        var failure = GetChargeFailure(json);
        Assert.Equal(NodeFailure.GenericCode, failure.GetProperty("code").GetString());
        Assert.Empty(failure.GetProperty("arguments").EnumerateObject());
        Assert.DoesNotContain(SensitiveMessage, json, StringComparison.Ordinal);
    }

    /// <summary>実行器が StateExecutionFailedException で理由を渡すと、そのコードと引数が Node に残り、本文と原因の例外は出ない。</summary>
    [Fact]
    public async Task Start_StateThrowsStateExecutionFailedException_RecordsGivenFailure()
    {
        // Arrange
        var engine = ExecutionEngineTestHarness.Create(maxParallelism: 1);
        var reason = new NodeFailure(
            "action.binding.unavailable",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["slot"] = "pageSize" });
        var definition = CreateDefinition(_ =>
            new StateExecutionFailedException(reason, new InvalidOperationException(SensitiveMessage)));

        // Act
        var json = await RunUntilFailedAsync(engine, definition);

        // Assert
        var failure = GetChargeFailure(json);
        Assert.Equal("action.binding.unavailable", failure.GetProperty("code").GetString());
        Assert.Equal("pageSize", failure.GetProperty("arguments").GetProperty("slot").GetString());
        Assert.DoesNotContain(SensitiveMessage, json, StringComparison.Ordinal);
    }

    private static async Task<string> RunUntilFailedAsync(
        Statevia.Core.Engine.Engine.ExecutionEngine engine,
        CompiledWorkflowDefinition definition)
    {
        var id = engine.Start(definition);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while (engine.GetSnapshot(id) is not { IsFailed: true, ActiveStates.Count: 0 })
        {
            if (stopwatch.ElapsedMilliseconds > 5000)
            {
                throw new TimeoutException("Execution did not fail within the timeout.");
            }

            await Task.Delay(20).ConfigureAwait(true);
        }

        return engine.ExportExecutionGraph(id);
    }

    private static JsonElement GetChargeFailure(string graphJson)
    {
        using var document = JsonDocument.Parse(graphJson);
        var node = document.RootElement.GetProperty("nodes").EnumerateArray()
            .Single(n => n.GetProperty("nodeName").GetString() == "Charge");
        Assert.Equal(Fact.Failed, node.GetProperty("fact").GetString());
        return node.GetProperty("failure").Clone();
    }

    private static CompiledWorkflowDefinition CreateDefinition(Func<object?, Exception> createException) => new()
    {
        Name = "NodeFailure",
        Transitions = new Dictionary<string, IReadOnlyDictionary<string, TransitionTarget>>
        {
            ["Charge"] = new Dictionary<string, TransitionTarget>(StringComparer.Ordinal)
            {
                [Fact.Completed] = new TransitionTarget { End = true },
            },
        },
        ConditionalTransitions = new Dictionary<string, IReadOnlyDictionary<string, CompiledFactTransition>>(),
        ForkTable = new Dictionary<string, IReadOnlyList<string>>(),
        JoinTable = new Dictionary<string, IReadOnlyList<string>>(),
        WaitEventRouteTable = new Dictionary<string, IReadOnlyDictionary<string, WaitEventRouteDefinition>>(StringComparer.OrdinalIgnoreCase),
        InitialState = "Charge",
        StateExecutorFactory = new DictionaryStateExecutorFactory(new Dictionary<string, IStateExecutor>
        {
            ["Charge"] = new DefaultStateExecutor((_, input, _) => Task.FromException<object?>(createException(input))),
        }),
    };
}
