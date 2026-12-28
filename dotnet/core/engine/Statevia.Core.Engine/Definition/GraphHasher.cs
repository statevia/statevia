using System.Buffers;
using System.Collections;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Statevia.Core.Engine.Abstractions;

namespace Statevia.Core.Engine.Definition;

/// <summary>
/// コンパイル済みの定義（<see cref="CompiledWorkflowDefinition"/>）の要約（GraphHash）を計算する。
/// </summary>
/// <remarks>
/// <para>
/// Checkpoint の復元（Restore）のとき、実行が固定した定義の版を再コンパイルした結果と、Checkpoint に保存した値を照合するために使う。
/// 同じ定義の版でも、Engine の版が変わるとコンパイルの結果が変わりうるので、それに気づくことが目的である。
/// </para>
/// <para>
/// 対象は実行の意味を決める部分だけ: 初期状態、遷移（線形と条件）、Fork・Join の表、Wait のイベントルートと購読、
/// 状態の入力と出力の写像、状態の Action バインディング（版ピンを含む）。
/// 含めないもの: 定義の名前（Checkpoint が別に持つ）、<see cref="CompiledWorkflowDefinition.StateExecutorFactory"/> の中身（Action の実装はコンパイルの結果ではない）。
/// </para>
/// <para>
/// 計算は、対象を正規化した JSON（辞書のキーは序数の昇順、空白なし）に書き出して SHA-256 を取り、小文字の 16 進で返す。
/// 状態の宣言順・YAML の空白とコメントには依存しない。順序に意味がある並び（Fork の枝、条件ケースの評価順、購読の添字）は、定義の順を保つ。
/// Join の <c>all</c> は集合として扱い、昇順にそろえる。
/// </para>
/// </remarks>
public static class GraphHasher
{
    /// <summary>
    /// 定義の GraphHash を計算する。
    /// </summary>
    /// <param name="definition">コンパイル済みの定義。</param>
    /// <returns>SHA-256 の小文字 16 進文字列（64 文字）。</returns>
    public static string Compute(CompiledWorkflowDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteDefinition(writer, definition);
        }

