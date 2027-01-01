using Statevia.Core.Application.Configuration;

namespace Statevia.Runtime.Configuration;

/// <summary>ワーカーのプロセス内並列、Action の並列枠、無進捗 watchdog、試行上限、ドレインの上限時間の起動設定。</summary>
/// <remarks>
/// <para>セクション <c>Statevia:Runtime:Worker</c>。API 内 HostedService と split-runtime の worker で同じキーを読む。</para>
/// <para>範囲外は <c>ValidateOnStart</c> で起動失敗する。既定へ黙って落とさない。</para>
/// <para>既定 <see cref="MaxConcurrency"/> は 1（現行の直列互換）。上限 64 は暴発防止であり容量の推奨ではない。</para>
/// <para>既定 <see cref="ActionParallelism"/> は 4。Engine がプロセス全体で同時に呼ぶ Action の数で、work item の同時処理数（<see cref="MaxConcurrency"/>）とは別の値。</para>
/// <para>既定 <see cref="MaxAttempts"/> は 20。所有獲得失敗はカウントしない。</para>
/// <para>既定 <see cref="MaxConsecutiveRestores"/> は 10。<see cref="MaxAttempts"/> は例外で終わった処理の回数で、プロセスごと落ちた回数はこちらで止める。</para>
/// <para>既定 <see cref="DrainTimeout"/> は 5 分。停止の合図の後、載せている実行を待機か終端まで進めて待つ時間（ドレイン）の上限。0 は待たない。</para>
/// </remarks>
public sealed class WorkerRuntimeOptions
{
    /// <summary>設定セクション名。</summary>
    public const string SectionName = "Statevia:Runtime:Worker";

    /// <summary>ライフサイクル同時処理の下限（現行互換の 1）。</summary>
    public const int MinMaxConcurrency = 1;

    /// <summary>ライフサイクル同時処理の上限。暴発防止であり推奨値ではない。</summary>
    public const int MaxMaxConcurrency = 64;

    /// <summary>Cancel 制御ループ同時処理の下限。</summary>
    public const int MinCancelConcurrency = 1;

    /// <summary>Cancel は短時間のため大きな値は不要。</summary>
    public const int MaxCancelConcurrency = 8;

    /// <summary>Action の並列枠の下限。0 では Action を 1 つも呼べない。</summary>
    public const int MinActionParallelism = 1;

    /// <summary>Action の並列枠の上限。暴発防止であり推奨値ではない。</summary>
    public const int MaxActionParallelism = 64;

    /// <summary>Action の並列枠の既定。設定が無いときの Engine の既定と同じ値にする。</summary>
    public const int DefaultActionParallelism = 4;

    /// <summary>無進捗判定の最短。これより短いと遅い persist を誤検知する。</summary>
    public static readonly TimeSpan MinNoProgressTimeout = TimeSpan.FromSeconds(30);

    /// <summary>無進捗判定の最長。これより長いとスロット占有が続く。</summary>
    public static readonly TimeSpan MaxNoProgressTimeout = TimeSpan.FromHours(24);

    /// <summary>未分類例外の再試行下限。0 は無限 Release になるので拒否する。</summary>
    public const int MinMaxAttempts = 1;

    /// <summary>未分類例外の再試行上限。暴発防止であり推奨値ではない。</summary>
    public const int MaxMaxAttempts = 1000;

    /// <summary>復元の連続回数の上限の下限。0 では止まった実行を 1 度も続けられない。</summary>
    public const int MinMaxConsecutiveRestores = 1;

    /// <summary>復元の連続回数の上限の上限。暴発防止であり推奨値ではない。</summary>
    public const int MaxMaxConsecutiveRestores = 1000;

    /// <summary>ドレインの上限時間の下限。0 は停止の合図と同時に処理を打ち切る（待たない）。</summary>
    public static readonly TimeSpan MinDrainTimeout = TimeSpan.Zero;

    /// <summary>
    /// ドレインの上限時間の上限。Action のタイムアウトのコード絶対天井（1 時間）と同じにする。これより長く待っても、守れる Action が無い。
    /// </summary>
    public static readonly TimeSpan MaxDrainTimeout = TimeSpan.FromHours(1);

    /// <summary>Start / Resume のプロセス内同時処理件数。既定 1。</summary>
    public int MaxConcurrency { get; set; } = MinMaxConcurrency;

    /// <summary>Cancel 制御ループの同時処理件数。既定 1。</summary>
    public int CancelConcurrency { get; set; } = MinCancelConcurrency;

    /// <summary>
    /// Action の並列枠。Engine がプロセス全体で同時に呼ぶ Action の数の上限。既定 4、範囲 1〜64。
    /// </summary>
    /// <remarks>
    /// <para>起動時に 1 回だけ読み、Worker を動かすプロセスの Engine に渡す。Worker を動かさないプロセスでは使わない（範囲の検証は行う）。</para>
    /// <para>実行 1 件あたりの上限ではない。待機（Wait）は枠を使わない。</para>
    /// </remarks>
    public int ActionParallelism { get; set; } = DefaultActionParallelism;

    /// <summary>
    /// 非 Wait Running が無い無進捗がこの時間を超えたら Unload する。既定 10 分。
    /// </summary>
    public TimeSpan NoProgressTimeout { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Start / Resume / Cancel の claim 試行上限。既定 20。所有獲得失敗は対象外。
    /// </summary>
    public int MaxAttempts { get; set; } = 20;

    /// <summary>
    /// 新しく完了したノードが無いまま、同じ実行を復元してよい回数。既定 10、範囲 1〜1000。
    /// </summary>
    /// <remarks>達した実行は、Action を呼ばずに <c>execution.restore_limit_exceeded</c> で Failed にする。呼ぶたびに Worker を落とす Action を止めるため。</remarks>
    public int MaxConsecutiveRestores { get; set; } = ExecutionRestoreOptions.DefaultMaxConsecutiveRestores;

    /// <summary>
    /// ドレインの上限時間。既定 5 分。停止の合図の後、Start と Resume の取得を止め、載せている実行が待機か終端に達するまでこの時間だけ待つ。
    /// 過ぎたら残った実行の work item と所有を手放して終わる。オーケストレーターの停止の猶予はこれより長くする。
    /// </summary>
    public TimeSpan DrainTimeout { get; set; } = TimeSpan.FromMinutes(5);
}
