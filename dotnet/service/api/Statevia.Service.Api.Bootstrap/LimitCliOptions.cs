using System.Globalization;

namespace Statevia.Service.Api.Bootstrap;

/// <summary><c>limit</c> コマンドの操作。</summary>
internal enum LimitCliAction
{
    /// <summary>操作が無い、または未知。ヘルプを出す。</summary>
    None,

    /// <summary>上書きを追加または更新する（<c>limit set</c>）。</summary>
    Set,

    /// <summary>上書きを消す（<c>limit unset</c>）。</summary>
    Unset,

    /// <summary>全キーの実効値を出す（<c>limit list</c>）。</summary>
    List,
}

/// <summary><c>limit</c> コマンド（テナント上限の上書き）の引数。</summary>
internal sealed class LimitCliOptions
{
    /// <summary>操作。</summary>
    public LimitCliAction Action { get; init; }

    /// <summary>ヘルプ表示。</summary>
    public bool ShowHelp { get; init; }

    /// <summary>ヘルプのみ（<c>-h</c> / <c>--help</c>）。</summary>
    public bool IsHelpOnly { get; init; }

    /// <summary>テナントキー。</summary>
    public string TenantKey { get; init; } = "";

    /// <summary>カタログのキー文字列（set / unset）。</summary>
    public string KeyName { get; init; } = "";

    /// <summary>上書きの値（set）。数値として読めないときは null。</summary>
    public decimal? Value { get; init; }

    /// <summary><c>--value</c> に渡された文字列。数値として読めないときのエラーに使う。</summary>
    public string? RawValue { get; init; }

    /// <summary>引数を解析する。</summary>
    /// <remarks>値はカルチャに左右されないよう、小数点は <c>.</c> だけを受け付ける（指数表記と桁区切りは受け付けない）。</remarks>
    /// <param name="args"><c>limit</c> より後ろの引数。先頭は操作（<c>set</c> / <c>unset</c> / <c>list</c>）。</param>
    /// <returns>
    /// 解析結果。操作が無い、未知の引数、必須の値が無いときは <see cref="ShowHelp"/> が <see langword="true"/>。
    /// <c>--help</c> があっても、未知の操作や引数が混ざっていれば <see cref="IsHelpOnly"/> は <see langword="false"/>（終了コード 1）。
    /// </returns>
    /// <exception cref="ArgumentException">値を取るオプションの後に値が無いとき、または同じオプションを 2 回指定したとき。</exception>
    public static LimitCliOptions Parse(string[] args)
    {
        var action = args.FirstOrDefault() switch
        {
            "set" => LimitCliAction.Set,
            "unset" => LimitCliAction.Unset,
            "list" => LimitCliAction.List,
            _ => LimitCliAction.None,
        };
        string? tenantKey = null;
        string? keyName = null;
        string? rawValue = null;
        var helpRequested = false;
        var hasUnknown = false;

        for (var index = action == LimitCliAction.None ? 0 : 1; index < args.Length; index++)
        {
            var arg = args[index];
            switch (arg)
            {
                case "-h":
                case "--help":
                    helpRequested = true;
                    break;
                case "--tenant-key":
                    tenantKey = ReadOnce(tenantKey, args, ref index, arg);
                    break;
                case "--key" when action is LimitCliAction.Set or LimitCliAction.Unset:
                    keyName = ReadOnce(keyName, args, ref index, arg);
                    break;
                case "--value" when action == LimitCliAction.Set:
                    rawValue = ReadOnce(rawValue, args, ref index, arg);
                    break;
                default:
                    hasUnknown = true;
                    break;
            }
        }

        var missingRequired = action switch
        {
            LimitCliAction.Set => string.IsNullOrWhiteSpace(tenantKey) || string.IsNullOrWhiteSpace(keyName) || rawValue is null,
            LimitCliAction.Unset => string.IsNullOrWhiteSpace(tenantKey) || string.IsNullOrWhiteSpace(keyName),
            LimitCliAction.List => string.IsNullOrWhiteSpace(tenantKey),
            _ => false,
        };

        return new LimitCliOptions
        {
            Action = action,
            ShowHelp = action == LimitCliAction.None || helpRequested || hasUnknown || missingRequired,
            IsHelpOnly = helpRequested && !hasUnknown,
            TenantKey = tenantKey ?? "",
            KeyName = keyName ?? "",
            RawValue = rawValue,
            Value = rawValue is not null
                && decimal.TryParse(rawValue, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
                    ? value
                    : null,
        };
    }

    /// <summary>値を取るオプションを読む。同じオプションの 2 回目は、取り違えたテナントや値で書かないよう拒否する。</summary>
    private static string ReadOnce(string? current, string[] args, ref int index, string flag) =>
        current is null
            ? CliArgReader.RequireValue(args, ref index, flag)
            : throw new ArgumentException($"{flag} is specified more than once.");
}
