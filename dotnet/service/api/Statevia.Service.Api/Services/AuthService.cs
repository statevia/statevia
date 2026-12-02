using Statevia.Core.Application.Contracts.Auditing;
using Statevia.Infrastructure.Security;
using Statevia.Service.Api.Contracts.Auth;

namespace Statevia.Service.Api.Services;

/// <summary>認証ユースケース。</summary>
public interface IAuthService
{
    /// <summary>パスワードログインし JWT を発行する。</summary>
    /// <param name="request">要求の本文。</param>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>JWT を返すタスク。</returns>
    Task<LoginResponse> LoginAsync(LoginRequest request, CancellationToken cancellationToken);

    /// <summary>認証済み Principal の情報を返す。</summary>
    /// <param name="tenantId">テナントの内部 ID。</param>
    /// <param name="principalId">Principal ID。</param>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>認証済み Principal の情報を返すタスク。</returns>
    Task<AuthMeResponse> GetMeAsync(Guid tenantId, Guid principalId, CancellationToken cancellationToken);

    /// <summary>本人が現行パスワード確認付きで自分のハッシュを更新する。</summary>
    /// <param name="tenantId">テナントの内部 ID。</param>
    /// <param name="principalId">Principal ID。</param>
    /// <param name="request">要求の本文。</param>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>更新が終わると完了するタスク。</returns>
    Task ChangeOwnPasswordAsync(
        Guid tenantId,
        Guid principalId,
        ChangeOwnPasswordRequest request,
        CancellationToken cancellationToken);
}

/// <inheritdoc />
internal sealed class AuthService : IAuthService
{
    private const string InvalidCredentialsMessage = "Invalid credentials.";

    private readonly IPlatformDataAccess _platformDataAccess;
    private readonly JwtTokenService _jwtTokenService;
    private readonly PasswordCredentialService _passwordCredentialService;
    private readonly ILoginFailureLockStore _loginFailureLockStore;
    private readonly IAuditContext _auditContext;

    /// <summary>新しいインスタンスを初期化する。</summary>
    /// <param name="platformDataAccess">テナントとユーザーの参照。</param>
    /// <param name="jwtTokenService">JWT 発行。</param>
    /// <param name="passwordCredentialService">パスワード照合。</param>
    /// <param name="loginFailureLockStore">失敗回数ロック。</param>
    /// <param name="auditContext">本人のパスワード変更の監査記録の組み立て。</param>
    public AuthService(
        IPlatformDataAccess platformDataAccess,
        JwtTokenService jwtTokenService,
        PasswordCredentialService passwordCredentialService,
        ILoginFailureLockStore loginFailureLockStore,
        IAuditContext auditContext)
    {
        _platformDataAccess = platformDataAccess;
        _jwtTokenService = jwtTokenService;
        _passwordCredentialService = passwordCredentialService;
        _loginFailureLockStore = loginFailureLockStore;
        _auditContext = auditContext;
    }

    /// <inheritdoc />
    public async Task<LoginResponse> LoginAsync(LoginRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var tenantKey = request.TenantKey;
        var username = request.Username;
        if (_loginFailureLockStore.IsLocked(tenantKey, username))
            throw new UnauthorizedException(InvalidCredentialsMessage, ApiErrorCodes.Unauthorized);

        var lookup = await _platformDataAccess
            .FindLoginCredentialAsync(request.TenantKey, request.Username, cancellationToken)
            .ConfigureAwait(false);

        // 未知のテナント／ユーザーはロック対象にしない（ランダムキーでの表肥大を避ける）。
        if (lookup is null)
            throw new UnauthorizedException(InvalidCredentialsMessage, ApiErrorCodes.Unauthorized);

        EnsureTenantActive(lookup.Tenant.Lifecycle);

        if (!_passwordCredentialService.VerifyPassword(request.Password, lookup.User.PasswordHash))
        {
            _loginFailureLockStore.RecordFailure(tenantKey, username);
            throw new UnauthorizedException(InvalidCredentialsMessage, ApiErrorCodes.Unauthorized);
        }

        _loginFailureLockStore.Reset(tenantKey, username);

        var (token, expiresAt) = _jwtTokenService.IssueAccessToken(
            lookup.Tenant.TenantId,
            lookup.Tenant.TenantKey,
            lookup.Principal.PrincipalId);

        return new LoginResponse
        {
            AccessToken = token,
            ExpiresAt = expiresAt,
            TenantId = lookup.Tenant.TenantId,
            TenantKey = lookup.Tenant.TenantKey,
            PrincipalId = lookup.Principal.PrincipalId
        };
    }

