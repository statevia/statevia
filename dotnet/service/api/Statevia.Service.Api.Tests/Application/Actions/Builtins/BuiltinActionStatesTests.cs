using Statevia.Core.Engine.Abstractions;
using Statevia.Service.Api.Application.Actions.Builtins;

namespace Statevia.Service.Api.Tests.Application.Actions.Builtins;

public sealed class BuiltinActionStatesTests
{
    private sealed class FakeEventProvider : IEventProvider
    {
        public string? LastTopic { get; private set; }

        public void PublishTopic(string topic, object? payloadSummary) => LastTopic = topic;
    }

    private sealed class FakeStore : IReadOnlyStateStore
    {
        public bool TryGetOutput(string stateName, out object? output)
        {
            output = null;
            return false;
        }
    }

    private static StateContext MakeContext(IEventProvider events, IReadOnlyStateStore store) =>
        new StateContext
        {
            IdempotencyKey = "v1:test",
            Occurrence = 1,
            DeliveryCount = 1,
            Events = events,
            Store = store,
            ExecutionId = Guid.NewGuid().ToString("D"),
            StateName = "S1"
        };

    /// <summary>
    /// noop は副作用を起こさず、入力を出力としてそのまま返す。
    /// </summary>
    [Fact]
    public async Task NoOpState_ExecuteAsync_ReturnsInputUnchanged()
    {
        // Arrange
        var state = new NoOpState();
        var events = new FakeEventProvider();
        var store = new FakeStore();
        var payload = new Dictionary<string, object?> { ["eligible"] = true };

        // Act
        var result = await state.ExecuteAsync(MakeContext(events, store), payload, CancellationToken.None);

        // Assert
        Assert.Same(payload, result);
        Assert.Null(events.LastTopic);
    }

    /// <summary>
    /// noop は null 入力でも null を返す。
    /// </summary>
    [Fact]
    public async Task NoOpState_ExecuteAsync_WhenInputNull_ReturnsNull()
    {
        // Arrange
        var state = new NoOpState();
        var events = new FakeEventProvider();
        var store = new FakeStore();

        // Act
        var result = await state.ExecuteAsync(MakeContext(events, store), null, CancellationToken.None);

        // Assert
        Assert.Null(result);
        Assert.Null(events.LastTopic);
    }

    /// <summary>
    /// DelayCompleteState は指定時間後に Unit を返す。
    /// </summary>
    [Fact]
    public async Task DelayCompleteState_ExecuteAsync_AfterDelay_ReturnsUnit()
    {
        // Arrange
        var state = new DelayCompleteState(TimeSpan.FromMilliseconds(20));
        var events = new FakeEventProvider();
        var store = new FakeStore();

        // Act
        var result = await state.ExecuteAsync(MakeContext(events, store), Unit.Value, CancellationToken.None);

        // Assert
        Assert.Equal(Unit.Value, result);
        Assert.Null(events.LastTopic);
    }

    /// <summary>
    /// DelayCompleteState はキャンセル時に完了前であれば操作キャンセル例外で打ち切られる。
    /// </summary>
    [Fact]
    public async Task DelayCompleteState_ExecuteAsync_WhenCanceledBeforeDelay_Throws()
    {
        // Arrange
        var state = new DelayCompleteState(TimeSpan.FromHours(1));
        var events = new FakeEventProvider();
        var store = new FakeStore();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        // Act
        var act = () => state.ExecuteAsync(MakeContext(events, store), Unit.Value, cts.Token);

        // Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(act);
    }
}

