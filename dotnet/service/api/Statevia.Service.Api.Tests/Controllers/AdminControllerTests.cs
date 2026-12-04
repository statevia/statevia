using Microsoft.AspNetCore.Mvc;
using Statevia.Service.Api.Contracts;
using Statevia.Service.Api.Contracts.Admin;
using Statevia.Service.Api.Controllers;
using Statevia.Service.Api.Services;
using Statevia.Service.Api.Tests.Infrastructure;

namespace Statevia.Service.Api.Tests.Controllers;

/// <summary><see cref="AdminController"/> の管理者 API。</summary>
public sealed class AdminControllerTests
{
    /// <summary>ユーザー一覧はサービス結果を返す。</summary>
    [Fact]
    public async Task ListUsers_DelegatesToService_ReturnsOk()
    {
        // Arrange
        var expected = new List<AdminUserListItemDto>
        {
            new()
            {
                UserId = Guid.NewGuid(),
                PrincipalId = Guid.NewGuid(),
                Username = "admin",
                Email = "admin@example.com",
                DisplayName = "Admin",
                IsTenantAdmin = true,
                IsActive = true
            }
        };
        var accessor = new SettableTenantContextAccessor();
        accessor.Set(TestTenantIds.DefaultContext with { PrincipalId = expected[0].PrincipalId });
        var controller = new AdminController(
            new FakeAdminService { Users = expected },
            new FakeNotificationSmtpService(),
            new FakeActionBindingService(),
            new FakeAuditRecordService(),
            accessor);

        // Act
        var result = await controller.ListUsers(CancellationToken.None);

        // Assert
        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var payload = Assert.IsAssignableFrom<IReadOnlyList<AdminUserListItemDto>>(ok.Value);
        Assert.Single(payload);
    }

    /// <summary>テナント文脈が未解決（認証が無い）なら、サービスを呼ばずに 401 の UNAUTHORIZED を投げる。</summary>
    [Fact]
    public async Task DeleteActionBinding_UnresolvedTenantContext_ThrowsUnauthorized()
    {
        // Arrange
        var controller = new AdminController(
            new FakeAdminService(),
            new FakeNotificationSmtpService(),
            new FakeActionBindingService(),
            new FakeAuditRecordService(),
            new SettableTenantContextAccessor());

        // Act
        var exception = await Assert.ThrowsAsync<UnauthorizedException>(
            () => controller.DeleteActionBinding("order-db", CancellationToken.None));

        // Assert
        Assert.Equal(ApiErrorCodes.Unauthorized, exception.Code);
    }

    /// <summary>監査記録の一覧は、検証済みのクエリを絞り込み条件とページに写してサービスへ渡し、結果を 200 で返す。</summary>
    [Fact]
    public async Task ListAuditRecords_DelegatesFilterAndPage_ReturnsOk()
    {
        // Arrange
        var principalId = Guid.NewGuid();
        var accessor = new SettableTenantContextAccessor();
        accessor.Set(TestTenantIds.DefaultContext with { PrincipalId = principalId });
        var auditRecords = new FakeAuditRecordService
        {
            Result = new PagedResult<AuditRecordResponse> { Items = [new AuditRecordResponse { Operation = "api_key.issued" }], TotalCount = 1, Limit = 10 },
        };
        var controller = new AdminController(
            new FakeAdminService(),
            new FakeNotificationSmtpService(),
            new FakeActionBindingService(),
            auditRecords,
            accessor);
        var query = new AuditRecordListQuery { Limit = 10, Offset = 20, Operation = ["api_key.issued"], ActorId = " actor " };

        // Act
        var result = await controller.ListAuditRecords(query, CancellationToken.None);

        // Assert
        var ok = Assert.IsType<OkObjectResult>(result.Result);
        Assert.Same(auditRecords.Result, ok.Value);
        Assert.Equal(principalId, auditRecords.CallerPrincipalId);
        Assert.Equal(["api_key.issued"], auditRecords.Filter!.Operations);
        Assert.Equal("actor", auditRecords.Filter.ActorId);
        Assert.Equal(new PageQuery(20, 10), auditRecords.Page);
    }

