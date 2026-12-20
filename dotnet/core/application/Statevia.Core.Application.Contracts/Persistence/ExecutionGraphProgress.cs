namespace Statevia.Core.Application.Contracts.Persistence;

/// <summary>実行の状態と、投影したグラフの進み。SSE の配信と、単体の取得の <c>graphUpToDate</c> に使う。</summary>
/// <param name="Status">実行の状態（<c>Running</c> など、DB の値）。</param>
/// <param name="GraphUpdatedAt">グラフの内容が最後に変わった時刻（UTC）。</param>
/// <param name="IsUpToDate">
/// グラフが、実行の記録に追いついているか。Checkpoint の行が無いか、持ち主がいなくて、反映済みの連番が保存の連番に届いていれば <see langword="true"/>。
/// 終端の実行では、中身のある Checkpoint が残っている間は、最後のグラフがまだなので <see langword="false"/>。分岐の子孫のグラフも追いついていることを求める。
/// 持ち主（Worker）がいる間は、状態が終端でも最後のグラフをこれから書くことがある（動いている Action を取り消した直後など）ので <see langword="false"/>。
/// 持ち主の Worker が落ちても、lease が切れれば所有の回復が持ち主を外すので、<see langword="false"/> のままにはならない。
/// </param>
public sealed record ExecutionGraphProgress(string Status, DateTime GraphUpdatedAt, bool IsUpToDate);