        return Convert.ToHexStringLower(SHA256.HashData(buffer.WrittenSpan));
    }

    private static void WriteDefinition(Utf8JsonWriter writer, CompiledWorkflowDefinition definition)
    {
        writer.WriteStartObject();
        writer.WriteString("initialState", definition.InitialState);
        WriteMap(writer, "transitions", definition.Transitions,
            (w, facts) => WriteMap(w, facts, WriteTarget));
        WriteMap(writer, "conditionalTransitions", definition.ConditionalTransitions,
            (w, facts) => WriteMap(w, facts, WriteFactTransition));
        WriteMap(writer, "forkTable", definition.ForkTable, WriteStringList);
        WriteMap(writer, "joinTable", definition.JoinTable, WriteSortedStringSet);
        WriteMap(writer, "waitEventRouteTable", definition.WaitEventRouteTable,
            (w, routes) => WriteMap(w, routes, (rw, route) => rw.WriteStringValue(route.Next)));
        WriteMap(writer, "waitSubscriptions", definition.WaitSubscriptions, WriteSubscriptions);
        WriteMap(writer, "stateInputs", definition.StateInputs, WriteStateInput);
        WriteMap(writer, "stateOutputs", definition.StateOutputs, (w, path) => w.WriteStringValue(path));
        WriteMap(writer, "stateActionBindings", definition.StateActionBindings, WriteActionBinding);
        writer.WriteEndObject();
    }

    private static void WriteMap<T>(
        Utf8JsonWriter writer,
        string propertyName,
        IReadOnlyDictionary<string, T> map,
        Action<Utf8JsonWriter, T> writeValue)
    {
        writer.WritePropertyName(propertyName);
        WriteMap(writer, map, writeValue);
    }

    private static void WriteMap<T>(
        Utf8JsonWriter writer,
        IReadOnlyDictionary<string, T> map,
        Action<Utf8JsonWriter, T> writeValue)
    {
        writer.WriteStartObject();
        foreach (var (key, value) in map.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            writer.WritePropertyName(key);
            writeValue(writer, value);
        }

        writer.WriteEndObject();
    }

    private static void WriteStringList(Utf8JsonWriter writer, IReadOnlyList<string> values)
    {
        writer.WriteStartArray();
        foreach (var value in values)
        {
            writer.WriteStringValue(value);
        }

        writer.WriteEndArray();
    }

    private static void WriteSortedStringSet(Utf8JsonWriter writer, IReadOnlyList<string> values) =>
        WriteStringList(writer, values.OrderBy(value => value, StringComparer.Ordinal).ToList());

    private static void WriteTarget(Utf8JsonWriter writer, TransitionTarget target)
    {
        writer.WriteStartObject();
        if (target.Next is not null)
        {
            writer.WriteString("next", target.Next);
        }

        if (target.Fork is not null)
        {
            writer.WritePropertyName("fork");
            WriteStringList(writer, target.Fork);
        }

        writer.WriteBoolean("end", target.End);
        writer.WriteEndObject();
    }

    private static void WriteFactTransition(Utf8JsonWriter writer, CompiledFactTransition transition)
    {
        writer.WriteStartObject();
        if (transition.LinearTarget is not null)
        {
            writer.WritePropertyName("linear");
            WriteTarget(writer, transition.LinearTarget);
        }

        writer.WritePropertyName("cases");
        writer.WriteStartArray();
        foreach (var conditionCase in transition.Cases)
        {
            writer.WriteStartObject();
            if (conditionCase.Order is { } order)
            {
                writer.WriteNumber("order", order);
            }

            writer.WriteNumber("declarationIndex", conditionCase.DeclarationIndex);
            writer.WritePropertyName("when");
            writer.WriteStartObject();
            writer.WriteString("path", conditionCase.When.Path);
            writer.WriteString("op", conditionCase.When.Op);
            writer.WritePropertyName("value");
            WriteValue(writer, conditionCase.When.Value);
            writer.WriteEndObject();
            writer.WritePropertyName("target");
            WriteTarget(writer, conditionCase.Target);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        if (transition.DefaultTarget is not null)
        {
            writer.WritePropertyName("default");
            WriteTarget(writer, transition.DefaultTarget);
        }

        writer.WriteEndObject();
    }

    private static void WriteSubscriptions(Utf8JsonWriter writer, IReadOnlyList<WaitSubscriptionDefinition> subscriptions)
    {
        writer.WriteStartArray();
        foreach (var subscription in subscriptions)
        {
            writer.WriteStartObject();
            writer.WriteString("topic", subscription.Topic);
            writer.WriteString("key", subscription.Key);
            writer.WriteString("resumeEventName", subscription.ResumeEventName);
            writer.WriteString("next", subscription.Next);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private static void WriteStateInput(Utf8JsonWriter writer, StateInputDefinition input)
    {
        writer.WriteStartObject();
        if (input.Path is not null)
        {
            writer.WriteString("path", input.Path);
        }

        if (input.Values is not null)
        {
            writer.WritePropertyName("values");
            WriteMap(writer, input.Values, (w, value) =>
            {
                w.WriteStartObject();
                if (value.Path is not null)
                {
                    w.WriteString("path", value.Path);
                }

                w.WritePropertyName("literal");
                WriteValue(w, value.Literal);
                w.WriteEndObject();
            });
        }

        writer.WriteEndObject();
    }

    private static void WriteActionBinding(Utf8JsonWriter writer, StateActionBinding binding)
    {
        writer.WriteStartObject();
        writer.WriteString("logicalActionId", binding.LogicalActionId);
        writer.WriteString("resolvedModuleVersion", binding.ResolvedModuleVersion);
        writer.WriteString("moduleId", binding.ModuleId);
        writer.WriteString("actionName", binding.ActionName);
        writer.WriteEndObject();
    }

    /// <summary>
    /// 条件の比較値・入力のリテラルのような任意の値を、正規化した JSON として書く（オブジェクトのキーは序数の昇順）。
    /// </summary>
    private static void WriteValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case JsonElement element:
                WriteValue(writer, CheckpointValueFromElement(element));
                break;
            case string text:
                writer.WriteStringValue(text);
                break;
            case bool flag:
                writer.WriteBooleanValue(flag);
                break;
            case sbyte or byte or short or ushort or int or uint or long or ulong:
                writer.WriteNumberValue(Convert.ToDecimal(value, CultureInfo.InvariantCulture));
                break;
            case decimal number:
                writer.WriteNumberValue(number);
                break;
            case float or double:
                WriteFloatingPoint(writer, Convert.ToDouble(value, CultureInfo.InvariantCulture));
                break;
            case IDictionary dictionary:
                writer.WriteStartObject();
                foreach (var (key, item) in dictionary.Keys.Cast<object>()
                             .Select(key => (Key: Convert.ToString(key, CultureInfo.InvariantCulture) ?? string.Empty, Item: dictionary[key]))
                             .OrderBy(pair => pair.Key, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(key);
                    WriteValue(writer, item);
                }

                writer.WriteEndObject();
                break;
            case IEnumerable sequence:
                writer.WriteStartArray();
                foreach (var item in sequence)
                {
                    WriteValue(writer, item);
                }

                writer.WriteEndArray();
                break;
            default:
                writer.WriteStringValue(Convert.ToString(value, CultureInfo.InvariantCulture));
                break;
        }
    }

    private static void WriteFloatingPoint(Utf8JsonWriter writer, double number)
    {
        // 整数と同じ値（1 と 1.0）は同じ表現にそろえる。decimal に収まらない値（極端な大きさ・NaN・無限大）は文字列で書く。
        if (double.IsFinite(number) && Math.Abs(number) < 7.9e27)
        {
            writer.WriteNumberValue(Convert.ToDecimal(number, CultureInfo.InvariantCulture));
            return;
        }

        writer.WriteStringValue(number.ToString("R", CultureInfo.InvariantCulture));
    }

    private static object? CheckpointValueFromElement(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => element.TryGetDecimal(out var number) ? number : element.GetDouble(),
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Array => element.EnumerateArray().Select(CheckpointValueFromElement).ToList(),
            JsonValueKind.Object => element.EnumerateObject()
                .ToDictionary(property => property.Name, property => CheckpointValueFromElement(property.Value), StringComparer.Ordinal),
            _ => element.GetRawText()
        };
}
