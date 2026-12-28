using System.Text.Json.Serialization;

namespace Statevia.Core.Engine.Abstractions;

/// <summary>
/// Checkpoint に入る実行のフェーズ。Host の側の状態（載っているか、Unload 済みか、Abort したか）は含めない。
/// </summary>
/// <remarks>HTTP に出す実行ステータスとは別。</remarks>
[JsonConverter(typeof(JsonStringEnumConverter<ExecutionPhase>))]
public enum ExecutionPhase
{
    /// <summary>実行を作り、入力を受けたが、まだ何も発行していない。ノードは無い。</summary>
    Created,

    /// <summary>発行済みのノードがある。</summary>
    Running,

    /// <summary>発行済みのノードが 0 で、残りは待機と Join 待ちだけ。所有を手放して Unload してよい。</summary>
    Parked,

    /// <summary>完了・失敗・取り消しのどれかで終わった。発行済みと待機は 0。</summary>
    Terminal
}
