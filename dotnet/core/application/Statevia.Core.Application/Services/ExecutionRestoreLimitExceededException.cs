namespace Statevia.Core.Application.Services;

/// <summary>
/// 新しく完了したノードが無いまま、実行の復元が連続回数の上限に達したので、Engine に載せなかったことを表す。
/// </summary>
/// <remarks>Worker は、この実行を <see cref="NodeFailureCodes.ExecutionRestoreLimitExceeded"/> で終える。呼ぶたびに Worker を落とす Action を、いつまでも呼ばないため。</remarks>
public sealed class ExecutionRestoreLimitExceededException : Exception
{
    /// <summary>既定のメッセージで生成する。</summary>
    public ExecutionRestoreLimitExceededException()
        : base("The execution reached the limit of consecutive restores without progress.")
    {
    }

    /// <summary>メッセージを指定して生成する。</summary>
    /// <param name="message">例外メッセージ。</param>
    public ExecutionRestoreLimitExceededException(string message)
        : base(message)
    {
    }

    /// <summary>メッセージと原因の例外を指定して生成する。</summary>
    /// <param name="message">例外メッセージ。</param>
    /// <param name="innerException">原因の例外。</param>
    public ExecutionRestoreLimitExceededException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
