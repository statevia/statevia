namespace Statevia.Core.Application.Contracts.Persistence;

/// <summary>実行の状態とグラフの書き込みの結果。</summary>
public enum ExecutionProjectionWriteResult
{
    /// <summary>実行が既に終端で、遅れた <c>Running</c> を書かなかった。グラフも書いていない。</summary>
    AlreadyTerminal = 0,

    /// <summary>状態を書いた。グラフも、変わっていれば書いた。</summary>
    Written = 1,

    /// <summary>状態は書いたが、グラフは書かなかった。新しい持ち主か、より新しい保存のグラフが既にあるため。</summary>
    StatusOnly = 2
}
