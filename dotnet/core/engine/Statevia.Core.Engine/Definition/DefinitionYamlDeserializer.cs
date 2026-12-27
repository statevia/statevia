using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Statevia.Core.Engine.Definition;

/// <summary>定義 YAML を、マップ・配列・スカラーの素のオブジェクトへ読み込む。</summary>
/// <remarks>
/// <para>定義 YAML を解析する入口はここだけにする。ローダーと、Service API の形式判定（states / nodes）が使う。</para>
/// <para>
/// セキュリティ: YAML のエイリアス（<c>*name</c>）を拒否する。自分自身を指すアンカーは循環したオブジェクトになり、
/// 後段の再帰がスタックを使い切ってプロセスごと落ちる。エイリアスの重ね掛けは、小さな YAML を指数的に膨らませる。
/// どちらもサイズの上限では防げない。参照されないアンカー（<c>&amp;name</c>）だけなら害が無いので受け付ける。
/// </para>
/// <para>マップと配列のネストは <see cref="MaxNestingDepth"/> 段までにする。深いネストも、再帰でスタックを使い切るため。</para>
/// </remarks>
public static class DefinitionYamlDeserializer
{
    /// <summary>定義 YAML のマップと配列のネストの上限（50 段。ルートのマップを 1 段目と数える）。</summary>
    /// <remarks>
    /// コンパイル結果の JSON は <c>System.Text.Json</c> の既定の深さの上限（64 段）で書き出す。
    /// 状態の input は、JSON では YAML より数段深くなるので、余裕を見て 50 段にする。
    /// </remarks>
    public const int MaxNestingDepth = 50;

    private static readonly IDeserializer PlainDeserializer = CreateBuilder().Build();

    private static readonly IDeserializer ScalarPreservingDeserializer = CreateBuilder()
        .WithNodeTypeResolver(new ScalarPreservingNodeTypeResolver())
        .Build();

    /// <summary>定義 YAML を読み込む。エイリアスを含む YAML と、ネストが深すぎる YAML は拒否する。</summary>
    /// <param name="content">定義 YAML（JSON も可）。</param>
    /// <param name="preserveScalarTypes">
    /// <see langword="true"/> のとき、引用符の無い真偽値・数値を文字列ではなくその型で読む。
    /// </param>
    /// <returns>読み込んだルートの値。本文が空なら <see langword="null"/>。</returns>
    /// <exception cref="ArgumentException">エイリアスを含むとき、またはネストが <see cref="MaxNestingDepth"/> 段を超えるとき。</exception>
    /// <exception cref="YamlException">YAML として解析できないとき。</exception>
    public static object? Deserialize(string content, bool preserveScalarTypes = false)
    {
        ArgumentNullException.ThrowIfNull(content);
        RejectUnsafeStructure(content);

        var deserializer = preserveScalarTypes ? ScalarPreservingDeserializer : PlainDeserializer;
        return deserializer.Deserialize<object>(new StringReader(content));
    }

    private static DeserializerBuilder CreateBuilder() =>
        new DeserializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .IgnoreUnmatchedProperties();

    /// <summary>
    /// オブジェクトを組み立てる前に、構文イベントだけを読んで、エイリアスと深すぎるネストを拒否する。
    /// </summary>
    /// <remarks>デシリアライズの途中で投げると YamlDotNet が別の例外で包むため、先に調べる。読むのは、デシリアライズと同じ最初の文書だけ。</remarks>
    private static void RejectUnsafeStructure(string content)
    {
        var parser = new Parser(new StringReader(content));
        var depth = 0;
        while (parser.MoveNext() && parser.Current is not DocumentEnd)
        {
            depth += parser.Current switch
            {
                AnchorAlias alias => throw new ArgumentException(
                    $"YAML aliases are not supported in workflow definitions (line {alias.Start.Line})."),
                MappingStart or SequenceStart when depth == MaxNestingDepth => throw new ArgumentException(
                    $"Workflow definition is nested too deeply (line {parser.Current.Start.Line}; maximum depth is {MaxNestingDepth})."),
                MappingStart or SequenceStart => 1,
                MappingEnd or SequenceEnd => -1,
                _ => 0
            };
        }
    }
}
