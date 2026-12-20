using Statevia.Core.Application.Infrastructure;
using System.Text.Json;

namespace Statevia.Service.Api.Services;

/// <summary>
/// GET …/stream 用の SSE。グラフの更新時刻か、終端・追いつきの状態が変わったときだけグラフ JSON を読み、<c>GraphUpdated</c> を 1 件書く。
/// </summary>
/// <remarks>
/// <para>接続を閉じるのは、次のとき。実行が終端で、グラフが実行の記録に追いついた（最後のグラフを送ってから閉じる）。
/// 終端を見てから <see cref="TerminalGraceMilliseconds"/> たっても追いつかない。実行かグラフの行が無い。Service API が停止する。</para>
/// <para>終端になったことと追いついたことは、グラフの内容が変わらなくても知らせる。受け手は <c>GraphUpdated</c> を合図に実行を読み直すため。</para>
/// </remarks>
/// <param name="executions">実行サービス。</param>
/// <param name="displayIds">表示 ID 解決。</param>
/// <param name="timeProvider">ポーリングの待ちと、終端からの経過の計測に使う時計。</param>
public sealed class ExecutionStreamService(
    IExecutionService executions,
    IDisplayIdService displayIds,
    TimeProvider timeProvider)
{
    /// <summary>
    /// 投影グラフ取得のポーリング間隔（ミリ秒）。
    /// </summary>
    internal const int GraphPollingIntervalMilliseconds = 2000;

    /// <summary>
    /// この接続で終端を見てから、グラフが追いつかなくても閉じるまでの時間（ミリ秒）。
    /// </summary>
    /// <remarks>投影が直らないときに、接続を持ち続けないため。遅れた投影はふつう 1 分以内に追いつくので、その 2 倍にした。</remarks>
    internal const int TerminalGraceMilliseconds = 120_000;

    /// <summary>
    /// Server-Sent Events としてグラフ JSON の変化を書き込む。
    /// </summary>
    /// <param name="response">HTTP レスポンス。</param>
    /// <param name="idOrUuid">ワークフロー表示 ID または UUID。</param>
    /// <param name="ct">キャンセルトークン。</param>
    /// <returns>書き込みが終わると完了するタスク。</returns>
    public async Task WriteStreamAsync(HttpResponse response, string idOrUuid, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(response);

        if (ct.IsCancellationRequested)
            return;

        var uuid = await displayIds.ResolveAsync("execution", idOrUuid, ct).ConfigureAwait(false);
        if (uuid is null)
        {
            response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        // 接続開始時に tenant + execution の存在を一度だけ確認する。
        await executions.EnsureExecutionExistsAsync(uuid.Value, ct).ConfigureAwait(false);

        var displayId = await displayIds.GetDisplayIdAsync(DisplayIdResourceTypes.Execution, idOrUuid, ct).ConfigureAwait(false) ?? idOrUuid;

        response.Headers.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-cache, no-transform";
        response.Headers.Connection = "keep-alive";
        response.Headers["X-Accel-Buffering"] = "no";

        await PollUntilClosedAsync(response, uuid.Value, displayId, ct).ConfigureAwait(false);
    }

    /// <summary>1 周で観測した状態。前に送ったときと同じなら送らない。</summary>
    /// <param name="GraphUpdatedAt">グラフの内容が最後に変わった時刻。</param>
    /// <param name="IsTerminal">実行が終端か。</param>
    /// <param name="IsFinal">終端で、グラフが実行の記録に追いついているか。これより後にグラフは変わらない。</param>
    private readonly record struct StreamState(DateTime GraphUpdatedAt, bool IsTerminal, bool IsFinal);

    /// <summary>1 周の読み取り結果。</summary>
    /// <param name="State">観測した状態。</param>
    /// <param name="GraphJson">送るグラフ。前に送ったときから変わっていなければ <see langword="null"/>。</param>
    private sealed record StreamRead(StreamState State, string? GraphJson);

    /// <summary>閉じる条件を満たすまで、ポーリング間隔ごとに読み、変わっていれば送る。</summary>
    private async Task PollUntilClosedAsync(HttpResponse response, Guid executionId, string displayId, CancellationToken ct)
    {
        StreamState? lastSent = null;
        long? terminalSince = null;

        do
        {
            StreamRead? read;
            try
            {
                read = await ReadAsync(executionId, lastSent, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (IsStreamCancellation(response, ct))
            {
                return;
            }
#pragma warning disable CA1031 // SSE ポーリング: 読み取りの失敗では接続を切らない。送信済みの状態も変えず、次の周で読み直す
            catch (Exception)
            {
                continue;
            }
#pragma warning restore CA1031

            if (read is null)
                return;

            if (read.GraphJson is not null)
            {
                if (!await WriteGraphUpdatedAsync(response, read.GraphJson, displayId, JsonSerializerProfiles.CamelCase, ct).ConfigureAwait(false))
                    return;
                lastSent = read.State;
            }

            if (ShouldClose(read.State, ref terminalSince))
                return;
        }
        while (await DelayNextPollAsync(response, ct).ConfigureAwait(false));
    }

    /// <summary>最後のグラフまで送ったか、終端を見てから待つ時間を過ぎたか。</summary>
    /// <param name="state">この周で観測した状態。</param>
    /// <param name="terminalSince">この接続で最初に終端を見た時点。初めて見たときにここで控える。</param>
    private bool ShouldClose(StreamState state, ref long? terminalSince)
    {
        if (state.IsFinal)
            return true;
        if (!state.IsTerminal)
            return false;

        terminalSince ??= timeProvider.GetTimestamp();
        return timeProvider.GetElapsedTime(terminalSince.Value).TotalMilliseconds >= TerminalGraceMilliseconds;
    }

    /// <summary>投影の進みを読み、前に送ったときから変わっていればグラフも読む。</summary>
    /// <remarks>進みを先に読む。追いついたと分かった後に読むグラフは、最終のグラフになるため。</remarks>
    /// <returns>読み取り結果。実行かグラフの行が無ければ <see langword="null"/>。</returns>
    private async Task<StreamRead?> ReadAsync(Guid executionId, StreamState? lastSent, CancellationToken ct)
    {
        var progress = await executions.TryGetGraphProgressByExecutionIdAsync(executionId, ct).ConfigureAwait(false);
        if (progress is null)
            return null;

        var isTerminal = ExecutionProjectionStatuses.IsTerminal(progress.Status);
        var state = new StreamState(progress.GraphUpdatedAt, isTerminal, isTerminal && progress.IsUpToDate);
        if (state == lastSent)
            return new StreamRead(state, GraphJson: null);

        var graphJson = await executions.TryGetSnapshotGraphJsonByExecutionIdAsync(executionId, ct).ConfigureAwait(false);
        return graphJson is null ? null : new StreamRead(state, graphJson);
    }

    private static bool IsStreamCancellation(HttpResponse response, CancellationToken ct) =>
        ct.IsCancellationRequested || response.HttpContext.RequestAborted.IsCancellationRequested;

    private async Task<bool> DelayNextPollAsync(HttpResponse response, CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(GraphPollingIntervalMilliseconds), timeProvider, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (IsStreamCancellation(response, ct))
        {
            return false;
        }
    }

    private static async Task<bool> TryWriteAsync(HttpResponse response, string payload, CancellationToken ct)
    {
        try
        {
            await response.WriteAsync($"data: {payload}\n\n", ct).ConfigureAwait(false);
            await response.Body.FlushAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (IsStreamCancellation(response, ct))
        {
            return false;
        }
        catch (IOException) when (response.HttpContext.RequestAborted.IsCancellationRequested)
        {
            return false;
        }
    }

    private static async Task<bool> WriteGraphUpdatedAsync(
        HttpResponse response,
        string graphJson,
        string displayId,
        JsonSerializerOptions jsonOpts,
        CancellationToken ct)
    {
        var update = ExecutionViewMapper.ReadGraphUpdate(graphJson);
        var payload = JsonSerializer.Serialize(
            new
            {
                type = "GraphUpdated",
                executionId = displayId,
                patch = new { nodes = update.Nodes }
            },
            jsonOpts);

        return await TryWriteAsync(response, payload, ct).ConfigureAwait(false);
    }
}
