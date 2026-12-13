namespace Statevia.Core.Application.Contracts;

/// <summary>
/// 実行の所有を持つはずの Worker が、所有を失っていた（回復か他の Worker が所有の世代を上げた）ことを表す例外。
/// </summary>
/// <remarks>
/// <para>実行の記録を書くトランザクションの最初で所有を確かめ、失っていたときに投げる。トランザクションはロールバックされ、
/// 実行の状態・グラフ・監査イベント・重複抑止の記録を書かない。所有を失った Worker が、新しい持ち主の進めた実行の記録を上書きしないため。</para>
/// <para>Worker は lease 切れと同じく扱い、ローカルの所有を捨てて Unload する。work item の失敗には数えず、実行を Failed にしない。</para>
/// </remarks>
public sealed class ExecutionOwnershipLostException : Exception
{
    /// <summary>
    /// <see cref="ExecutionOwnershipLostException"/> を生成する。
    /// </summary>
    public ExecutionOwnershipLostException()
        : this("The worker lost ownership of the execution.")
    {
    }

    /// <summary>
    /// <see cref="ExecutionOwnershipLostException"/> を生成する。
    /// </summary>
    /// <param name="message">説明メッセージ。</param>
    public ExecutionOwnershipLostException(string message)
        : base(message)
    {
    }

    /// <summary>
    /// <see cref="ExecutionOwnershipLostException"/> を生成する。
    /// </summary>
    /// <param name="message">説明メッセージ。</param>
    /// <param name="innerException">内部例外。</param>
    public ExecutionOwnershipLostException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
