using Microsoft.EntityFrameworkCore;

using Statevia.Core.Application.Contracts.Auditing;
using Statevia.Core.Application.Contracts.Limits;
using Statevia.Core.Application.Contracts.Scheduling;
using Statevia.Core.Application.Contracts.Services;
using Statevia.Infrastructure.Persistence.Repositories;

namespace Statevia.Infrastructure.Security;

/// <summary>ログイン資格情報の lookup 結果。</summary>
/// <param name="Tenant">テナント行。</param>
/// <param name="User">ユーザー行。</param>
/// <param name="Principal">Principal 行。</param>
internal sealed record LoginCredentialLookup(TenantRow Tenant, UserRow User, PrincipalRow Principal);
/// <summary>API キー lookup 結果。</summary>
/// <param name="Tenant">テナント行。</param>
/// <param name="ApiKey">API キー行。</param>
/// <param name="Principal">Principal 行。</param>
internal sealed record ApiKeyCredentialLookup(TenantRow Tenant, ApiKeyRow ApiKey, PrincipalRow Principal);

/// <summary>execution_id から解決したテナント境界（投影キュー等のバックグラウンド用）。</summary>
/// <param name="TenantId"><c>tenants.tenant_id</c>。</param>
/// <param name="TenantKey"><c>tenants.tenant_key</c>。</param>
/// <param name="Lifecycle">テナントライフサイクル。</param>
internal sealed record ExecutionTenantLookup(Guid TenantId, string TenantKey, TenantLifecycle Lifecycle);

/// <summary>Platform 専用データアクセス。</summary>
internal interface IPlatformDataAccess
{
    /// <summary><paramref name="tenantKey"/> でテナントを検索する（フィルタ無視）。</summary>
    /// <param name="tenantKey">テナントキー（<c>tenants.tenant_key</c>）。</param>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>テナント行。見つからなければ null。</returns>
    Task<TenantRow?> FindTenantByKeyAsync(string tenantKey, CancellationToken cancellationToken);

    /// <summary>テナントを内部 UUID で検索する（フィルタ無視）。</summary>
    /// <param name="tenantId">テナントの内部 ID（<c>tenants.tenant_id</c>）。</param>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>テナント行。見つからなければ null。</returns>
    Task<TenantRow?> FindTenantByIdAsync(Guid tenantId, CancellationToken cancellationToken);

    /// <summary>ライフサイクルが Active のテナントを <c>tenant_key</c> 昇順で返す（フィルタ無視）。</summary>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>Active のテナント行の一覧。無ければ空。</returns>
    Task<IReadOnlyList<TenantRow>> ListActiveTenantsAsync(CancellationToken cancellationToken);

    /// <summary>全テナントのテナント上限の上書きを返す（フィルタ無視）。テナント上限のスナップショットの再読込が使う。</summary>
    /// <remarks>上書き行だけの 1 クエリで、テナントのライフサイクルでは絞らない。カタログに無いキーの行もそのまま返す。</remarks>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>全テナントの上書き。無ければ空。</returns>
    Task<IReadOnlyList<TenantLimitOverride>> ListTenantLimitOverridesAsync(CancellationToken cancellationToken);

    /// <summary>ログイン用の tenant / user / principal を検索する。</summary>
    /// <param name="tenantKey">テナントキー。</param>
    /// <param name="username">テナント内のユーザー名。</param>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>テナント・ユーザー・Principal の行。どれかが見つからなければ null。</returns>
    Task<LoginCredentialLookup?> FindLoginCredentialAsync(
        string tenantKey,
        string username,
        CancellationToken cancellationToken);

    /// <summary>Principal ID とテナント内部 ID でユーザー情報を取得する。</summary>
    /// <param name="tenantId">テナントの内部 ID。</param>
    /// <param name="principalId">ユーザーの Principal ID。</param>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>テナント・ユーザー・Principal の行。どれかが見つからなければ null。</returns>
    Task<LoginCredentialLookup?> FindUserPrincipalAsync(
        Guid tenantId,
        Guid principalId,
        CancellationToken cancellationToken);

