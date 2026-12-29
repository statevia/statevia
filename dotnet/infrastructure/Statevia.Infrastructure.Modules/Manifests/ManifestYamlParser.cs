using Statevia.Core.Engine.Definition;
using System.Collections;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Statevia.Infrastructure.Modules.Manifests;

/// <summary><c>module.yaml</c> の本文を、文字列のキーを持つマップ・配列・スカラーに変換する。</summary>
/// <remarks>
/// <para>
/// 読み込みは定義 YAML と同じ <see cref="DefinitionYamlDeserializer"/> で行う。エイリアスと深すぎるネストはそこで拒否される。
/// </para>
/// <para>
/// <see cref="DefinitionYamlDeserializer"/> は、重複したキーを後の値で上書きし、2 つ目以降の文書を読まない。
/// 書いた内容が黙って捨てられるので、ここで見つけて拒否する。
/// </para>
/// </remarks>
internal static class ManifestYamlParser
{
    /// <summary>本文を読み込む。</summary>
    /// <param name="content">YAML の本文。</param>
    /// <param name="violations">違反の追加先。</param>
    /// <returns>
    /// ルートの値。マップは <c>Dictionary&lt;string, object?&gt;</c>、配列は <c>List&lt;object?&gt;</c>、
    /// 数値は <see cref="long"/> か有限の <see cref="double"/> になる。違反があるときの値は使わない。
    /// </returns>
    public static object? Parse(string content, ManifestViolationCollection violations)
    {
        try
        {
            var root = DefinitionYamlDeserializer.Deserialize(content, preserveScalarTypes: true);
            RejectDiscardedContent(content, violations);
            return Normalize(root, null, violations);
        }
        catch (YamlException ex)
        {
            // 例外の本文には Manifest の値が入ることがあるので、行番号だけを残す。
            violations.Add(new(ModuleManifestViolationReason.InvalidYaml, $"line {ex.Start.Line}", "The file is not valid YAML, or an unquoted value could not be read as a number."));
        }
        catch (ArgumentException ex)
        {
            // エイリアスか深すぎるネスト。本文は固定の文と行番号だけで、Manifest の値を含まない。
            violations.Add(new(ModuleManifestViolationReason.InvalidYaml, string.Empty, ex.Message));
        }

        return null;
    }

    private static void RejectDiscardedContent(string content, ManifestViolationCollection violations)
    {
        var parser = new Parser(new StringReader(content));
        var containers = new Stack<Container>();
        var documentCount = 0;
        while (parser.MoveNext())
        {
            switch (parser.Current)
            {
                case DocumentStart start when ++documentCount > 1:
                    violations.Add(new(
                        ModuleManifestViolationReason.InvalidYaml,
                        $"line {start.Start.Line}",
                        "The file must contain exactly one YAML document."));
                    return;
                case MappingEnd or SequenceEnd:
                    containers.Pop();
                    break;
                case NodeEvent node:
                    if (containers.TryPeek(out var parent) && !parent.TryAccept(node))
                    {
                        violations.Add(new(
                            ModuleManifestViolationReason.DuplicateKey,
                            $"line {node.Start.Line}",
                            "The same key appears more than once in a mapping."));
                    }

                    var isMapping = node is MappingStart;
                    if (isMapping || node is SequenceStart)
                    {
                        containers.Push(new Container(isMapping));
                    }

                    break;
            }
        }
    }

    private static object? Normalize(object? value, ManifestPath? path, ManifestViolationCollection violations)
    {
        // 違反があれば値は使わない。上限の後も位置を組み立て続けると、小さなファイルで CPU とメモリを長く使う。
        if (violations.IsFull)
        {
            return null;
        }

        switch (value)
        {
            case null or string or bool or long:
                return value;
            case double number when double.IsFinite(number):
                return number;
            case IDictionary map:
                return NormalizeMap(map, path, violations);
            case IList list:
                return list.Cast<object?>()
                    .Select((item, index) => Normalize(item, new ManifestPath(path, null, index), violations))
                    .ToList();
            default:
                violations.Add(new(
                    ModuleManifestViolationReason.InvalidType,
                    path?.ToString() ?? string.Empty,
                    "Expected a string, boolean, or finite number. Quote the value to use it as a string."));
                return null;
        }
    }

    private static Dictionary<string, object?> NormalizeMap(
        IDictionary map,
        ManifestPath? path,
        ManifestViolationCollection violations)
    {
        var normalized = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in map)
        {
            if (violations.IsFull)
            {
                break;
            }

            if (entry.Key is string key)
            {
                normalized[key] = Normalize(entry.Value, new ManifestPath(path, key), violations);
                continue;
            }

            violations.Add(new(
                ModuleManifestViolationReason.InvalidType,
                path?.ToString() ?? string.Empty,
                "Keys must be strings. Quote keys that look like booleans or numbers."));
        }

        return normalized;
    }

    /// <summary>読んでいる途中のマップか配列。マップなら、出てきたキーを覚える。</summary>
    private sealed class Container(bool isMapping)
    {
        private readonly HashSet<string> _keys = new(StringComparer.Ordinal);
        private bool _isAfterKey;

        /// <summary>子の要素を 1 つ受け取る。</summary>
        /// <param name="node">子の要素の始まり。</param>
        /// <returns>既にあるキーなら <see langword="false"/>。</returns>
        public bool TryAccept(NodeEvent node)
        {
            if (!isMapping)
            {
                return true;
            }

            var isKey = !_isAfterKey;
            _isAfterKey = isKey;
            return !isKey || node is not Scalar scalar || _keys.Add(scalar.Value);
        }
    }
}
