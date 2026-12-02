using Statevia.Core.Application.Contracts.Auditing;

namespace Statevia.Service.Api.Tests.Infrastructure;

/// <summary>監査記録を受け取る API に渡す、テスト用の監査記録。</summary>
internal static class TestAuditRecords
{
    /// <summary>指定テナントの system の監査記録を作る。</summary>
    /// <param name="tenantId">監査記録のテナント。</param>
    /// <param name="operation">操作名。</param>
    /// <returns>監査記録。</returns>
    public static AuditRecord Create(Guid tenantId, string operation = "test.operation") =>
        new(tenantId, AuditActor.System, CorrelationId: null, operation, "test", TargetId: null, ProjectId: null, PayloadJson: null);
}