    /// <summary>テナント内ユーザーの <c>password_hash</c> を上書きし、同じ保存で監査記録を書く。該当なしは false。</summary>
    /// <param name="tenantId">対象テナント。</param>
    /// <param name="userId">対象ユーザー。</param>
    /// <param name="passwordHash">新しいハッシュ（平文ではない）。</param>
    /// <param name="auditRecord">パスワード変更の監査記録。平文もハッシュも含めない。書き込みに失敗すると更新も残らない。</param>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>更新できたとき true。該当なしのときは監査記録も書かない。</returns>
    Task<bool> TryUpdateUserPasswordHashAsync(
        Guid tenantId,
        Guid userId,
        string passwordHash,
        AuditRecord auditRecord,
        CancellationToken cancellationToken);

    /// <summary>API キー（prefix + hash）から資格情報を検索する。</summary>
    /// <param name="keyPrefix">平文の API キーの先頭部分。</param>
    /// <param name="keyHash">平文の API キーのハッシュ。</param>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>テナント・API キー・Principal の行。どれかが見つからなければ null。</returns>
    Task<ApiKeyCredentialLookup?> FindApiKeyCredentialAsync(
        string keyPrefix,
        string keyHash,
        CancellationToken cancellationToken);

    /// <summary>API キーの最終利用時刻を更新する。</summary>
    /// <param name="apiKeyId">API キー ID。該当行が無ければ何もしない。</param>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>更新が終わると完了するタスク。</returns>
    Task TouchApiKeyLastUsedAsync(Guid apiKeyId, CancellationToken cancellationToken);

    /// <summary>既定テナントが無ければ作成する。</summary>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>既定テナントがあることを確かめ終わると完了するタスク。</returns>
    Task EnsureDefaultTenantAsync(CancellationToken cancellationToken);

    /// <summary>権限カタログが無ければシードする。</summary>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>シードが終わると完了するタスク。</returns>
    Task EnsurePermissionCatalogAsync(CancellationToken cancellationToken);

    /// <summary>Principal がテナント管理者（<c>is_tenant_admin</c>）か。</summary>
    /// <param name="principalId">Principal ID。</param>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>ユーザーの Principal で <c>is_tenant_admin</c> が true なら true。</returns>
    Task<bool> IsTenantAdminAsync(Guid principalId, CancellationToken cancellationToken);

    /// <summary>グループ展開と管理者フラグから Principal の許可 semantic key 集合を返す。</summary>
    /// <remarks>テナント管理者には権限カタログのすべてのキーを返す。それ以外はユーザーまたはサービスアカウントの所属グループに付いた権限を重複なく返す。</remarks>
    /// <param name="principalId">Principal ID。</param>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>許可された権限キーの一覧。所属が無ければ空。</returns>
    Task<IReadOnlyList<string>> ExpandPrincipalPermissionKeysAsync(
        Guid principalId,
        CancellationToken cancellationToken);

    /// <summary>Principal ID で Principal 行を検索する。</summary>
    /// <param name="principalId">Principal ID。</param>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>Principal 行。見つからなければ null。</returns>
    Task<PrincipalRow?> FindPrincipalAsync(Guid principalId, CancellationToken cancellationToken);

    /// <summary>Principal の所属グループ（ID と名称）を返す。</summary>
    /// <param name="principalId">Principal ID（ユーザーまたはサービスアカウント）。</param>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>所属グループの一覧（名称の昇順）。所属が無ければ空。</returns>
    Task<IReadOnlyList<GroupSnapshot>> GetGroupSnapshotsForPrincipalAsync(
        Guid principalId,
        CancellationToken cancellationToken);

