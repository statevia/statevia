namespace Statevia.Core.Application.Contracts.Auditing;

/// <summary>監査に残す Actor と相関 ID の組。実行の監査イベント（<c>event_store</c>）と work item が運ぶ。</summary>
/// <remarks>
/// HTTP で受け付けて Worker で処理する経路（Cancel、集合配送の Resume）は、受け付けた時点の値を
/// work item の列に写し、Worker がそこから組み立て直す。Worker が自分で起こす処理は <see cref="System"/>。
/// </remarks>
/// <param name="Actor">操作を起こした Actor。</param>
/// <param name="CorrelationId">相関 ID（HTTP の TraceId）。HTTP の外で起きた処理では <see langword="null"/>。</param>
public sealed record AuditOrigin(AuditActor Actor, string? CorrelationId)
{
    /// <summary>Worker やバックグラウンド処理が自分で起こした操作（system、相関 ID なし）。</summary>
    public static AuditOrigin System { get; } = new(AuditActor.System, null);

    /// <summary>永続化した Actor の種類・ID と相関 ID から組み立てる。</summary>
    /// <param name="actorKind">Actor の種類。<see langword="null"/> なら system とみなす。</param>
    /// <param name="actorId">Actor の ID。</param>
    /// <param name="correlationId">相関 ID。</param>
    /// <returns>組み立てた値。</returns>
    public static AuditOrigin FromPersisted(string? actorKind, string? actorId, string? correlationId) =>
        actorKind is null
            ? System with { CorrelationId = correlationId }
            : new AuditOrigin(new AuditActor(actorKind, actorId), correlationId);
}
