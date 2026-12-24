using Statevia.Core.Engine.Abstractions;
using Xunit;

namespace Statevia.Core.Engine.Tests.Abstractions;

/// <summary>
/// <see cref="ActionIdempotencyKey"/> のテスト。同じ論理的な呼び出しには同じキー、違う呼び出しには別のキーになることを確かめる。
/// </summary>
public sealed class ActionIdempotencyKeyTests
{
    /// <summary>固定の入力に対して、手計算（SHA-256 の base64url）した期待値と一致する。</summary>
    [Theory]
    [InlineData("exec-1", "Order", 1, "v1:MlHrjSOnl7TiEkpV8CotXiLUhRqgiIUfbnDt6u45R5g")]
    [InlineData("exec-1", "Order", 2, "v1:-mdaHXaGdvgrMhmKyTkYRVava0XMzWopOdvHS8iZPA4")]
    [InlineData("exec-2", "Order", 1, "v1:klZymFKhWCuwEdPhVhCUlCTWIImTCufBzCunx95Ipow")]
    public void Create_FixedInput_ReturnsExpectedKey(string executionId, string stateName, int occurrence, string expected)
    {
        // Arrange・Act
        var key = ActionIdempotencyKey.Create(executionId, stateName, occurrence);

        // Assert
        Assert.Equal(expected, key);
    }

    /// <summary>State 名が大文字小文字だけ違っても、同じキーになる。</summary>
    [Fact]
    public void Create_StateNameDiffersOnlyByCase_ReturnsSameKey()
    {
        // Arrange・Act
        var upper = ActionIdempotencyKey.Create("exec-1", "ORDER", 1);
        var mixed = ActionIdempotencyKey.Create("exec-1", "Order", 1);
        var lower = ActionIdempotencyKey.Create("exec-1", "order", 1);

        // Assert
        Assert.Equal(upper, mixed);
        Assert.Equal(upper, lower);
    }

    /// <summary>同じ入力で何回呼んでも、同じキーになる（再発行で停止の前と同じキーになる）。</summary>
    [Fact]
    public void Create_SameInput_ReturnsSameKeyEveryTime()
    {
        // Arrange・Act
        var first = ActionIdempotencyKey.Create("exec-1", "Order", 3);
        var second = ActionIdempotencyKey.Create("exec-1", "Order", 3);

        // Assert
        Assert.Equal(first, second);
    }

    /// <summary>循環で同じ State を通るたびに Occurrence が増え、キーが変わる。</summary>
    [Fact]
    public void Create_OccurrenceIncreases_ReturnsDifferentKey()
    {
        // Arrange・Act
        var first = ActionIdempotencyKey.Create("exec-1", "Order", 1);
        var second = ActionIdempotencyKey.Create("exec-1", "Order", 2);

        // Assert
        Assert.NotEqual(first, second);
    }

    /// <summary>実行 ID か State 名が違えば、別のキーになる。</summary>
    [Fact]
    public void Create_ExecutionOrStateDiffers_ReturnsDifferentKey()
    {
        // Arrange・Act
        var baseKey = ActionIdempotencyKey.Create("exec-1", "Order", 1);
        var otherExecution = ActionIdempotencyKey.Create("exec-2", "Order", 1);
        var otherState = ActionIdempotencyKey.Create("exec-1", "Ship", 1);

        // Assert
        Assert.NotEqual(baseKey, otherExecution);
        Assert.NotEqual(baseKey, otherState);
    }

    /// <summary>キーは <c>v1:</c> で始まり、base64url の文字（英数字・<c>-</c>・<c>_</c>）だけで、パディングを持たない。</summary>
    [Fact]
    public void Create_ReturnsPrefixedBase64UrlWithoutPadding()
    {
        // Arrange・Act
        var key = ActionIdempotencyKey.Create("exec-1", "Order", 1);

        // Assert
        Assert.StartsWith("v1:", key, StringComparison.Ordinal);
        Assert.Matches("^v1:[A-Za-z0-9_-]{43}$", key);
    }

    /// <summary>不正な引数は拒否する。</summary>
    [Theory]
    [InlineData("", "Order", 1)]
    [InlineData("exec-1", " ", 1)]
    [InlineData("exec-1", "Order", 0)]
    public void Create_InvalidArgument_Throws(string executionId, string stateName, int occurrence)
    {
        // Arrange・Act
        var act = () => ActionIdempotencyKey.Create(executionId, stateName, occurrence);

        // Assert
        Assert.ThrowsAny<ArgumentException>(act);
    }
}