    /// <summary><paramref name="executionId"/> のテナント境界を検索する（フィルタ無視）。</summary>
    /// <param name="executionId">Execution ID。</param>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>テナント境界。Execution が見つからなければ null。</returns>
    Task<ExecutionTenantLookup?> FindExecutionTenantAsync(Guid executionId, CancellationToken cancellationToken);
}

/// <summary>
/// Platform 専用データアクセス。<c>IgnoreQueryFilters</c> は本クラスにのみ閉じる。
/// </summary>
internal sealed class PlatformDataAccess : IPlatformDataAccess
{
    private static readonly Guid DefaultTenantId = Guid.Parse("00000000-0000-4000-8000-000000000001");

    private readonly IDbContextFactory<CoreDbContext> _dbFactory;
    private readonly IIdGenerator _idGenerator;

    /// <summary>新しいインスタンスを初期化する。</summary>
    /// <param name="dbFactory">DbContext 工場。</param>
    /// <param name="idGenerator">永続 UUID 採番。</param>
    public PlatformDataAccess(IDbContextFactory<CoreDbContext> dbFactory, IIdGenerator idGenerator)
    {
        _dbFactory = dbFactory;
        _idGenerator = idGenerator;
    }

    /// <inheritdoc />
    public async Task<TenantRow?> FindTenantByKeyAsync(string tenantKey, CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Tenants
            .IgnoreQueryFilters()
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.TenantKey == tenantKey, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<TenantRow?> FindTenantByIdAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Tenants
            .IgnoreQueryFilters()
            .AsNoTracking()
            .FirstOrDefaultAsync(tenant => tenant.TenantId == tenantId, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TenantRow>> ListActiveTenantsAsync(CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Tenants
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(t => t.Lifecycle == TenantLifecycle.Active)
            .OrderBy(t => t.TenantKey)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TenantLimitOverride>> ListTenantLimitOverridesAsync(CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.TenantLimitOverrides
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Select(row => new TenantLimitOverride(row.TenantId, row.LimitKey, row.ValueNumeric))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<LoginCredentialLookup?> FindLoginCredentialAsync(
        string tenantKey,
        string username,
        CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var tenant = await db.Tenants
            .IgnoreQueryFilters()
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.TenantKey == tenantKey, cancellationToken)
            .ConfigureAwait(false);

        if (tenant is null)
            return null;

        var user = await db.Users
            .IgnoreQueryFilters()
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.TenantId == tenant.TenantId && u.Username == username, cancellationToken)
            .ConfigureAwait(false);

        if (user is null || !user.IsActive)
            return null;

        var principal = await db.UserPrincipals
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(up => up.UserId == user.UserId)
            .Join(
                db.Principals.IgnoreQueryFilters().AsNoTracking(),
                up => up.PrincipalId,
                p => p.PrincipalId,
                (_, p) => p)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (principal is null || !principal.IsActive || principal.DeletedAt is not null)
            return null;

        return new LoginCredentialLookup(tenant, user, principal);
    }

    /// <inheritdoc />
    public async Task<LoginCredentialLookup?> FindUserPrincipalAsync(
        Guid tenantId,
        Guid principalId,
        CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var tenant = await db.Tenants
            .IgnoreQueryFilters()
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.TenantId == tenantId, cancellationToken)
            .ConfigureAwait(false);

        if (tenant is null)
            return null;

        var userPrincipal = await db.UserPrincipals
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(up => up.PrincipalId == principalId)
            .Join(
                db.Users.IgnoreQueryFilters().AsNoTracking(),
                up => up.UserId,
                u => u.UserId,
                (up, u) => new { up, u })
            .FirstOrDefaultAsync(x => x.u.TenantId == tenantId, cancellationToken)
            .ConfigureAwait(false);

        if (userPrincipal is null || !userPrincipal.u.IsActive)
            return null;

        var principal = await db.Principals
            .IgnoreQueryFilters()
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.PrincipalId == principalId, cancellationToken)
            .ConfigureAwait(false);

        if (principal is null || !principal.IsActive || principal.DeletedAt is not null)
            return null;

        return new LoginCredentialLookup(tenant, userPrincipal.u, principal);
    }

