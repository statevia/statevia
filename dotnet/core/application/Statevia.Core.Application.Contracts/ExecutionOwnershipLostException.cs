namespace Statevia.Core.Application.Contracts;

/// <summary>
/// 実行の所有を持つはずの Worker が、所有を失っていた（回復か他の Worker が所有の世代を上げた）ことを表す例外。
/// </summary>
/// <remarks>
/// <para>実行の記録を書くトランザクションの中で、実行の状態を書いた後、Checkpoint の破棄・保存の前に所有を確かめ、失っていたときに投げる。
/// トランザクションはロールバックされ、実行の状態・グラフ・監査イベント・重複抑止の記録は残らない。所有を失った Worker が、新しい持ち主の進めた実行の記録を上書きしないため。</para>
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

    /// <summary>手元の世代の所有を失ったことを表す例外を作る。メッセージの形を経路のあいだでそろえる。</summary>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ownerGeneration">失った所有の世代（処理の入口で控えた値）。</param>
    /// <returns>作った例外。</returns>
    public static ExecutionOwnershipLostException ForGeneration(Guid executionId, long ownerGeneration) =>
        new($"The worker lost ownership of execution '{executionId:D}' (generation {ownerGeneration}).");

    /// <summary>所有を控えていない実行の記録を書こうとしたことを表す例外を作る。</summary>
    /// <param name="executionId">実行 ID。</param>
    /// <returns>作った例外。</returns>
    public static ExecutionOwnershipLostException NotHeld(Guid executionId) =>
        new($"The worker does not hold ownership of execution '{executionId:D}'.");
}
