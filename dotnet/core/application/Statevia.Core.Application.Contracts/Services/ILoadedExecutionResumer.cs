namespace Statevia.Core.Application.Contracts.Services;

/// <summary>この Worker が Engine に載せて動かしている実行の待機を、載せ直さずに再開する。</summary>
/// <remarks>
/// <para>並列分岐では、片方の枝が待機に着いた後も、もう片方の枝の Action が動いていることがある。再開できるのは、実行を所有している Worker だけなので、
/// その Action の終わりを待たずに再開するために使う。載っていない実行の再開は <see cref="IExecutionService.ResumeNodeAsync"/> が行う。</para>
/// <para>分岐の子の終わりの通知（<c>child.completed</c>）と復旧の再開は、所有のセッションを開き直して処理するので、ここでは扱わない。</para>
/// </remarks>
public interface ILoadedExecutionResumer
{
    /// <summary>Engine に載っていて、待機を持つ実行だけを選ぶ。</summary>
    /// <param name="executionIds">この Worker が動かしている実行。</param>
    /// <returns>待機を持つ実行の ID。</returns>
    IReadOnlyList<Guid> FindWithActiveWait(IReadOnlyCollection<Guid> executionIds);

    /// <summary>載っている実行の待機を再開し、待機を閉じたステップが保存されるまで待つ。</summary>
    /// <remarks>
    /// 保存の前に work item を終えると、その間に Worker が止まったときに再開が失われる。そのため、保存できたときと、することが残っていないときだけ <see langword="true"/> を返す。
    /// 呼び出し側は、実行のテナントの文脈を設定してから呼ぶ。
    /// </remarks>
    /// <param name="executionId">再開する実行。</param>
    /// <param name="nodeId">待機のノード ID。</param>
    /// <param name="eventName">再開のイベント名。</param>
    /// <param name="requestContext">Worker の要求の文脈。再開の work item の ID が要る。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>work item を終えてよければ <see langword="true"/>。実行が降りたか、保存できなかったので、取り直す必要があれば <see langword="false"/>。</returns>
    /// <exception cref="NotFoundException">実行が無いとき。</exception>
    /// <exception cref="ExecutionOwnershipLostException">この Worker が所有を持っていないとき。</exception>
    Task<bool> TryResumeAsync(
        Guid executionId,
        string nodeId,
        string eventName,
        CommandRequestContext requestContext,
        CancellationToken ct);
}