    /// <inheritdoc />
    public async Task<bool> TryUpdateUserPasswordHashAsync(
        Guid tenantId,
        Guid userId,
        string passwordHash,
        AuditRecord auditRecord,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(passwordHash);
        ArgumentNullException.ThrowIfNull(auditRecord);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var user = await db.Users
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(u => u.UserId == userId && u.TenantId == tenantId, cancellationToken)
            .ConfigureAwait(false);
        if (user is null)
            return false;

        user.PasswordHash = passwordHash;
        user.UpdatedAt = DateTime.UtcNow;
        // 本クラスは DI で多数の場所から作られるため、書き手は同じ採番器から作る（状態を持たない）。
        new AuditRecordWriter(_idGenerator).Append(db, auditRecord);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public async Task<ApiKeyCredentialLookup?> FindApiKeyCredentialAsync(
        string keyPrefix,
        string keyHash,
        CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var apiKey = await db.ApiKeys
            .IgnoreQueryFilters()
            .AsNoTracking()
            .FirstOrDefaultAsync(
                row => row.KeyPrefix == keyPrefix && row.KeyHash == keyHash,
                cancellationToken)
            .ConfigureAwait(false);

        if (apiKey is null)
            return null;

        var tenant = await db.Tenants
            .IgnoreQueryFilters()
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.TenantId == apiKey.TenantId, cancellationToken)
            .ConfigureAwait(false);

        if (tenant is null)
            return null;

        var principal = await db.Principals
            .IgnoreQueryFilters()
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.PrincipalId == apiKey.PrincipalId, cancellationToken)
            .ConfigureAwait(false);

        if (principal is null)
            return null;

