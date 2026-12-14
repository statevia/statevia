using Statevia.Core.Application.Services;

namespace Statevia.Service.Api.Tests.Services;

/// <summary>同じ実行の処理をプロセスの中で 1 つずつに並べるゲート。</summary>
public sealed class PerExecutionGateTests
{
    private static readonly TimeSpan NotEnteredWithin = TimeSpan.FromMilliseconds(200);

    /// <summary>同じ実行では、先の処理が抜けるまで後の処理は入らない。</summary>
    [Fact]
    public async Task EnterAsync_WhenSameExecutionIsInside_WaitsUntilReleased()
    {
        // Arrange
        var gate = new PerExecutionGate();
        var executionId = Guid.NewGuid();
        var first = await gate.EnterAsync(executionId, CancellationToken.None);

        // Act
        var second = gate.EnterAsync(executionId, CancellationToken.None);
        var enteredBeforeRelease = await Task.WhenAny(second, Task.Delay(NotEnteredWithin)) == second;
        first.Dispose();
        using var secondEntered = await second.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.False(enteredBeforeRelease);
    }

    /// <summary>別の実行どうしは待たせない。</summary>
    [Fact]
    public async Task EnterAsync_WhenOtherExecutionIsInside_EntersImmediately()
    {
        // Arrange
        var gate = new PerExecutionGate();
        using var first = await gate.EnterAsync(Guid.NewGuid(), CancellationToken.None);

        // Act
        var second = gate.EnterAsync(Guid.NewGuid(), CancellationToken.None);

        // Assert
        using var secondEntered = await second.WaitAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>入った処理と待った処理がすべて抜けたら、ゲートは残らない。</summary>
    [Fact]
    public async Task Dispose_WhenAllUsersLeft_RemovesGate()
    {
        // Arrange
        var gate = new PerExecutionGate();
        var executionId = Guid.NewGuid();
        var first = await gate.EnterAsync(executionId, CancellationToken.None);
        var second = gate.EnterAsync(executionId, CancellationToken.None);
        var usersWhileWaiting = gate.CountUsers(executionId);

        // Act
        first.Dispose();
        (await second.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();

        // Assert
        Assert.Equal(2, usersWhileWaiting);
        Assert.Equal(0, gate.CountUsers(executionId));
    }

    /// <summary>待っている間に取り消された処理は入らず、ゲートの利用数からも外れる。</summary>
    [Fact]
    public async Task EnterAsync_WhenCancelledWhileWaiting_ThrowsAndLeavesGate()
    {
        // Arrange
        var gate = new PerExecutionGate();
        var executionId = Guid.NewGuid();
        using var first = await gate.EnterAsync(executionId, CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        var second = gate.EnterAsync(executionId, cancellation.Token);

        // Act
        await cancellation.CancelAsync();

        // Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        Assert.Equal(1, gate.CountUsers(executionId));
    }

    /// <summary>同じ解放を 2 回呼んでも、ほかの処理の分まで抜けない。</summary>
    [Fact]
    public async Task Dispose_WhenCalledTwice_ReleasesOnce()
    {
        // Arrange
        var gate = new PerExecutionGate();
        var executionId = Guid.NewGuid();
        var first = await gate.EnterAsync(executionId, CancellationToken.None);
        first.Dispose();
        using var second = await gate.EnterAsync(executionId, CancellationToken.None);

        // Act
        first.Dispose();
        var third = gate.EnterAsync(executionId, CancellationToken.None);
        var thirdEntered = await Task.WhenAny(third, Task.Delay(NotEnteredWithin)) == third;

        // Assert
        Assert.False(thirdEntered);
        Assert.Equal(2, gate.CountUsers(executionId));
    }
}
