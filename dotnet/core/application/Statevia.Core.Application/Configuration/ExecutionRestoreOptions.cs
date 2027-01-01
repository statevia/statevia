namespace Statevia.Core.Application.Configuration;

/// <summary>止まった実行を復元して続けるときの上限の設定。</summary>
/// <remarks>値は Worker の設定（<c>Statevia:Runtime:Worker:MaxConsecutiveRestores</c>）から渡す。範囲の検証も Worker の設定で行う。</remarks>
internal sealed class ExecutionRestoreOptions
{
    /// <summary>連続回数の上限の既定。デプロイや一時的な停止の繰り返しでは達せず、Worker を落とす Action は短い時間で止まる値。</summary>
    public const int DefaultMaxConsecutiveRestores = 10;

    /// <summary>新しく完了したノードが無いまま、同じ実行を復元してよい回数。既定 10。</summary>
    public int MaxConsecutiveRestores { get; set; } = DefaultMaxConsecutiveRestores;
}