        return new ApiKeyCredentialLookup(tenant, apiKey, principal);
    }

    /// <inheritdoc />
    public async Task TouchApiKeyLastUsedAsync(Guid apiKeyId, CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var apiKey = await db.ApiKeys
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(row => row.ApiKeyId == apiKeyId, cancellationToken)
            .ConfigureAwait(false);

        if (apiKey is null)
            return;

        apiKey.LastUsedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task EnsureDefaultTenantAsync(CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var exists = await db.Tenants
            .IgnoreQueryFilters()
            .AnyAsync(t => t.TenantKey == TenantRequestHeaders.DefaultTenantId, cancellationToken)
            .ConfigureAwait(false);

        if (exists)
            return;

        var now = DateTime.UtcNow;
        db.Tenants.Add(new TenantRow
        {
            TenantId = DefaultTenantId,
            TenantKey = TenantRequestHeaders.DefaultTenantId,
            DisplayName = "Default",
            Lifecycle = TenantLifecycle.Active,
            CreatedAt = now,
            UpdatedAt = now
        });
        db.ExecutionSchedules.Add(SystemScheduleRows.Create(_idGenerator.NewSequentialGuid(), DefaultTenantId, now));
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task EnsurePermissionCatalogAsync(CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var existingKeys = await db.PermissionDefinitions
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Select(p => p.PermissionKey)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var existing = existingKeys.ToHashSet(StringComparer.Ordinal);
        var now = DateTime.UtcNow;

        foreach (var entry in PermissionCatalog.Entries)
        {
            if (existing.Contains(entry.PermissionKey))
                continue;

            db.PermissionDefinitions.Add(new PermissionDefinitionRow
            {
                PermissionDefinitionId = _idGenerator.NewSequentialGuid(),
                PermissionKey = entry.PermissionKey,
                DisplayLabel = entry.DisplayLabel,
                DisplayKey = entry.DisplayKey,
                IsSystem = true,
                CreatedAt = now
            });
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> IsTenantAdminAsync(Guid principalId, CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var isAdmin = await db.UserPrincipals
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(up => up.PrincipalId == principalId)
            .Join(
                db.Users.IgnoreQueryFilters().AsNoTracking(),
                up => up.UserId,
                u => u.UserId,
                (_, u) => u.IsTenantAdmin)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        return isAdmin;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> ExpandPrincipalPermissionKeysAsync(
        Guid principalId,
        CancellationToken cancellationToken)
    {
        if (await IsTenantAdminAsync(principalId, cancellationToken).ConfigureAwait(false))
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            return await db.PermissionDefinitions
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Select(p => p.PermissionKey)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        await using var context = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var userId = await context.UserPrincipals
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(up => up.PrincipalId == principalId)
            .Select(up => (Guid?)up.UserId)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (userId is not null)
        {
            return await context.UserGroupMembers
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(m => m.UserId == userId)
                .Join(
                    context.GroupPermissions.IgnoreQueryFilters().AsNoTracking(),
                    m => m.GroupId,
                    gp => gp.GroupId,
                    (_, gp) => gp.PermissionKey)
                .Distinct()
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        var serviceAccountId = await context.ServiceAccounts
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(sa => sa.PrincipalId == principalId)
            .Select(sa => (Guid?)sa.ServiceAccountId)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (serviceAccountId is null)
            return Array.Empty<string>();

        return await context.ServiceAccountGroupMembers
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(m => m.ServiceAccountId == serviceAccountId)
            .Join(
                context.GroupPermissions.IgnoreQueryFilters().AsNoTracking(),
                m => m.GroupId,
                gp => gp.GroupId,
                (_, gp) => gp.PermissionKey)
            .Distinct()
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<PrincipalRow?> FindPrincipalAsync(Guid principalId, CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Principals
            .IgnoreQueryFilters()
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.PrincipalId == principalId, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<GroupSnapshot>> GetGroupSnapshotsForPrincipalAsync(
        Guid principalId,
        CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var userId = await db.UserPrincipals
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(up => up.PrincipalId == principalId)
            .Select(up => (Guid?)up.UserId)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (userId is not null)
        {
            var rows = await db.UserGroupMembers
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(m => m.UserId == userId)
                .Join(
                    db.Groups.IgnoreQueryFilters().AsNoTracking(),
                    m => m.GroupId,
                    g => g.GroupId,
                    (_, g) => new { g.GroupId, g.Name })
                .OrderBy(row => row.Name)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            return rows.ConvertAll(row => new GroupSnapshot(row.GroupId, row.Name));
        }

        var serviceAccountId = await db.ServiceAccounts
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(sa => sa.PrincipalId == principalId)
            .Select(sa => (Guid?)sa.ServiceAccountId)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (serviceAccountId is null)
            return Array.Empty<GroupSnapshot>();

        var serviceAccountRows = await db.ServiceAccountGroupMembers
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(m => m.ServiceAccountId == serviceAccountId)
            .Join(
                db.Groups.IgnoreQueryFilters().AsNoTracking(),
                m => m.GroupId,
                g => g.GroupId,
                (_, g) => new { g.GroupId, g.Name })
            .OrderBy(row => row.Name)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return serviceAccountRows.ConvertAll(row => new GroupSnapshot(row.GroupId, row.Name));
    }

    /// <inheritdoc />
    public async Task<ExecutionTenantLookup?> FindExecutionTenantAsync(
        Guid executionId,
        CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var tenantId = await db.Executions
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(execution => execution.ExecutionId == executionId)
            .Select(execution => (Guid?)execution.TenantId)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (tenantId is null)
            return null;

        var tenant = await db.Tenants
            .IgnoreQueryFilters()
            .AsNoTracking()
            .FirstOrDefaultAsync(row => row.TenantId == tenantId.Value, cancellationToken)
            .ConfigureAwait(false);

        return tenant is null
            ? null
            : new ExecutionTenantLookup(tenant.TenantId, tenant.TenantKey, tenant.Lifecycle);
    }
}
