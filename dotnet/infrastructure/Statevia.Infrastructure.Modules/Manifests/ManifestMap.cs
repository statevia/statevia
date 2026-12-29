namespace Statevia.Infrastructure.Modules.Manifests;

/// <summary>Manifest の 1 つのマップを、決まったキーと型で読む。</summary>
/// <remarks>
/// スキーマを閉じるため、作るときに知らないキーを Module の違反にする。値の型の違いも Module の違反にする。
/// 値の無いキー（<c>key:</c> だけ）は、書き忘れと区別できないので型の違いとして扱う。
/// 必須の値が無いことは、扱いが項目ごとに違うので、呼び出し側が確かめて <see cref="ReportMissing"/> で報告する。
/// </remarks>
internal sealed class ManifestMap
{
    private readonly IReadOnlyDictionary<string, object?> _values;
    private readonly ICollection<ModuleManifestViolation> _moduleViolations;
    private readonly HashSet<string> _mistypedKeys = new(StringComparer.Ordinal);

    private ManifestMap(
        IReadOnlyDictionary<string, object?> values,
        string location,
        ICollection<ModuleManifestViolation> moduleViolations)
    {
        _values = values;
        _moduleViolations = moduleViolations;
        Location = location;
    }

    /// <summary>このマップの位置。</summary>
    public string Location { get; }

    /// <summary>値をマップとして読む。</summary>
    /// <param name="value">読む値。</param>
    /// <param name="location">値の位置。</param>
    /// <param name="moduleViolations">Module の違反の追加先。</param>
    /// <param name="allowedKeys">書いてよいキー。</param>
    /// <returns>マップ。マップでなければ、違反を足して <see langword="null"/>。</returns>
    public static ManifestMap? Create(
        object? value,
        string location,
        ICollection<ModuleManifestViolation> moduleViolations,
        IReadOnlyCollection<string> allowedKeys)
    {
        if (value is not IReadOnlyDictionary<string, object?> values)
        {
            moduleViolations.Add(new(ModuleManifestViolationReason.InvalidType, location, "Expected a mapping."));
            return null;
        }

        foreach (var key in values.Keys.Except(allowedKeys, StringComparer.Ordinal))
        {
            moduleViolations.Add(new(
                ModuleManifestViolationReason.UnknownKey,
                ManifestLocation.Append(location, key),
                "The key is not part of the module.yaml schema."));
        }

        return new ManifestMap(values, location, moduleViolations);
    }

    /// <summary>キーの位置を返す。</summary>
    /// <param name="key">キー。</param>
    /// <returns>位置。</returns>
    public string LocationOf(string key) => ManifestLocation.Append(Location, key);

    /// <summary>必須の値が無いことを報告する。型の違いを既に報告したキーには重ねない。</summary>
    /// <param name="key">キー。</param>
    /// <param name="violations">違反の追加先。Action の違反にするなら、その Action の入れ物を渡す。</param>
    public void ReportMissing(string key, ICollection<ModuleManifestViolation> violations)
    {
        if (!_mistypedKeys.Contains(key))
        {
            violations.Add(new(ModuleManifestViolationReason.MissingValue, LocationOf(key), "A non-empty value is required."));
        }
    }

    /// <summary>文字列を読む。</summary>
    /// <param name="key">キー。</param>
    /// <returns>値。キーが無いか型が違えば <see langword="null"/>。</returns>
    public string? GetString(string key) => Get<string>(key, "a string");

    /// <summary>真偽値を読む。</summary>
    /// <param name="key">キー。</param>
    /// <returns>値。キーが無いか型が違えば <see langword="null"/>。</returns>
    public bool? GetBoolean(string key) => Get<object>(key, "a boolean", value => value is bool) as bool?;

    /// <summary>0 より大きい数を読む。</summary>
    /// <param name="key">キー。</param>
    /// <returns>値。キーが無いか条件に合わなければ <see langword="null"/>。</returns>
    public double? GetPositiveNumber(string key) =>
        Get<object>(key, "a number greater than 0", value => value is long and > 0 or double and > 0) switch
        {
            long integer => integer,
            double number => number,
            _ => null,
        };

    /// <summary>正の整数を読む。</summary>
    /// <param name="key">キー。</param>
    /// <returns>値。キーが無いか条件に合わなければ <see langword="null"/>。</returns>
    public int? GetPositiveInteger(string key) =>
        Get<object>(key, "a positive integer", value => value is long and > 0 and <= int.MaxValue) is long integer
            ? (int)integer
            : null;

    /// <summary>決まったキーを持つマップを読む。</summary>
    /// <param name="key">キー。</param>
    /// <param name="allowedKeys">書いてよいキー。</param>
    /// <returns>マップ。キーが無いか型が違えば <see langword="null"/>。</returns>
    public ManifestMap? GetMap(string key, IReadOnlyCollection<string> allowedKeys) =>
        GetOpenMap(key) is { } value
            ? Create(value, LocationOf(key), _moduleViolations, allowedKeys)
            : null;

    /// <summary>作者がキーを決めるマップを読む（JSON Schema や、プロパティ名をキーにするマップ）。</summary>
    /// <param name="key">キー。</param>
    /// <returns>マップ。キーが無いか型が違えば <see langword="null"/>。</returns>
    public IReadOnlyDictionary<string, object?>? GetOpenMap(string key) =>
        Get<IReadOnlyDictionary<string, object?>>(key, "a mapping");

    /// <summary>配列を読む。</summary>
    /// <param name="key">キー。</param>
    /// <returns>配列。キーが無いか型が違えば <see langword="null"/>。</returns>
    public IReadOnlyList<object?>? GetList(string key) => Get<IReadOnlyList<object?>>(key, "a sequence");

    /// <summary>文字列の配列を読む。</summary>
    /// <param name="key">キー。</param>
    /// <returns>配列。キーが無いか型が違えば <see langword="null"/>。</returns>
    public IReadOnlyList<string>? GetStringList(string key) =>
        Get<IReadOnlyList<object?>>(key, "a sequence of strings", value => value is IReadOnlyList<object?> list && list.All(item => item is string))
            ?.Cast<string>()
            .ToList();

    private T? Get<T>(string key, string expected, Func<object?, bool>? isAccepted = null)
        where T : class
    {
        if (!_values.TryGetValue(key, out var value))
        {
            return null;
        }

        if (value is T typed && isAccepted?.Invoke(value) != false)
        {
            return typed;
        }

        _mistypedKeys.Add(key);
        _moduleViolations.Add(new(ModuleManifestViolationReason.InvalidType, LocationOf(key), $"Expected {expected}."));
        return null;
    }
}