    private sealed class FakeAuditRecordService : ITenantAuditRecordService
    {
        public PagedResult<AuditRecordResponse> Result { get; init; } = new();

        public Guid? CallerPrincipalId { get; private set; }

        public AuditRecordListFilter? Filter { get; private set; }

        public PageQuery? Page { get; private set; }

        public Task<PagedResult<AuditRecordResponse>> ListAsync(
            Guid callerPrincipalId,
            AuditRecordListFilter filter,
            PageQuery page,
            CancellationToken cancellationToken)
        {
            CallerPrincipalId = callerPrincipalId;
            Filter = filter;
            Page = page;
            return Task.FromResult(Result);
        }
    }

    private sealed class FakeAdminService : ITenantAdministrationService
    {
        public IReadOnlyList<AdminUserListItemDto>? Users { get; init; }

        public Task<IReadOnlyList<PermissionDefinitionDto>> ListPermissionsAsync(
            Guid callerPrincipalId,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<PermissionDefinitionDto>>(Array.Empty<PermissionDefinitionDto>());

        public Task<IReadOnlyList<AdminUserListItemDto>> ListUsersAsync(
            Guid callerPrincipalId,
            CancellationToken cancellationToken) =>
            Task.FromResult(Users ?? Array.Empty<AdminUserListItemDto>());

        public Task<AdminUserListItemDto> CreateUserAsync(
            Guid callerPrincipalId,
            CreateAdminUserRequest request,
            CancellationToken cancellationToken) =>
            throw new NotImplementedException();

        public Task<AdminUserListItemDto> UpdateUserAsync(
            Guid callerPrincipalId,
            Guid userId,
            UpdateAdminUserRequest request,
            CancellationToken cancellationToken) =>
            throw new NotImplementedException();

        public Task UpdateUserPasswordAsync(
            Guid callerPrincipalId,
            Guid userId,
            UpdateAdminUserPasswordRequest request,
            CancellationToken cancellationToken) =>
            throw new NotImplementedException();

        public Task<IReadOnlyList<AdminGroupListItemDto>> ListGroupsAsync(
            Guid callerPrincipalId,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AdminGroupListItemDto>>(Array.Empty<AdminGroupListItemDto>());

        public Task<AdminGroupDetailDto> CreateGroupAsync(
            Guid callerPrincipalId,
            CreateAdminGroupRequest request,
            CancellationToken cancellationToken) =>
            throw new NotImplementedException();

        public Task<AdminGroupDetailDto> GetGroupAsync(
            Guid callerPrincipalId,
            Guid groupId,
            CancellationToken cancellationToken) =>
            throw new NotImplementedException();

        public Task<AdminGroupDetailDto> SetGroupMembersAsync(
            Guid callerPrincipalId,
            Guid groupId,
            SetAdminGroupMembersRequest request,
            CancellationToken cancellationToken) =>
            throw new NotImplementedException();

        public Task<AdminGroupDetailDto> SetGroupPermissionsAsync(
            Guid callerPrincipalId,
            Guid groupId,
            SetAdminGroupPermissionsRequest request,
            CancellationToken cancellationToken) =>
            throw new NotImplementedException();

        public Task<IReadOnlyList<AdminApiKeyListItemDto>> ListApiKeysAsync(
            Guid callerPrincipalId,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AdminApiKeyListItemDto>>(Array.Empty<AdminApiKeyListItemDto>());

        public Task<CreatedAdminApiKeyDto> CreateApiKeyAsync(
            Guid callerPrincipalId,
            CreateAdminApiKeyRequest request,
            CancellationToken cancellationToken) =>
            throw new NotImplementedException();

        public Task RevokeApiKeyAsync(
            Guid callerPrincipalId,
            Guid apiKeyId,
            CancellationToken cancellationToken) =>
            throw new NotImplementedException();

        public Task<IReadOnlyList<AdminServiceAccountListItemDto>> ListServiceAccountsAsync(
            Guid callerPrincipalId,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AdminServiceAccountListItemDto>>(Array.Empty<AdminServiceAccountListItemDto>());

        public Task<AdminServiceAccountListItemDto> CreateServiceAccountAsync(
            Guid callerPrincipalId,
            CreateAdminServiceAccountRequest request,
            CancellationToken cancellationToken) =>
            throw new NotImplementedException();

        public Task<AdminServiceAccountListItemDto> GetServiceAccountAsync(
            Guid callerPrincipalId,
            Guid serviceAccountId,
            CancellationToken cancellationToken) =>
            throw new NotImplementedException();

        public Task<AdminServiceAccountListItemDto> UpdateServiceAccountAsync(
            Guid callerPrincipalId,
            Guid serviceAccountId,
            UpdateAdminServiceAccountRequest request,
            CancellationToken cancellationToken) =>
            throw new NotImplementedException();

        public Task<PrincipalResourceGrantsDto> GetUserResourceGrantsAsync(
            Guid callerPrincipalId,
            Guid userId,
            CancellationToken cancellationToken) =>
            throw new NotImplementedException();

        public Task<PrincipalResourceGrantsDto> ReplaceUserResourceGrantsAsync(
            Guid callerPrincipalId,
            Guid userId,
            ReplacePrincipalResourceGrantsRequest request,
            CancellationToken cancellationToken) =>
            throw new NotImplementedException();

        public Task<PrincipalResourceGrantsDto> GetServiceAccountResourceGrantsAsync(
            Guid callerPrincipalId,
            Guid serviceAccountId,
            CancellationToken cancellationToken) =>
            throw new NotImplementedException();

        public Task<PrincipalResourceGrantsDto> ReplaceServiceAccountResourceGrantsAsync(
            Guid callerPrincipalId,
            Guid serviceAccountId,
            ReplacePrincipalResourceGrantsRequest request,
            CancellationToken cancellationToken) =>
            throw new NotImplementedException();
    }

    /// <summary>通知 SMTP はユーザー一覧テストでは呼ばない。</summary>
    private sealed class FakeNotificationSmtpService : ITenantNotificationSmtpService
    {
        /// <inheritdoc />
        public Task<TenantNotificationSmtpDto> GetAsync(
            Guid callerPrincipalId,
            CancellationToken cancellationToken) =>
            throw new NotImplementedException();

        /// <inheritdoc />
        public Task<TenantNotificationSmtpDto> ReplaceAsync(
            Guid callerPrincipalId,
            PutTenantNotificationSmtpRequest request,
            CancellationToken cancellationToken) =>
            throw new NotImplementedException();

        /// <inheritdoc />
        public Task DeleteAsync(Guid callerPrincipalId, CancellationToken cancellationToken) =>
            throw new NotImplementedException();
    }

    /// <summary>Action バインディングはユーザー一覧テストでは呼ばない。</summary>
    private sealed class FakeActionBindingService : ITenantActionBindingService
    {
        /// <inheritdoc />
        public Task<IReadOnlyList<TenantActionBindingDto>> ListAsync(
            Guid callerPrincipalId,
            CancellationToken cancellationToken) =>
            throw new NotImplementedException();

        /// <inheritdoc />
        public Task<TenantActionBindingDto> CreateAsync(
            Guid callerPrincipalId,
            CreateTenantActionBindingRequest request,
            CancellationToken cancellationToken) =>
            throw new NotImplementedException();

        /// <inheritdoc />
        public Task<TenantActionBindingDto> UpdateAsync(
            Guid callerPrincipalId,
            string name,
            UpdateTenantActionBindingRequest request,
            CancellationToken cancellationToken) =>
            throw new NotImplementedException();

        /// <inheritdoc />
        public Task DeleteAsync(Guid callerPrincipalId, string name, CancellationToken cancellationToken) =>
            throw new NotImplementedException();
    }
}
