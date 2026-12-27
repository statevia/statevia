using Statevia.Core.Engine.Definition;
using Statevia.Core.Engine.Definition.Validation;
using Statevia.Core.Engine.Engine;
using Statevia.Core.Engine.ExecutionGraphs;
using System.Collections;
using Xunit;

namespace Statevia.Core.Engine.Tests.Definition;

/// <summary>
/// States 形式の YAML の <c>input</c> に書いたネスト map を、Loader がドットキーへ展開し、トップレベルと同じ規則で検証することを確かめる。
/// </summary>
/// <remarks>
/// <see cref="StateDefinition"/> を直接組み立てるテストでは Loader を通らないため、YAML から読み込む経路をここで固定する。
/// </remarks>
public sealed class NestedInputMapDefinitionLoadTests
{
    /// <summary>1 段のネスト map の中のパス式は path、リテラルは literal のドットキーになり、親キーは残らない。</summary>
    [Fact]
    public void Load_NestedMap_FlattensToDottedPathAndLiteral()
    {
        // Arrange
        var yaml = CreateYaml("""
                input:
                  body:
                    orderId: $.states.Prepare.output.orderId
                    currency: JPY
            """);

        // Act
        var values = LoadInputValues(yaml);

        // Assert
        Assert.Equal("$.states.Prepare.output.orderId", values["body.orderId"].Path);
        Assert.Null(values["body.orderId"].Literal);
        Assert.Equal("JPY", values["body.currency"].Literal);
        Assert.Null(values["body.currency"].Path);
        Assert.False(values.ContainsKey("body"));
    }

    /// <summary>2 段以上のネストも、論理キーを連結したドットキーになる。</summary>
    [Fact]
    public void Load_TwoLevelNestedMap_FlattensToDeepDottedKey()
    {
        // Arrange
        var yaml = CreateYaml("""
                input:
                  ship:
                    contact:
                      email: $.input.email
            """);

        // Act
        var values = LoadInputValues(yaml);

        // Assert
        Assert.Equal("$.input.email", values["ship.contact.email"].Path);
    }

    /// <summary>ネストの中の数値・真偽値・null は、型を保ったまま literal になる。</summary>
    [Fact]
    public void Load_NestedMapScalarLiterals_KeepTypes()
    {
        // Arrange
        var yaml = CreateYaml("""
                input:
                  options:
                    retries: 3
                    dryRun: true
                    note: null
            """);

        // Act
        var values = LoadInputValues(yaml);

        // Assert
        Assert.Equal(3, Convert.ToInt32(values["options.retries"].Literal, System.Globalization.CultureInfo.InvariantCulture));
        Assert.True(Assert.IsType<bool>(values["options.dryRun"].Literal));
        Assert.Null(values["options.note"].Literal);
        Assert.Null(values["options.note"].Path);
    }

    /// <summary>空の map は展開せず、空の辞書の literal のまま残る。</summary>
    [Fact]
    public void Load_EmptyNestedMap_StaysEmptyLiteral()
    {
        // Arrange
        var yaml = CreateYaml("""
                input:
                  body: {}
            """);

        // Act
        var values = LoadInputValues(yaml);

        // Assert
        var literal = Assert.IsAssignableFrom<IDictionary>(values["body"].Literal);
        Assert.Empty(literal);
    }

    /// <summary>ネスト map のキーにドットがあれば、ドットキーと同じくネストの区切りとして扱う。</summary>
    [Fact]
    public void Load_NestedMapKeyWithDot_JoinsAsDottedKey()
    {
        // Arrange
        var yaml = CreateYaml("""
                input:
                  headers:
                    X.Trace: $.input.traceId
            """);

        // Act
        var values = LoadInputValues(yaml);

        // Assert
        Assert.Equal("$.input.traceId", values["headers.X.Trace"].Path);
    }

