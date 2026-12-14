namespace Statevia.Core.Application.Services;

/// <summary>
/// プロセスの中で、同じ実行に対する処理を 1 つずつに並べるゲート。
/// </summary>
/// <remarks>
/// <para>実行 ID ごとに <see cref="SemaphoreSlim"/> を 1 つ持ち、入っている処理と待っている処理が無くなったら破棄する。
/// 使い終えたゲートを残さないので、実行の数だけ辞書が育つことはない。</para>
/// <para>並べるのはこのプロセスの中だけである。別の Worker のプロセスとの排他は、実行の所有と work item の lease が受け持つ。</para>
/// <para>ゲートはインスタンスごとに別の単位である。<see cref="ExecutionCheckpointService"/> の Checkpoint の保存と Unload の直列化は、
/// 同じ考え方の別の実装（<c>PersistUnloadGates</c>）で、このクラスにはまだ寄せていない。</para>
/// </remarks>
internal sealed class PerExecutionGate
{
    /// <summary>実行 ID ごとのゲートと、入っている処理と待っている処理の数。</summary>
    private readonly Dictionary<Guid, GateEntry> _entries = [];

    /// <summary>実行 ID ごとの辞書を守るロック。</summary>
    private readonly Lock _sync = new();

    /// <summary>
    /// 同じ実行の先の処理が抜けるまで待ってから入る。
    /// </summary>
    /// <param name="executionId">並べる単位の実行 ID。</param>
    /// <param name="ct">キャンセル。待っている間に取り消されたら入らずに <see cref="OperationCanceledException"/> を投げる。</param>
    /// <returns>破棄するとゲートから抜ける。</returns>
    public async Task<IDisposable> EnterAsync(Guid executionId, CancellationToken ct)
    {
        GateEntry entry;
        lock (_sync)
        {
            if (!_entries.TryGetValue(executionId, out var existing))
            {
                existing = new GateEntry();
                _entries[executionId] = existing;
            }

            existing.Users++;
            entry = existing;
        }

        try
        {
            await entry.Semaphore.WaitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            Leave(executionId, entry, release: false);
            throw;
        }

        return new Releaser(this, executionId, entry);
    }

    /// <summary>
    /// 同じ実行のゲートを使っている処理の数。待っている処理も数える。
    /// </summary>
    /// <remarks>単体テストで、使い終えたゲートが残らないことを確かめるため internal。</remarks>
    /// <param name="executionId">実行 ID。</param>
    /// <returns>ゲートが無ければ 0。</returns>
    internal int CountUsers(Guid executionId)
    {
        lock (_sync)
        {
            return _entries.TryGetValue(executionId, out var entry) ? entry.Users : 0;
        }
    }

    /// <summary>ゲートから抜け、使っている処理が無くなったら辞書から外して破棄する。</summary>
    private void Leave(Guid executionId, GateEntry entry, bool release)
    {
        if (release)
            entry.Semaphore.Release();

        lock (_sync)
        {
            entry.Users--;
            if (entry.Users > 0)
                return;

            _entries.Remove(executionId);
        }

        entry.Semaphore.Dispose();
    }

    /// <summary>実行ごとのゲート。<see cref="Users"/> は <see cref="_sync"/> の中でだけ読み書きする。</summary>
    private sealed class GateEntry
    {
        /// <summary>同時に 1 つだけ入れるセマフォ。</summary>
        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        /// <summary>入っている処理と待っている処理の数。</summary>
        public int Users { get; set; }
    }

    /// <summary>破棄するとゲートから抜ける。2 回目以降の破棄は何もしない。</summary>
    private sealed class Releaser(PerExecutionGate owner, Guid executionId, GateEntry entry) : IDisposable
    {
        /// <summary>抜けたら 1。</summary>
        private int _released;

        /// <inheritdoc />
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
                return;

            owner.Leave(executionId, entry, release: true);
        }
    }
}
