namespace Statevia.Core.Engine.Abstractions;

/// <summary>休止していれば除去する操作（<see cref="IExecutionEngine.TryUnloadParked"/>）の結果。</summary>
public enum ParkedUnloadResult
{
    /// <summary>メモリから除去した。または、もともと載っていない。</summary>
    Unloaded,

    /// <summary>進行中のステップ・呼び出し中の Action・処理中の通知がある。落ち着くのを待ってから、もう一度試す。</summary>
    Busy,

    /// <summary>進行中の処理は無いが、休止ではない（終端、打ち切り、または発行済みのノードが残っている）。</summary>
    NotParked,
}
