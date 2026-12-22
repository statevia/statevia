namespace Statevia.Core.Application.Contracts.Persistence;

/// <summary>Engine から作ったグラフの書き込みの結果。</summary>
public enum ExecutionGraphWriteResult
{
    /// <summary>実行が既に終端か、行が無いので書かなかった。最後のグラフは、終端の Checkpoint から投影が書く。</summary>
    NotActive = 0,

    /// <summary>グラフを書いた。変わっていなければ世代だけを進めた。</summary>
    Written = 1,

    /// <summary>新しい持ち主か、より新しい保存のグラフが既にあるので書かなかった。</summary>
    Superseded = 2
}
