using System.Collections.Concurrent;

namespace Statevia.Runtime.Services;

/// <summary>
/// このワーカープロセスの中で、所有つきのセッション（所有の取得から解放まで）を開いている実行の集合。
/// </summary>
/// <remarks>
/// <para>同じ実行の work item（同じ親への <c>child.completed</c> の Resume 2 件など）を、1 つのプロセスの 2 つのスロットが同時に処理しないために使う。
/// 実行の所有はプロセスで共通の Worker の識別子に付くので、DB の所有の取得では同じプロセスの 2 つ目のスロットを止められない。
/// 2 つ目は所有を取り直して世代を上げ、先に終わったほうが所有を解放すると、もう一方がまだ動いていても所有の持ち主が空になる。</para>
/// <para>入れなかった work item は、待たずに試行に数えずに戻す（ほかの Worker が所有しているときと同じ扱い）。
/// 待つと、スロットを占めたまま、heartbeat の無い work item の lease が切れうる。</para>
/// <para>集合はプロセス内のメモリだけにある。別のプロセスとの排他は、実行の所有と work item の lease が受け持つ。</para>
/// </remarks>
internal sealed class LocalExecutionSessionSet
{
    private readonly ConcurrentDictionary<Guid, byte> _executionIds = new();

    /// <summary>実行のセッションを開く前に入る。</summary>
    /// <param name="executionId">実行 ID。</param>
    /// <returns>入れたとき <see langword="true"/>。このプロセスの別のスロットがすでに入っていれば <see langword="false"/>。</returns>
    public bool TryEnter(Guid executionId) => _executionIds.TryAdd(executionId, 0);

    /// <summary>セッションを終えた後に出る（冪等）。</summary>
    /// <param name="executionId">実行 ID。</param>
    public void Exit(Guid executionId) => _executionIds.TryRemove(executionId, out _);
}
