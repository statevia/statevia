using Statevia.Core.Application.Contracts.Auditing;

namespace Statevia.Service.Api.Tests.Infrastructure;

/// <summary>決まった Actor と相関 ID を返す <see cref="IAuditContext"/>。要求の文脈に指定があればそちらを返す。</summary>
/// <param name="origin">返す Actor と相関 ID。</param>
internal sealed class FixedAuditContext(AuditOrigin origin) : IAuditContext
{
    /// <summary>HTTP のユーザー操作を模した既定値。</summary>
    public static readonly AuditOrigin DefaultOrigin = new(
        AuditActor.ForUser(Guid.Parse("11111111-1111-4111-8111-111111111111")),
        "trace-unit-test");

    /// <summary>既定値（<see cref="DefaultOrigin"/>）で初期化する。</summary>
    public FixedAuditContext()
        : this(DefaultOrigin)
    {
    }

    public Task<AuditActor> ResolveActorAsync(CancellationToken cancellationToken) =>
        Task.FromResult(origin.Actor);

    public string? GetCorrelationId() => origin.CorrelationId;

    public Task<AuditOrigin> ResolveOriginAsync(CancellationToken cancellationToken) =>
        Task.FromResult(origin);

    public Task<AuditOrigin> ResolveOriginAsync(
        CommandRequestContext requestContext,
        CancellationToken cancellationToken) =>
        Task.FromResult(requestContext.AuditOrigin ?? origin);
}
