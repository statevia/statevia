namespace Statevia.Service.Api.Contracts;

/// <summary>
/// <see cref="ApiExceptionFilter"/> 用のログ（<see cref="LoggerMessageAttribute"/>）。
/// </summary>
internal static partial class ApiExceptionFilterLogMessages
{
    /// <summary>契約外の未処理例外を Error で記録する。</summary>
    [LoggerMessage(
        EventId = 10101,
        Level = LogLevel.Error,
        Message = "Unhandled API exception")]
    public static partial void UnhandledApiException(this ILogger logger, Exception exception);

    /// <summary>
    /// テナント内の作成件数がテナント上限（ソフトリミット）に達していて、作成を拒否したことを Warning で記録する。
    /// </summary>
    /// <remarks>
    /// 件数を埋めたテナントと、拒否された操作の主体を運用者が追うための記録。いまの件数は例外が持たないので出さない。
    /// </remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="tenantId">拒否したテナント（<c>tenants.tenant_id</c>）。未解決なら null。</param>
    /// <param name="actorPrincipalId">作成しようとした Principal（<c>principals.principal_id</c>）。未解決なら null。</param>
    /// <param name="limitKey">達した上限のキー（例: <c>tenant.projects</c>）。</param>
    /// <param name="limit">そのテナントの実効値（上限の件数）。</param>
    [LoggerMessage(
        EventId = 10102,
        Level = LogLevel.Warning,
        Message = "Tenant limit reached, creation rejected: TenantId={tenantId} ActorPrincipalId={actorPrincipalId} LimitKey={limitKey} Limit={limit}")]
    public static partial void TenantLimitReached(
        this ILogger logger,
        Guid? tenantId,
        Guid? actorPrincipalId,
        string limitKey,
        int limit);
}
