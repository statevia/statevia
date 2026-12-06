using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Statevia.Core.Application.Contracts.Limits;

namespace Statevia.Runtime.Services;

/// <summary>
/// テナント上限の上書きのプロセス内スナップショット。<see cref="ITenantLimitResolver"/> の実装で、API・Worker・Scheduler に 1 つずつ置く。
/// </summary>
/// <remarks>
/// <para>評価は DB を待たない。スナップショットが <see cref="RefreshInterval"/> より古いときは、その評価を現在のスナップショットで返し、裏の再読込を 1 本だけ起こす。同時に期限切れを見た評価が何本あっても、再読込はプロセス内で 1 本にまとまる。</para>
/// <para>再読込は全テナントの上書き行を 1 クエリで読み、成功したときだけ原子的に差し替える。失敗したときは直前に成功したスナップショットを使い続ける。一度も成功していないあいだは上書き無しとしてデプロイ既定を返す。どちらでも無制限にはしない。</para>
/// <para>起動時に裏で初回の読込を始める。そのあとは評価が起きたときだけ期限を見るので、評価の無いプロセスは上書き表をポーリングしない。Worker の heartbeat には載せない。</para>
/// <para>次の再読込までの間隔は、成功・失敗のどちらでも、前回の再読込が終わってから数える。DB が落ちているあいだも評価のたびに読みに行かないため。</para>
/// </remarks>
/// <param name="deployment">デプロイ既定とデプロイ天井。</param>
/// <param name="reader">全テナントの上書きを読む。</param>
/// <param name="timeProvider">期限の判定に使う時計。</param>
/// <param name="logger">再読込の失敗だけを記録する。</param>
internal sealed class TenantLimitSnapshot(
    TenantLimitDeployment deployment,
    ITenantLimitOverrideReader reader,
    TimeProvider timeProvider,
    ILogger<TenantLimitSnapshot> logger) : ITenantLimitResolver, IHostedService, IDisposable
{
    /// <summary>
    /// 再読込の間隔（10 秒）。上書き表の全行 1 クエリは実行負荷に対して無視でき、申請・更新・反映の人間の手順より十分短い。
    /// これより縮めても運用手順は速くならず、DB の往復だけが増える。
    /// </summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(10);

    /// <summary>1 回の再読込の打ち切り（30 秒）。応答しない DB で再読込が終わらず、次の再読込が永久に起きなくなるのを防ぐ。</summary>
    public static readonly TimeSpan RefreshTimeout = TimeSpan.FromSeconds(30);

    private readonly CancellationTokenSource _stopping = new();

    /// <summary>再読込の開始・停止・破棄を直列化するロック。評価の速い経路（期限内の <see cref="Resolve"/>）では取らない。</summary>
    private readonly Lock _gate = new();

    /// <summary>最後に成功した上書き。キーはテナントとキー文字列。一度も成功していなければ null。</summary>
    private Dictionary<(Guid TenantId, string LimitKey), decimal>? _overrides;

    /// <summary>次に再読込してよい時刻（UTC の ticks）。最初は即時。書くのは <see cref="_gate"/> の中だけ。</summary>
    private long _nextRefreshAtTicks = long.MinValue;

    /// <summary>再読込中なら true。プロセス内で 1 本にまとめるための印。<see cref="_gate"/> の中で読み書きする。</summary>
    private bool _refreshing;

    /// <summary>停止または破棄が始まったら true。以後の再読込は始めない。<see cref="_gate"/> の中で読み書きする。</summary>
    private bool _stopped;

    /// <summary>破棄済みなら true。<see cref="_gate"/> の中で読み書きする。</summary>
    private bool _disposed;

    /// <summary>実行中または最後の再読込。停止時に待つ。<see cref="_gate"/> の中で読み書きする。</summary>
    private Task _refreshTask = Task.CompletedTask;

    /// <inheritdoc />
    public TenantLimitResolution Resolve(Guid tenantId, TenantLimitKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (timeProvider.GetUtcNow().UtcTicks >= Volatile.Read(ref _nextRefreshAtTicks))
            TryStartRefresh();

        var overrides = Volatile.Read(ref _overrides);
        decimal? overrideValue = overrides is not null && overrides.TryGetValue((tenantId, key.Name), out var value)
            ? value
            : null;
        return deployment.Resolve(key, overrideValue);
    }

    /// <summary>初回の読込を裏で始める。起動は待たせない。</summary>
    /// <param name="cancellationToken">起動のキャンセル トークン。使わない。</param>
    /// <returns>完了済みのタスク。</returns>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        TryStartRefresh();
        return Task.CompletedTask;
    }

    /// <summary>以後の再読込を止め、実行中の再読込をキャンセルして、終わるのを待つ。</summary>
    /// <remarks>ホストは <see cref="Dispose"/> を先に呼ぶことがある。そのときはすでにキャンセル済みなので、再読込の終わりだけを待つ。<see cref="Dispose"/> と別のスレッドから同時には呼ばない前提で、Generic Host はこの順を守る。</remarks>
    /// <param name="cancellationToken">停止の猶予が切れたときのキャンセル トークン。</param>
    /// <returns>再読込が終わったら完了するタスク。</returns>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Task running;
        bool cancel;
        lock (_gate)
        {
            cancel = !_stopped;
            _stopped = true;
            running = _refreshTask;
        }

        if (cancel)
            await _stopping.CancelAsync().ConfigureAwait(false);

        await running.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>以後の再読込を止めてから破棄する。<see cref="StopAsync"/> より先に呼ばれても、実行中の再読込はキャンセルされる。</summary>
    public void Dispose()
    {
        bool cancel;
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            cancel = !_stopped;
            _stopped = true;
        }

        if (cancel)
            _stopping.Cancel();

        _stopping.Dispose();
    }

    /// <summary>テスト用: 実行中または最後の再読込のタスク。</summary>
    internal Task RefreshTask
    {
        get
        {
            lock (_gate)
                return _refreshTask;
        }
    }

    /// <summary>
    /// 停止しておらず、再読込が走っておらず、期限が来ていれば、1 本だけ裏で始める。評価のスレッドでは DB に触れない。
    /// </summary>
    /// <remarks>期限はロックの中で見直す。直前に終わった再読込が次の期限を書いたあとに、遅れて来た評価がもう 1 本始めないため。</remarks>
    private void TryStartRefresh()
    {
        lock (_gate)
        {
            if (_stopped || _refreshing || timeProvider.GetUtcNow().UtcTicks < _nextRefreshAtTicks)
                return;

            _refreshing = true;
            // 停止のトークンを渡すと始まらないまま _refreshing が戻らないので、キャンセルは RefreshAsync の中で扱う。
            _refreshTask = Task.Run(RefreshAsync, CancellationToken.None);
        }
    }

    /// <summary>全テナントの上書きを読み、成功したときだけ差し替える。例外は外へ出さない。</summary>
    /// <remarks>停止のあとに起きた例外は、種類を問わず失敗として記録しない。</remarks>
    private async Task RefreshAsync()
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
            timeout.CancelAfter(RefreshTimeout);
            var rows = await reader.ListAsync(timeout.Token).ConfigureAwait(false);
            Volatile.Write(ref _overrides, rows.ToDictionary(row => (row.TenantId, row.LimitKey), row => row.Value));
        }
        catch (Exception) when (_stopping.IsCancellationRequested)
        {
            // 停止中は、キャンセルされた接続がどの例外で返っても失敗として記録しない。打ち切りのキャンセルでは停止の印が立たないので、下で記録される。
        }
        catch (Exception exception)
        {
            logger.RefreshFailed(exception);
        }
        finally
        {
            lock (_gate)
            {
                Volatile.Write(ref _nextRefreshAtTicks, (timeProvider.GetUtcNow() + RefreshInterval).UtcTicks);
                _refreshing = false;
            }
        }
    }
}
