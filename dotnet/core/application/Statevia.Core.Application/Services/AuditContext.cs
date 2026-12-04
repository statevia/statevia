using Statevia.Core.Application.Infrastructure;
using System.Text.Json;

namespace Statevia.Core.Application.Services;

/// <summary><see cref="IAuditContext"/> の実装。テナント文脈の Principal と <see cref="ICorrelationIdAccessor"/> から監査の Actor と相関 ID を決める。</summary>
/// <remarks>
/// テナント文脈は Principal の種類を持たないため、Principal があるときは 1 回だけ Principal を引いて種類を決める。
/// Principal が見つからないときは例外にし、Actor の分からない監査記録を残さない（業務の変更ごと失敗させる）。
/// </remarks>
/// <param name="tenantContext">今の要求のテナント文脈。</param>
/// <param name="principals">Principal の種類を引くポート。</param>
/// <param name="correlationIdAccessor">相関 ID（HTTP の TraceId）。HTTP の外では空文字を返す。</param>
internal sealed class AuditContext(
    ITenantContextAccessor tenantContext,
    IPrincipalDataAccess principals,
    ICorrelationIdAccessor correlationIdAccessor) : IAuditContext
{
    /// <inheritdoc />
    public async Task<AuditActor> ResolveActorAsync(CancellationToken cancellationToken)
    {
        if (tenantContext.PrincipalId is not { } principalId)
            return AuditActor.System;

        var principal = await principals.FindPrincipalAsync(principalId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The principal in the tenant context was not found.");

        return principal.PrincipalType switch
        {
            PrincipalType.User => AuditActor.ForUser(principalId),
            PrincipalType.ServiceAccount => AuditActor.ForServiceAccount(principalId),
            PrincipalType.System => AuditActor.System,
            _ => throw new InvalidOperationException($"Unsupported principal type: {principal.PrincipalType}.")
        };
    }

    /// <inheritdoc />
    public string? GetCorrelationId()
    {
        var correlationId = correlationIdAccessor.GetCorrelationId();
        return string.IsNullOrEmpty(correlationId) ? null : correlationId;
    }

    /// <inheritdoc />
    public async Task<AuditOrigin> ResolveOriginAsync(CancellationToken cancellationToken) =>
        new(await ResolveActorAsync(cancellationToken).ConfigureAwait(false), GetCorrelationId());

    /// <inheritdoc />
    public async Task<AuditOrigin> ResolveOriginAsync(
        CommandRequestContext requestContext,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requestContext);
        return requestContext.AuditOrigin
            ?? await ResolveOriginAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<AuditRecord> CreateRecordAsync(AuditEntry entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var tenantId = tenantContext.GetRequiredTenantId();
        var actor = await ResolveActorAsync(cancellationToken).ConfigureAwait(false);
        return new AuditRecord(
            tenantId,
            actor,
            GetCorrelationId(),
            entry.Operation,
            entry.TargetKind,
            entry.TargetId,
            entry.ProjectId,
            entry.Payload is null ? null : JsonSerializer.Serialize(entry.Payload, JsonSerializerProfiles.CamelCase));
    }
}