    /// <summary>ネストの中の CallPath も path として読み込む。</summary>
    [Fact]
    public void Load_NestedMapCallPath_ParsesAsPath()
    {
        // Arrange
        var yaml = CreateYaml("""
                input:
                  body:
                    day: $.sys.now("yyyyMMdd")
            """);

        // Act
        var values = LoadInputValues(yaml);

        // Assert
        Assert.Equal("$.sys.now(\"yyyyMMdd\")", values["body.day"].Path);
    }

    /// <summary>ネストの中の <c>${...}</c> は、トップレベルと同じメッセージで拒否する。</summary>
    [Fact]
    public void Load_NestedMapTemplate_Throws()
    {
        // Arrange
        var yaml = CreateYaml("""
                input:
                  body:
                    orderId: ${orderId}
            """);

        // Act
        var ex = Assert.Throws<ArgumentException>(() => new StateWorkflowDefinitionLoader().Load(yaml));

        // Assert
        Assert.Contains("'${...}' input templates are not supported", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>ネストの中の不正なパスは、論理キーを示して拒否する。</summary>
    [Fact]
    public void Load_NestedMapInvalidPath_ThrowsWithLogicalKey()
    {
        // Arrange
        var yaml = CreateYaml("""
                input:
                  body:
                    orderId: $.vars[*]
            """);

        // Act
        var ex = Assert.Throws<ArgumentException>(() => new StateWorkflowDefinitionLoader().Load(yaml));

        // Assert
        Assert.Contains("invalid input path for key 'body.orderId'", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>ネスト map の中の空のキーは拒否する。</summary>
    [Fact]
    public void Load_NestedMapEmptyKey_Throws()
    {
        // Arrange
        var yaml = CreateYaml("""
                input:
                  body:
                    "": x
            """);

        // Act
        var ex = Assert.Throws<ArgumentException>(() => new StateWorkflowDefinitionLoader().Load(yaml));

        // Assert
        Assert.Contains("input key 'body' contains an empty child key.", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>ネスト map とドットキーで同じ論理キーを 2 回書くと拒否する（大文字小文字は区別しない）。</summary>
    [Fact]
    public void Load_NestedMapAndDottedKeyDuplicate_Throws()
    {
        // Arrange
        var yaml = CreateYaml("""
                input:
                  body:
                    orderId: $.input.a
                  Body.OrderId: $.input.b
            """);

        // Act
        var ex = Assert.Throws<ArgumentException>(() => new StateWorkflowDefinitionLoader().Load(yaml));

        // Assert
        Assert.Contains("duplicate input key", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("$.input", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>スカラーと子を同じ論理位置に書くと、action が無い状態でも拒否する。</summary>
    [Fact]
    public void Load_ScalarAndNestedChildConflict_Throws()
    {
        // Arrange
        var yaml = CreateYaml("""
                input:
                  ship: secret-literal
                  ship.address: $.input.address
            """);

        // Act
        var ex = Assert.Throws<ArgumentException>(() => new StateWorkflowDefinitionLoader().Load(yaml));

        // Assert
        Assert.Contains("input key 'ship' conflicts with 'ship.address'.", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-literal", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>セグメント単位で比べるので、<c>ship</c> と <c>shipping.x</c> は競合としない。</summary>
    [Fact]
    public void Load_KeysSharingTextPrefixOnly_DoNotConflict()
    {
        // Arrange
        var yaml = CreateYaml("""
                input:
                  ship: a
                  shipping:
                    x: b
            """);

        // Act
        var values = LoadInputValues(yaml);

        // Assert
        Assert.Equal("a", values["ship"].Literal);
        Assert.Equal("b", values["shipping.x"].Literal);
    }

    /// <summary>配列の要素や配列の中の map にパス式を書くと、論理パスを示して拒否する。</summary>
    [Theory]
    [InlineData("""
                input:
                  items:
                    - $.input.a
                    - $.input.b
            """, "input key 'items[0]': path expressions are not allowed inside arrays.")]
    [InlineData("""
                input:
                  body:
                    lines:
                      - sku: A-1
                      - sku: $.input.sku
            """, "input key 'body.lines[1].sku': path expressions are not allowed inside arrays.")]
    public void Load_PathExpressionInsideArray_ThrowsWithLogicalPath(string inputBlock, string expectedMessage)
    {
        // Arrange
        var yaml = CreateYaml(inputBlock);

        // Act
        var ex = Assert.Throws<ArgumentException>(() => new StateWorkflowDefinitionLoader().Load(yaml));

        // Assert
        Assert.Contains(expectedMessage, ex.Message, StringComparison.Ordinal);
    }

    /// <summary>リテラルだけの配列（<c>$100</c> のようにパス式でない文字列を含む）は literal のまま受理する。</summary>
    [Fact]
    public void Load_LiteralOnlyArray_StaysLiteral()
    {
        // Arrange
        var yaml = CreateYaml("""
                input:
                  prices:
                    - $100
                    - 3
                    - name: x
            """);

        // Act
        var values = LoadInputValues(yaml);

        // Assert
        var literal = Assert.IsAssignableFrom<IList>(values["prices"].Literal);
        Assert.Equal(3, literal.Count);
        Assert.Equal("$100", literal[0]);
    }

    /// <summary>展開後の論理キーが上限ちょうどの長さなら、トップレベルでもネスト map でも受理する。</summary>
    [Fact]
    public void Load_InputKeyAtMaxLength_Loads()
    {
        // Arrange
        var topLevelKey = new string('t', WorkflowDefinitionLoaderBase.MaxInputKeyLength);
        var childKey = new string('c', WorkflowDefinitionLoaderBase.MaxInputKeyLength - "body.".Length);
        var yaml = CreateYaml($"    input: {{{topLevelKey}: a, body: {{{childKey}: b}}}}");

        // Act
        var values = LoadInputValues(yaml);

        // Assert
        Assert.Equal("a", values[topLevelKey].Literal);
        Assert.Equal("b", values[$"body.{childKey}"].Literal);
    }

    /// <summary>トップレベルのキーが上限を 1 文字でも超えると拒否し、メッセージにキーの全文を入れない。</summary>
    [Fact]
    public void Load_TopLevelInputKeyOverMaxLength_ThrowsWithoutFullKey()
    {
        // Arrange
        var key = new string('t', WorkflowDefinitionLoaderBase.MaxInputKeyLength + 1);
        var yaml = CreateYaml($"    input: {{{key}: a}}");

        // Act
        var ex = Assert.Throws<ArgumentException>(() => new StateWorkflowDefinitionLoader().Load(yaml));

        // Assert
        Assert.Contains("is too long (maximum length is 256 characters).", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(key, ex.Message, StringComparison.Ordinal);
    }

    /// <summary>子キーを連結した長さが上限を 1 文字でも超えると拒否し、メッセージに子キーの全文を入れない。</summary>
    [Fact]
    public void Load_JoinedInputKeyOverMaxLength_ThrowsWithoutFullKey()
    {
        // Arrange
        var childKey = new string('c', WorkflowDefinitionLoaderBase.MaxInputKeyLength - "body.".Length + 1);
        var yaml = CreateYaml($"    input: {{body: {{{childKey}: b}}}}");

        // Act
        var ex = Assert.Throws<ArgumentException>(() => new StateWorkflowDefinitionLoader().Load(yaml));

        // Assert
        Assert.Contains("input key 'body' contains a child key", ex.Message, StringComparison.Ordinal);
        Assert.Contains("maximum length is 256 characters", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(childKey, ex.Message, StringComparison.Ordinal);
    }

    /// <summary>キーの段数と値の段数の合計が上限ちょうどの input は、書き方によらず検証を通る。</summary>
    /// <param name="input">input の YAML（フロー形式）。</param>
    [Theory]
    [MemberData(nameof(InputsAtMaxDepth))]
    public void Validate_InputAtMaxDepth_IsValid(string input)
    {
        // Arrange
        var yaml = CreateYaml($"    input: {input}");

        // Act
        var result = Level1Validator.Validate(new StateWorkflowDefinitionLoader().Load(yaml));

        // Assert
        Assert.Empty(result.Errors);
    }

    /// <summary>キーの段数と値の段数の合計が上限を 1 段でも超える input は、書き方によらず、読み込めるが検証でエラーになる。</summary>
    /// <param name="input">input の YAML（フロー形式）。</param>
    [Theory]
    [MemberData(nameof(InputsOverMaxDepth))]
    public void Validate_InputOverMaxDepth_ReturnsError(string input)
    {
        // Arrange
        var yaml = CreateYaml($"    input: {input}");

        // Act
        var result = Level1Validator.Validate(new StateWorkflowDefinitionLoader().Load(yaml));

        // Assert
        var error = Assert.Single(result.Errors);
        Assert.Contains("is nested too deeply for state 'A' (maximum depth is 50", error, StringComparison.Ordinal);
    }

    /// <summary>上限ちょうどの深さの input は、Join の input として枝の名前で包まれても、実行グラフを JSON に書ける。</summary>
    [Fact]
    public void ExportJson_InputAtMaxDepthInsideNestedJoins_Succeeds()
    {
        // Arrange
        var values = LoadInputValues(CreateYaml($"    input: {{{DottedKey(Level1Validator.MaxInputDepth)}: x}}"));
        var input = StateInputEvaluator.Apply(
            new StateInputDefinition { Values = values },
            WorkflowExecutionContext.Create(null),
            candidateInput: null);
        var joined = Enumerable.Range(0, 10)
            .Aggregate(input, (inner, _) => new Dictionary<string, object?> { ["branch"] = inner });
        var graph = new ExecutionGraph();
        graph.AddNode("J", input: joined);

        // Act
        var json = graph.ExportJson();

        // Assert
        Assert.Contains("\"branch\"", json, StringComparison.Ordinal);
    }

    /// <summary>深さが上限ちょうどの input。順に、ドットキー、ドットキーとネスト map、ドットキーと配列、空の区切りを含むキー。</summary>
    public static TheoryData<string> InputsAtMaxDepth => CreateInputsOfDepth(Level1Validator.MaxInputDepth);

    /// <summary>深さが上限を 1 段超える input。書き方は <see cref="InputsAtMaxDepth"/> と同じ。</summary>
    public static TheoryData<string> InputsOverMaxDepth => CreateInputsOfDepth(Level1Validator.MaxInputDepth + 1);

    /// <summary>指定した深さの input を、書き方を変えて並べる。</summary>
    /// <param name="depth">input の深さ。</param>
    private static TheoryData<string> CreateInputsOfDepth(int depth) => new()
    {
        $"{{{DottedKey(depth)}: x}}",
        $"{{{DottedKey(depth - 20)}: {{{DottedKey(19)}: {{b: x}}}}}}",
        $"{{{DottedKey(depth - 3)}: [[{{b: x}}]]}}",
        $"{{{DottedKey(depth - 1)}..b: x}}",
    };

    /// <summary><c>a.a.….a</c> の形のキーを作る。</summary>
    /// <param name="segments">段数。</param>
    private static string DottedKey(int segments) => string.Join('.', Enumerable.Repeat('a', segments));

    /// <summary>配列の中の長いキーは受理するが、その下のパス式を拒否するメッセージには全文を入れない。</summary>
    [Fact]
    public void Load_PathExpressionUnderLongKeyInsideArray_ThrowsWithoutFullKey()
    {
        // Arrange
        var key = new string('k', 1_000);
        var yaml = CreateYaml($"    input: {{items: [{{? {key} : [$.input.a]}}]}}");

        // Act
        var ex = Assert.Throws<ArgumentException>(() => new StateWorkflowDefinitionLoader().Load(yaml));

        // Assert
        Assert.Contains("path expressions are not allowed inside arrays.", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(key, ex.Message, StringComparison.Ordinal);
    }

    /// <summary>長いキーの下に多数の子を並べても、ドットだけの長いキーを書いても、少ない割り当てで拒否する。</summary>
    /// <remarks>時間は環境で揺れるので、割り当て量で確かめる。上限が無いと、どちらも 700MB を超える。</remarks>
    /// <param name="input">input の YAML（フロー形式）。</param>
    [Theory]
    [MemberData(nameof(OversizedKeyInputs))]
    public void Load_OversizedInputKey_ThrowsWithSmallAllocation(string input)
    {
        // Arrange
        var yaml = CreateYaml($"    input: {input}");

        // Act
        var (ex, allocatedBytes) = MeasureAllocation(() =>
            Record.Exception(() => new StateWorkflowDefinitionLoader().Load(yaml)));

        // Assert
        Assert.IsType<ArgumentException>(ex);
        Assert.InRange(allocatedBytes, 0, MaxLoadAllocatedBytes);
    }

    /// <summary>上限内のキーや、上限の無い配列の中のキーでも、子の数だけ親をたどり直したりキーを複製したりしない。</summary>
    /// <param name="input">input の YAML（フロー形式）。</param>
    [Theory]
    [MemberData(nameof(ManyChildrenInputs))]
    public void Load_ManyChildrenUnderLongKey_LoadsWithSmallAllocation(string input)
    {
        // Arrange
        var yaml = CreateYaml($"    input: {input}");

        // Act
        var (values, allocatedBytes) = MeasureAllocation(() => LoadInputValues(yaml));

        // Assert
        Assert.NotEmpty(values);
        Assert.InRange(allocatedBytes, 0, MaxLoadAllocatedBytes);
    }

    /// <summary>拒否するべき input。長いキーの下の 2,000 個の子と、ドットが 20,000 個のキー。</summary>
    public static TheoryData<string> OversizedKeyInputs => new()
    {
        $"{{? {new string('k', 120_000)} : {{{ChildEntries(2_000)}}}}}",
        $"{{? {string.Concat(Enumerable.Repeat("a.", 20_000))} : x}}",
    };

    /// <summary>受理するべき input。ドットの多い上限近くのキーの下の子と、配列の中の長いキーの下の要素。</summary>
    public static TheoryData<string> ManyChildrenInputs => new()
    {
        $"{{{string.Concat(Enumerable.Repeat("a.", 124))}a: {{{ChildEntries(8_000)}}}}}",
        $"{{items: [{{? {new string('k', 120_000)} : [{string.Join(',', Enumerable.Repeat('x', 2_000))}]}}]}}",
    };

    /// <summary>1 回の読み込みで許す割り当ての上限（64MB）。数千個の子を持つ YAML を読む分より大きく、直す前の量より小さい。</summary>
    private const long MaxLoadAllocatedBytes = 64L * 1024 * 1024;

    /// <summary><c>c0: x, c1: x, …</c> の形の子を並べる。</summary>
    /// <param name="count">子の数。</param>
    private static string ChildEntries(int count) =>
        string.Join(", ", Enumerable.Range(0, count).Select(index => $"c{index}: x"));

    /// <summary>処理の結果と、処理がこのスレッドで割り当てたバイト数を返す。</summary>
    /// <param name="action">測る処理。</param>
    private static (T Result, long AllocatedBytes) MeasureAllocation<T>(Func<T> action)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = action();
        return (result, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    /// <summary>YAML を読み込み、状態 A の input values を返す。</summary>
    /// <param name="yaml">定義 YAML。</param>
    private static IReadOnlyDictionary<string, StateInputValueDefinition> LoadInputValues(string yaml)
    {
        var def = new StateWorkflowDefinitionLoader().Load(yaml);
        var values = def.States["A"].Input?.Values;
        Assert.NotNull(values);
        return values;
    }

    /// <summary>状態 A（指定した input を持つ）だけの States 形式 YAML を作る。</summary>
    /// <param name="inputBlock">状態 A の直下に置く <c>input</c> ブロック（インデント済み）。</param>
    private static string CreateYaml(string inputBlock) => $"""
        workflow:
          name: W
        states:
          A:
        {inputBlock}
            on:
              Completed:
                end: true
        """;
}