    /// <inheritdoc />
    public async Task<AuthMeResponse> GetMeAsync(Guid tenantId, Guid principalId, CancellationToken cancellationToken)
    {
        var lookup = await _platformDataAccess
            .FindUserPrincipalAsync(tenantId, principalId, cancellationToken)
            .ConfigureAwait(false);

        if (lookup is null)
            throw new UnauthorizedException("Principal not found.", ApiErrorCodes.Unauthorized);

        EnsureTenantActive(lookup.Tenant.Lifecycle);

        var permissionKeys = await _platformDataAccess
            .ExpandPrincipalPermissionKeysAsync(principalId, cancellationToken)
            .ConfigureAwait(false);

        return new AuthMeResponse
        {
            TenantId = lookup.Tenant.TenantId,
            TenantKey = lookup.Tenant.TenantKey,
            PrincipalId = principalId,
            Username = lookup.User.Username,
            Email = lookup.User.Email,
            IsTenantAdmin = lookup.User.IsTenantAdmin,
            Permissions = [.. permissionKeys.Order(StringComparer.Ordinal)]
        };
    }

    /// <inheritdoc />
    public async Task ChangeOwnPasswordAsync(
        Guid tenantId,
        Guid principalId,
        ChangeOwnPasswordRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var lookup = await _platformDataAccess
            .FindUserPrincipalAsync(tenantId, principalId, cancellationToken)
            .ConfigureAwait(false);

        if (lookup is null)
            throw new UnauthorizedException(InvalidCredentialsMessage, ApiErrorCodes.Unauthorized);

        EnsureTenantActive(lookup.Tenant.Lifecycle);

        if (!_passwordCredentialService.VerifyPassword(request.CurrentPassword, lookup.User.PasswordHash))
            throw new UnauthorizedException(InvalidCredentialsMessage, ApiErrorCodes.Unauthorized);

        var passwordHash = _passwordCredentialService.HashPassword(request.NewPassword);
        var auditRecord = await _auditContext
            .CreateRecordAsync(
                new AuditEntry(
                    AuditOperations.UserPasswordChanged,
                    AuditTargetKinds.User,
                    lookup.User.UserId.ToString("D"),
                    AuditPayloads.PasswordChanged),
                cancellationToken)
            .ConfigureAwait(false);
        var updated = await _platformDataAccess
            .TryUpdateUserPasswordHashAsync(tenantId, lookup.User.UserId, passwordHash, auditRecord, cancellationToken)
            .ConfigureAwait(false);
        if (!updated)
            throw new UnauthorizedException(InvalidCredentialsMessage, ApiErrorCodes.Unauthorized);
    }

    private static void EnsureTenantActive(TenantLifecycle lifecycle)
    {
        switch (lifecycle)
        {
            case TenantLifecycle.Suspended:
                throw new ForbiddenException("Tenant is suspended.", ApiErrorCodes.TenantSuspended);
            case TenantLifecycle.Archived:
                throw new ForbiddenException("Tenant is archived.", ApiErrorCodes.TenantArchived);
            case TenantLifecycle.Active:
                return;
            default:
                throw new ForbiddenException("Tenant is not active.", ApiErrorCodes.Forbidden);
        }
    }
}
