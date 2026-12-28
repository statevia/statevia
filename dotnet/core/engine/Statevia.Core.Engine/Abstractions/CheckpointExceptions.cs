namespace Statevia.Core.Engine.Abstractions;

/// <summary>
/// Restore に渡された Checkpoint が、読めない・取り違え・壊れているなど、再試行しても直らない（恒久的な）理由で拒否されたことを表す。
/// </summary>
/// <remarks>
/// <see cref="InvalidOperationException"/> から派生させ、Restore の失敗を InvalidOperationException として扱っている呼び出し元を壊さない。
/// 自動で新しい定義へ移したり、v1 を読む専用の経路を作ったりしない。メッセージに Checkpoint の入力・出力を含めない。
/// </remarks>
public class CheckpointInvalidException : InvalidOperationException
{
    /// <summary>既定のメッセージで生成する。</summary>
    public CheckpointInvalidException()
        : base("The checkpoint is invalid.")
    {
    }

    /// <summary>拒否した理由を指定して生成する。</summary>
    /// <param name="message">拒否した理由。Checkpoint の中身（入力・出力）は含めない。</param>
    public CheckpointInvalidException(string message)
        : base(message)
    {
    }

    /// <summary>拒否した理由と原因の例外を指定して生成する。</summary>
    /// <param name="message">拒否した理由。</param>
    /// <param name="innerException">原因の例外。</param>
    public CheckpointInvalidException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Restore に渡された Checkpoint の形式の版が、この Engine より新しいことを表す。
/// </summary>
/// <remarks>
/// 新しい Engine なら読めるので、恒久的な失敗（<see cref="CheckpointInvalidException"/>）とは区別する。
/// 新しい Engine を載せた Worker に任せるかどうかは、受け取った Host が決める。
/// </remarks>
public sealed class CheckpointVersionNewerException : InvalidOperationException
{
    /// <summary>既定のメッセージで生成する。</summary>
    public CheckpointVersionNewerException()
        : base("The checkpoint schema version is newer than supported.")
    {
    }

    /// <summary>拒否した理由を指定して生成する。</summary>
    /// <param name="message">拒否した理由。</param>
    public CheckpointVersionNewerException(string message)
        : base(message)
    {
    }

    /// <summary>拒否した理由と原因の例外を指定して生成する。</summary>
    /// <param name="message">拒否した理由。</param>
    /// <param name="innerException">原因の例外。</param>
    public CheckpointVersionNewerException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
