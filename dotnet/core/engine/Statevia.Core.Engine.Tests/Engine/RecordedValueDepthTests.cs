using Statevia.Core.Engine.Engine;
using System.Text.Json;
using Xunit;

namespace Statevia.Core.Engine.Tests.Engine;

/// <summary>実行の記録に残す値の深さの数え方と上限（<see cref="RecordedValueDepth"/>）を検証する。</summary>
public sealed class RecordedValueDepthTests
{
    /// <summary>上限ちょうどの値は、作り方によらず超えない。</summary>
    /// <param name="kind">値の作り方。</param>
    [Theory]
    [InlineData("map")]
    [InlineData("list")]
    [InlineData("element")]
    [InlineData("object")]
    public void Exceeds_AtMaxDepth_ReturnsFalse(string kind)
    {
        // Arrange
        var value = Create(kind, RecordedValueDepth.MaxDepth);

        // Act
        var exceeds = RecordedValueDepth.Exceeds(value);

        // Assert
        Assert.False(exceeds);
    }

    /// <summary>上限を 1 段超える値は、作り方によらず超える。</summary>
    /// <param name="kind">値の作り方。</param>
    [Theory]
    [InlineData("map")]
    [InlineData("list")]
    [InlineData("element")]
    [InlineData("object")]
    public void Exceeds_OverMaxDepth_ReturnsTrue(string kind)
    {
        // Arrange
        var value = Create(kind, RecordedValueDepth.MaxDepth + 1);

        // Act
        var exceeds = RecordedValueDepth.Exceeds(value);

        // Assert
        Assert.True(exceeds);
    }

    /// <summary>包みの段数は、値の段数に足して数える。</summary>
    [Fact]
    public void Exceeds_WithWrappingDepth_CountsBoth()
    {
        // Arrange
        var value = Create("map", RecordedValueDepth.MaxDepth - 1);

        // Act
        var results = (RecordedValueDepth.Exceeds(value, 1), RecordedValueDepth.Exceeds(value, 2));

        // Assert
        Assert.Equal((false, true), results);
    }

    /// <summary>自分自身を含む辞書でも検査は終わり、深すぎる値になる。</summary>
    [Fact]
    public void Exceeds_SelfReferencingMap_ReturnsTrue()
    {
        // Arrange
        var value = new Dictionary<string, object?>();
        value["self"] = value;

        // Act
        var exceeds = RecordedValueDepth.Exceeds(value);

        // Assert
        Assert.True(exceeds);
    }

    /// <summary>深さ以外の理由で JSON にできない値は、深すぎる値として扱わない。</summary>
    [Fact]
    public void Exceeds_UnsupportedType_ReturnsFalse()
    {
        // Act
        var exceeds = RecordedValueDepth.Exceeds(typeof(string));

        // Assert
        Assert.False(exceeds);
    }

    private static object? Create(string kind, int depth) => kind switch
    {
        "map" => Nest(depth, inner => new Dictionary<string, object?> { ["a"] = inner }),
        "list" => Nest(depth, inner => new List<object?> { inner }),
        "element" => JsonSerializer.SerializeToElement(Create("map", depth)),
        "object" => Nest(depth, inner => new Box(inner)),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown kind.")
    };

    private static object? Nest(int depth, Func<object?, object?> wrap) =>
        Enumerable.Range(0, depth).Aggregate((object?)"x", (inner, _) => wrap(inner));

    /// <summary>辞書でもリストでもない、型の決まった値。</summary>
    private sealed record Box(object? Value);
}
