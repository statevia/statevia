using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Statevia.Core.Application.Contracts.Limits;

namespace Statevia.Runtime.Services;

/// <summary>
/// テナント上限の上書きのプロセス内スナップショット。<see cref="ITenantLimitResolver"/> の実装で、API・Worker・Scheduler に 1 つずつ置く。
/// </summary>
/// <remarks>
/// <para>評価は DB を待たず、今のスナップショットを返すだけで、再読込のきっかけにもならない。</para>
/// <para>起動時に裏のループを始め、全テナントの上書き行を 1 クエリで読み直すことを <see cref="RefreshInterval"/> ごとに繰り返す。評価の有無に関わらず読み直すので、上書きを書いてから <see cref="RefreshInterval"/> と再読込 2 回分の時間（通常は 1 秒未満）が過ぎれば、DB が応答している限り、そのプロセスのすべての評価が新しい上書きを返す（2026-12-07 決定。評価のときだけ期限を見る作りでは、上書き後の最初の評価が必ず古い値になったため）。</para>
/// <para>再読込は成功したときだけ原子的に差し替える。失敗したときは直前に成功したスナップショットを使い続ける。一度も成功していないあいだは上書き無しとしてデプロイ既定を返す。起動直後に DB がまだ応答せず初回の読込が失敗すると、次の読み直しまでの最大 <see cref="RefreshInterval"/> のあいだ、上書きのあるテナントもデプロイ既定で評価される。どちらでも天井は超えず、無制限にはしない。</para>
/// <para>次の再読込までの間隔は、成功・失敗のどちらでも、前回の再読込が終わってから数える。DB が落ちているあいだも読みに行く頻度を増やさないため。DB が応答しないと、1 回の再読込が打ち切り（<see cref="RefreshTimeout"/>）まで延び、そのあいだに下げた上限は直前の値のまま残る（天井は超えない）。Worker の heartbeat には載せない。</para>
/// <para>ループは <see cref="BackgroundService"/> が起動時に始め、停止で実行中の再読込をキャンセルして終わる。</para>
/// </remarks>
/// <param name="deployment">デプロイ既定とデプロイ天井。</param>
/// <param name="reader">全テナントの上書きを読む。</param>
/// <param name="timeProvider">再読込の間隔の待ちに使う時計。</param>
/// <param name="logger">再読込の失敗だけを記録する。</param>
internal sealed class TenantLimitSnapshot(
    TenantLimitDeployment deployment,
    ITenantLimitOverrideReader reader,
    TimeProvider timeProvider,
    ILogger<TenantLimitSnapshot> logger) : BackgroundService, ITenantLimitResolver
{
    /// <summary>
    /// 再読込の間隔（30 秒）。上書き行は数十件ほどで、30 秒ごとの 1 クエリはプロセスが 3 つあっても DB の負荷として無視できる。
    /// 上書きの変更は運用者が CLI で手で行うので、反映の保証が 30 秒あまりなら運用手順に差は出ない。
    /// </summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 1 回の再読込の打ち切り（30 秒）。応答しない DB で再読込が終わらず、ループが止まったままになるのを防ぐ。
    /// 正常なら 1 秒未満で終わる全行 1 クエリなので、間隔と同じ長さを待てば DB の一時的な遅れでは打ち切らない。打ち切ったときは失敗として記録し、次の間隔で読み直す。
    /// </summary>
    public static readonly TimeSpan RefreshTimeout = TimeSpan.FromSeconds(30);

    /// <summary>テスト用の完了の印を差し替えるロック。評価（<see cref="Resolve"/>）では取らない。</summary>
    private readonly Lock _gate = new();

    /// <summary>最後に成功した上書き。キーはテナントとキー文字列。一度も成功していなければ null。</summary>
    private Dictionary<(Guid TenantId, string LimitKey), decimal>? _overrides;

    /// <summary>次の再読込（成功・失敗を問わない）が終わり、その次の待ちが始まったら完了するタスク。テスト用。<see cref="_gate"/> の中で読み書きする。</summary>
    private TaskCompletionSource _nextRefresh = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <inheritdoc />
    public TenantLimitResolution Resolve(Guid tenantId, TenantLimitKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var overrides = Volatile.Read(ref _overrides);
        decimal? overrideValue = overrides is not null && overrides.TryGetValue((tenantId, key.Name), out var value)
            ? value
            : null;
        return deployment.Resolve(key, overrideValue);
    }

    /// <summary>
    /// テスト用: 次の再読込が終わり、その次の待ちが始まったら完了するタスク。時計を進める前に取っておく。
    /// </summary>
    internal Task NextRefreshCompleted
    {
        get
        {
            lock (_gate)
                return _nextRefresh.Task;
        }
    }

    /// <summary>停止まで、再読込と <see cref="RefreshInterval"/> の待ちを繰り返す。初回の読込も裏で行い、起動は待たせない。例外は外へ出さない。</summary>
    /// <param name="stoppingToken">停止のトークン。</param>
    /// <returns>停止で終わるタスク。</returns>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // 初回の読込の同期部分（スコープと DbContext の生成）で、ホストの起動を待たせないため。
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            await RefreshAsync(stoppingToken).ConfigureAwait(false);

            // 待ちのタイマーを作ってから完了を知らせる。テストが完了を見てから時計を進めたとき、その進みを待ちが取りこぼさないため。
            var delay = Task.Delay(RefreshInterval, timeProvider, stoppingToken);
            SignalRefreshCompleted();
            try
            {
                await delay.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    /// <summary>全テナントの上書きを読み、成功したときだけ差し替える。例外は外へ出さない。</summary>
    /// <remarks>停止のあとに起きた例外は、種類を問わず失敗として記録しない。</remarks>
    /// <param name="stoppingToken">停止のトークン。</param>
    private async Task RefreshAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            timeout.CancelAfter(RefreshTimeout);
            var rows = await reader.ListAsync(timeout.Token).ConfigureAwait(false);
            Volatile.Write(ref _overrides, rows.ToDictionary(row => (row.TenantId, row.LimitKey), row => row.Value));
        }
        catch (Exception) when (stoppingToken.IsCancellationRequested)
        {
            // 停止中は、キャンセルされた接続がどの例外で返っても失敗として記録しない。打ち切りのキャンセルでは停止の印が立たないので、下で記録される。
        }
        catch (Exception exception)
        {
            logger.RefreshFailed(exception);
        }
    }

    /// <summary>テスト用の完了の印を立て、次の再読込のための印に差し替える。</summary>
    private void SignalRefreshCompleted()
    {
        TaskCompletionSource completed;
        lock (_gate)
        {
            completed = _nextRefresh;
            _nextRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        completed.SetResult();
    }
}
