using Statevia.Core.Application.Contracts.Services;

namespace Statevia.Core.Application.Contracts.Auditing;

/// <summary>今の要求から、監査に残す Actor と相関 ID を取る。</summary>
/// <remarks>
/// Actor はテナント文脈の Principal から決め、Principal が無ければ system にする。相関 ID は HTTP の TraceId で、
/// クライアントが渡すヘッダーを優先して決まる値なので、記録をまとめる目印に使い、本人確認には使わない。
/// Worker など HTTP の外では相関 ID は <see langword="null"/>。
/// </remarks>
public interface IAuditContext
{
    /// <summary>今の要求の Actor を返す。</summary>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>Principal があればその種類に応じたユーザーか ServiceAccount の Actor。無ければ system。</returns>
    /// <exception cref="InvalidOperationException">テナント文脈の Principal が見つからないとき。</exception>
    Task<AuditActor> ResolveActorAsync(CancellationToken cancellationToken);

    /// <summary>今の要求の相関 ID を返す。</summary>
    /// <returns>HTTP の TraceId。HTTP の外では <see langword="null"/>。</returns>
    string? GetCorrelationId();

    /// <summary>今の要求の Actor と相関 ID を組にして返す。</summary>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>Actor と相関 ID。</returns>
    /// <exception cref="InvalidOperationException">テナント文脈の Principal が見つからないとき。</exception>
    Task<AuditOrigin> ResolveOriginAsync(CancellationToken cancellationToken);

    /// <summary>
    /// 実行の Command の Actor と相関 ID を返す。要求の文脈に <see cref="CommandRequestContext.AuditOrigin"/> があればそれを使い、
    /// 無ければ今の要求から決める。
    /// </summary>
    /// <param name="requestContext">実行の Command の要求の文脈。</param>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>Actor と相関 ID。</returns>
    /// <exception cref="InvalidOperationException">テナント文脈の Principal が見つからないとき。</exception>
    Task<AuditOrigin> ResolveOriginAsync(CommandRequestContext requestContext, CancellationToken cancellationToken);

    /// <summary>今の要求のテナント・Actor・相関 ID を付けて、管理操作の監査記録を組み立てる。</summary>
    /// <param name="entry">操作・対象・ペイロード。ペイロードは camelCase の JSON にする。</param>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>書く前の監査記録。保存は呼び出し元が業務の変更と同じトランザクションで行う。</returns>
    /// <exception cref="InvalidOperationException">テナント文脈が無いとき、または Principal が見つからないとき。</exception>
    Task<AuditRecord> CreateRecordAsync(AuditEntry entry, CancellationToken cancellationToken);
}
