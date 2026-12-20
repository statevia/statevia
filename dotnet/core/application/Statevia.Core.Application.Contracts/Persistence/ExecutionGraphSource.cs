namespace Statevia.Core.Application.Contracts.Persistence;

/// <summary>
/// Engine から作ったグラフが、どの所有のセッションのものかを表す。古いグラフで新しいグラフを上書きしないために使う。
/// </summary>
/// <remarks>
/// Engine からグラフを作る前に控え、書くときに <c>execution_graph_snapshots</c> の世代・連番と比べる。
/// 作ってから書くまでの間に、待機の保存と、その Checkpoint からの投影に追い越されることがあるため。
/// </remarks>
/// <param name="OwnerGeneration">グラフを作った所有の世代。</param>
/// <param name="CheckpointSeq">その所有を獲得した時点の保存の連番。これより新しい保存が反映済みなら、グラフは古い。</param>
public sealed record ExecutionGraphSource(long OwnerGeneration, long CheckpointSeq);
