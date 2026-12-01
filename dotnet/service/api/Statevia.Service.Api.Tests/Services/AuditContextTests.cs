using Statevia.Core.Application.Contracts.Auditing;
using Statevia.Core.Application.Services;
using Statevia.Service.Api.Tests.Infrastructure;

namespace Statevia.Service.Api.Tests.Services;

/// <summary><see cref="AuditContext"/> がテナント文脈と相関 ID から監査の Actor と相関 ID を決めること。</summary>
public sealed class AuditContextTests
{
    private static readonly Guid PrincipalId = Guid.Parse("33333333-3333-3333-3333-333333333333");

    private static AuditContext CreateContext(
        Guid? principalId,
        IPrincipalDataAccess principals,
        string correlationId = "trace-1")
    {
        var tenantContext = new SettableTenantContextAccessor();
        tenantContext.Set(TestTenantIds.DefaultContext with { PrincipalId = principalId });
        return new AuditContext(tenantContext, principals, new FixedCorrelationIdAccessor(correlationId));
    }

    /// <summary>ユーザーの Principal なら、ユーザーの Actor と Principal ID を返す。</summary>
    [Fact]
    public async Task ResolveActorAsync_ReturnsUser_WhenPrincipalIsUser()
    {
        // Arrange
        var context = CreateContext(PrincipalId, new TypedPrincipalDataAccess(PrincipalType.User));

        // Act
        var actor = await context.ResolveActorAsync(CancellationToken.None);

        // Assert
        Assert.Equal(new AuditActor(AuditActorKinds.User, PrincipalId.ToString("D")), actor);
    }

    /// <summary>ServiceAccount の Principal なら、ServiceAccount の Actor と Principal ID を返す。</summary>
    [Fact]
    public async Task ResolveActorAsync_ReturnsServiceAccount_WhenPrincipalIsServiceAccount()
    {
        // Arrange
        var context = CreateContext(PrincipalId, new TypedPrincipalDataAccess(PrincipalType.ServiceAccount));

        // Act
        var actor = await context.ResolveActorAsync(CancellationToken.None);

        // Assert
        Assert.Equal(new AuditActor(AuditActorKinds.ServiceAccount, PrincipalId.ToString("D")), actor);
    }

    /// <summary>テナント文脈に Principal が無ければ、Principal を引かずに system を返す。</summary>
    [Fact]
    public async Task ResolveActorAsync_ReturnsSystem_WhenNoPrincipal()
    {
        // Arrange
        var context = CreateContext(principalId: null, new MissingPrincipalDataAccess());

        // Act
        var actor = await context.ResolveActorAsync(CancellationToken.None);

        // Assert
        Assert.Equal(AuditActor.System, actor);
    }

    /// <summary>テナント文脈の Principal が見つからなければ例外にし、Actor の分からない記録を残させない。</summary>
    [Fact]
    public async Task ResolveActorAsync_Throws_WhenPrincipalNotFound()
    {
        // Arrange
        var context = CreateContext(PrincipalId, new MissingPrincipalDataAccess());

        // Act
        var act = () => context.ResolveActorAsync(CancellationToken.None);

        // Assert
        await Assert.ThrowsAsync<InvalidOperationException>(act);
    }

    /// <summary>HTTP の TraceId があれば、それを相関 ID として返す。</summary>
    [Fact]
    public void GetCorrelationId_ReturnsTraceId_WhenPresent()
    {
        // Arrange
        var context = CreateContext(principalId: null, new MissingPrincipalDataAccess(), correlationId: "trace-abc");

        // Act
        var correlationId = context.GetCorrelationId();

        // Assert
        Assert.Equal("trace-abc", correlationId);
    }

    /// <summary>HTTP の外（相関 ID が空文字）では null を返す。</summary>
    [Fact]
    public void GetCorrelationId_ReturnsNull_WhenOutsideHttp()
    {
        // Arrange
        var context = CreateContext(principalId: null, new MissingPrincipalDataAccess(), correlationId: "");

        // Act
        var correlationId = context.GetCorrelationId();

        // Assert
        Assert.Null(correlationId);
    }

    private sealed class FixedCorrelationIdAccessor(string correlationId) : ICorrelationIdAccessor
    {
        public string GetCorrelationId() => correlationId;
    }

    /// <summary>どの Principal ID にも、指定の種類の有効な Principal を返す。</summary>
    private sealed class TypedPrincipalDataAccess(PrincipalType principalType) : IPrincipalDataAccess
    {
        public Task<PrincipalInfo?> FindPrincipalAsync(Guid principalId, CancellationToken cancellationToken) =>
            Task.FromResult<PrincipalInfo?>(
                new PrincipalInfo(principalId, TestTenantIds.DefaultTenantId, principalType, true, null, null));

        public Task<TenantInfo?> FindTenantAsync(Guid tenantId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> IsTenantAdminAsync(Guid principalId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<string>> ExpandPrincipalPermissionKeysAsync(
            Guid principalId,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<GroupSnapshot>> GetGroupSnapshotsForPrincipalAsync(
            Guid principalId,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
