namespace Statevia.Core.Engine.Abstractions;

/// <summary>
/// 状態の失敗を、公開コードつきの失敗理由（<see cref="NodeFailure"/>）で伝える例外。状態の実行器が Engine へ渡すほか、Engine も自分で付ける理由に使う。
/// </summary>
/// <remarks>
/// <para>Engine はこの例外を捕まえると、<see cref="Failure"/> を Node に残して <c>Failed</c> で閉じる。
/// 例外の本文（<see cref="Exception.Message"/>）は Node に残さない。</para>
/// <para>それ以外の例外は <see cref="NodeFailure.Generic"/> として残す。理由を指定しないコンストラクターで作った場合も同じ。</para>
/// </remarks>
public sealed class StateExecutionFailedException : Exception
{
    /// <summary>理由を指定せずに作る。<see cref="Failure"/> は <see cref="NodeFailure.Generic"/> になる。</summary>
    public StateExecutionFailedException()
        : this(NodeFailure.Generic)
    {
    }

    /// <summary>本文だけを指定して作る。<see cref="Failure"/> は <see cref="NodeFailure.Generic"/> になる。</summary>
    /// <param name="message">例外の本文。Node には残さない。</param>
    public StateExecutionFailedException(string message)
        : base(message)
    {
        Failure = NodeFailure.Generic;
    }

    /// <summary>本文と原因を指定して作る。<see cref="Failure"/> は <see cref="NodeFailure.Generic"/> になる。</summary>
    /// <param name="message">例外の本文。Node には残さない。</param>
    /// <param name="innerException">原因となった例外。Node には残さない。</param>
    public StateExecutionFailedException(string message, Exception innerException)
        : base(message, innerException)
    {
        Failure = NodeFailure.Generic;
    }

    /// <summary>失敗理由を指定して作る。</summary>
    /// <param name="failure">Node に残す失敗理由。</param>
    /// <param name="innerException">原因となった例外（任意）。Node には残さない。</param>
    /// <exception cref="ArgumentNullException"><paramref name="failure"/> が null。</exception>
    /// <exception cref="ArgumentException"><see cref="NodeFailure.Code"/> が空白。</exception>
    public StateExecutionFailedException(NodeFailure failure, Exception? innerException = null)
        : base(CreateMessage(failure), innerException)
    {
        Failure = failure;
    }

    /// <summary>Node に残す失敗理由。</summary>
    public NodeFailure Failure { get; }

    private static string CreateMessage(NodeFailure failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        if (string.IsNullOrWhiteSpace(failure.Code))
        {
            throw new ArgumentException("NodeFailure.Code must not be empty.", nameof(failure));
        }

        return $"State execution failed with code '{failure.Code}'.";
    }
}
