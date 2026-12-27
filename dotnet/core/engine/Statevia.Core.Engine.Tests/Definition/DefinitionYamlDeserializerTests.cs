using Statevia.Core.Engine.Definition;
using System.Collections;
using Xunit;

namespace Statevia.Core.Engine.Tests.Definition;

/// <summary><see cref="DefinitionYamlDeserializer"/> が、プロセスを落とし得る定義 YAML を拒否することのテスト。</summary>
public sealed class DefinitionYamlDeserializerTests
{
    /// <summary>エイリアスは、循環・重ね掛け・単純な再利用のどれも行番号つきで拒否する。</summary>
    /// <param name="content">エイリアスを含む YAML。</param>
    /// <param name="line">最初のエイリアスの行。</param>
    [Theory]
    [InlineData("x: &a {k: *a}", 1)]
    [InlineData("x: &a [1, *a]", 1)]
    [InlineData("? &a [*a]\n: 1", 1)]
    [InlineData("a: &a [x, x]\nb: &b [*a, *a]", 2)]
    [InlineData("a: &a 1\nb: 2\nc: *a", 3)]
    public void Deserialize_Throws_WhenContentContainsAlias(string content, int line)
    {
        // Act
        var ex = Assert.Throws<ArgumentException>(() => DefinitionYamlDeserializer.Deserialize(content));

        // Assert
        Assert.Equal($"YAML aliases are not supported in workflow definitions (line {line}).", ex.Message);
    }

    /// <summary>参照されないアンカーと、引用符の中の <c>*</c> は受け付ける。</summary>
    [Fact]
    public void Deserialize_Accepts_UnreferencedAnchorAndQuotedAsterisk()
    {
        // Act
        var root = Assert.IsAssignableFrom<IDictionary>(DefinitionYamlDeserializer.Deserialize("a: &a x\nb: '*a'"));

        // Assert
        Assert.Equal("x", root["a"]);
        Assert.Equal("*a", root["b"]);
    }

    /// <summary>ネストが上限ちょうどの YAML は受け付ける。</summary>
    [Fact]
    public void Deserialize_Accepts_NestingAtLimit()
    {
        // Act
        var root = DefinitionYamlDeserializer.Deserialize(NestedYaml(DefinitionYamlDeserializer.MaxNestingDepth));

        // Assert
        Assert.IsAssignableFrom<IDictionary>(root);
    }

    /// <summary>ネストが上限を超える YAML は、スタックを使い切らずに拒否する。</summary>
    /// <param name="depth">ルートのマップを含む段数。</param>
    [Theory]
    [InlineData(DefinitionYamlDeserializer.MaxNestingDepth + 1)]
    [InlineData(100_000)]
    public void Deserialize_Throws_WhenNestingExceedsLimit(int depth)
    {
        // Act
        var ex = Assert.Throws<ArgumentException>(() => DefinitionYamlDeserializer.Deserialize(NestedYaml(depth)));

        // Assert
        Assert.Contains("nested too deeply", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>ローダーからの読み込みでも、自分自身を指すエイリアスを拒否する。</summary>
    [Fact]
    public void Load_Throws_WhenInputReferencesItself()
    {
        // Arrange
        const string content = "workflow:\n  name: W\nstates:\n  A:\n    input: &a {k: *a}\n";

        // Act & Assert
        Assert.Throws<ArgumentException>(() => new StateWorkflowDefinitionLoader().Load(content));
    }

    private static string NestedYaml(int depth) =>
        $"x: {new string('[', depth - 1)}{new string(']', depth - 1)}";
}
