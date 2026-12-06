using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Statevia.Core.Application.Contracts.Limits;

namespace Statevia.Infrastructure.Security;

/// <summary>テナント上限の上書きの変更結果。</summary>
/// <param name="TenantId">テナントの内部 ID。</param>
/// <param name="TenantKey">テナントキー。</param>
/// <param name="Key">カタログのキー。</param>
/// <param name="Before">変更前の上書き。無ければ null。</param>
/// <param name="After">変更後の上書き。消したときは null。</param>
internal sealed record TenantLimitChangeResult(
    Guid TenantId,
    string TenantKey,
    TenantLimitKey Key,
    decimal? Before,
    decimal? After);

/// <summary>テナント上限の一覧の結果。</summary>
/// <param name="TenantId">テナントの内部 ID。</param>
/// <param name="TenantKey">テナントキー。</param>
/// <param name="Resolutions">カタログの全キーの実効値。並びは <see cref="TenantLimitCatalog.All"/> と同じ。</param>
internal sealed record TenantLimitListResult(
    Guid TenantId,
    string TenantKey,
    IReadOnlyList<TenantLimitResolution> Resolutions);

/// <summary>
/// ブートストラップ CLI の <c>limit set</c> / <c>limit unset</c> / <c>limit list</c> の本体。テナント上限の上書き（<c>tenant_limit_overrides</c>）を読み書きする。
/// </summary>
/// <remarks>
/// <para>上書きを変えられるのはこの CLI だけで、HTTP には出さない。CLI は接続先 DB の信頼境界で動き、DI でテナントのクエリフィルタを無効にしている（<c>DisabledTenantQueryFilterOptions</c>）。フィルタを有効にした DbContext では、テナント文脈が無いので読み書きの対象が見えない。</para>
/// <para>書き込みの前に、キーがカタログにあること、値がキーの型・コード窓・デプロイ天井に収まること、テナントがあることを確かめる。どれかに当たったら上書きは変えない。DB の <c>numeric(10,2)</c> は小数第 3 位以下を拒否せず丸めるので、この検証が型の唯一の関門になる。</para>
/// <para>変更は監査記録に残さない（ブートストラップ CLI の操作は監査しない決まり）。変更前と変更後は呼び出し側が標準出力に出す。</para>
/// </remarks>
/// <param name="dbFactory">DbContext のファクトリ。</param>
/// <param name="platformDataAccess">テナントの検索に使う。</param>
/// <param name="deployment">起動時と同じ Options から組んだデプロイ既定とデプロイ天井。</param>
internal sealed class TenantLimitBootstrap(
    IDbContextFactory<CoreDbContext> dbFactory,
    IPlatformDataAccess platformDataAccess,
    TenantLimitDeployment deployment)
{
    /// <summary>上書きを追加または更新する。</summary>
    /// <param name="tenantKey">テナントキー。</param>
    /// <param name="keyName">カタログのキー文字列。</param>
    /// <param name="value">上書きの値。</param>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>変更前と変更後。</returns>
    /// <exception cref="ArgumentException">テナントキーの形式、未知のキー、値の型・コード窓・デプロイ天井のどれかに当たったとき。</exception>
    /// <exception cref="InvalidOperationException">テナントが無いとき、または同じテナント・同じキーへの変更が同時に走って先を越されたとき。同時の set は後に保存したほうが残る。</exception>
    public async Task<TenantLimitChangeResult> SetAsync(
        string tenantKey,
        string keyName,
        decimal value,
        CancellationToken cancellationToken)
    {
        var key = FindKey(keyName);
        ThrowIfInvalid(key, value);
        var tenant = await FindTenantAsync(tenantKey, cancellationToken).ConfigureAwait(false);

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var row = await FindRowAsync(db, tenant.TenantId, key, cancellationToken).ConfigureAwait(false);
        var before = row?.ValueNumeric;
        var now = DateTime.UtcNow;
        if (row is null)
        {
            db.TenantLimitOverrides.Add(new TenantLimitOverrideRow
            {
                TenantId = tenant.TenantId,
                LimitKey = key.Name,
                ValueNumeric = value,
                UpdatedAt = now,
            });
        }
        else
        {
            row.ValueNumeric = value;
            row.UpdatedAt = now;
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex)
        {
            // 同じテナント・同じキーへの変更が同時に走った（読んだ行が消された、または相手が先に行を足して主キーに当たった）ときだけ、再実行を促す文にする。
            // それ以外の保存の失敗（テナントの削除、DB 障害など）は、元の例外のまま上に投げる。
            var changedConcurrently = ex is DbUpdateConcurrencyException
                || (row is null && await RowExistsAsync(tenant.TenantId, key, cancellationToken).ConfigureAwait(false));
            if (!changedConcurrently)
                throw;

            throw new InvalidOperationException(
                $"{key.Name} for tenant '{tenant.TenantKey}' was changed at the same time. Run the command again.",
                ex);
        }

        return new TenantLimitChangeResult(tenant.TenantId, tenant.TenantKey, key, before, value);
    }

    /// <summary>上書きを消す。上書きが無くても成功する。</summary>
    /// <param name="tenantKey">テナントキー。</param>
    /// <param name="keyName">カタログのキー文字列。</param>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>変更前と変更後（変更後は常に null）。</returns>
    /// <exception cref="ArgumentException">テナントキーの形式、または未知のキーのとき。</exception>
    /// <exception cref="InvalidOperationException">テナントが無いとき。</exception>
    public async Task<TenantLimitChangeResult> UnsetAsync(
        string tenantKey,
        string keyName,
        CancellationToken cancellationToken)
    {
        var key = FindKey(keyName);
        var tenant = await FindTenantAsync(tenantKey, cancellationToken).ConfigureAwait(false);

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var before = (await FindRowAsync(db, tenant.TenantId, key, cancellationToken).ConfigureAwait(false))?.ValueNumeric;
        // 追跡した行を消すと、同時の unset で後から来たほうが同時実行例外で失敗する。条件で消し、消えた件数が 0 でも成功にする。
        await db.TenantLimitOverrides
            .Where(row => row.TenantId == tenant.TenantId && row.LimitKey == key.Name)
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);

        return new TenantLimitChangeResult(tenant.TenantId, tenant.TenantKey, key, before, null);
    }

    /// <summary>テナントのカタログ全キーの実効値を返す。上書きが無くても全キーを返す。</summary>
    /// <param name="tenantKey">テナントキー。</param>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>全キーの実効値、出どころ、下限、天井。</returns>
    /// <exception cref="ArgumentException">テナントキーの形式に合わないとき。</exception>
    /// <exception cref="InvalidOperationException">テナントが無いとき。</exception>
    public async Task<TenantLimitListResult> ListAsync(string tenantKey, CancellationToken cancellationToken)
    {
        var tenant = await FindTenantAsync(tenantKey, cancellationToken).ConfigureAwait(false);

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var overrides = await db.TenantLimitOverrides
            .AsNoTracking()
            .Where(row => row.TenantId == tenant.TenantId)
            .ToDictionaryAsync(row => row.LimitKey, row => row.ValueNumeric, StringComparer.Ordinal, cancellationToken)
            .ConfigureAwait(false);
        var resolutions = TenantLimitCatalog.All
            .Select(key => deployment.Resolve(key, overrides.TryGetValue(key.Name, out var value) ? value : null))
            .ToArray();
        return new TenantLimitListResult(tenant.TenantId, tenant.TenantKey, resolutions);
    }

    /// <summary>キー文字列をカタログから探す。無ければカタログのキーの一覧を添えて拒否する。</summary>
    private static TenantLimitKey FindKey(string keyName) =>
        TenantLimitCatalog.TryFind(keyName, out var key)
            ? key
            : throw new ArgumentException(
                $"Unknown limit key: {keyName}. Known keys: {string.Join(", ", TenantLimitCatalog.All.Select(known => known.Name))}.");

    /// <summary>値をキーの型・コード窓・デプロイ天井の順に確かめ、最初に当たった理由で拒否する。</summary>
    private void ThrowIfInvalid(TenantLimitKey key, decimal value)
    {
        var message = deployment.ValidateOverride(key, value) switch
        {
            TenantLimitOverrideValidation.Valid => null,
            TenantLimitOverrideValidation.KindMismatch when key.Kind == TenantLimitValueKind.Integer =>
                $"Value for {key.Name} must be an integer.",
            TenantLimitOverrideValidation.KindMismatch => $"Value for {key.Name} must have at most 2 decimal places.",
            TenantLimitOverrideValidation.OutsideCodeWindow => string.Create(
                CultureInfo.InvariantCulture,
                $"Value for {key.Name} must be between {key.Minimum} and {key.Maximum}."),
            TenantLimitOverrideValidation.AboveDeploymentCeiling => string.Create(
                CultureInfo.InvariantCulture,
                $"Value for {key.Name} must not exceed the deployment ceiling {deployment.For(key).Ceiling}."),
            var unknown => throw new InvalidOperationException($"Unhandled validation result: {unknown}."),
        };
        if (message is not null)
            throw new ArgumentException(message);
    }

    /// <summary>テナントキーを正規化してテナントを探す。</summary>
    private async Task<TenantRow> FindTenantAsync(string tenantKey, CancellationToken cancellationToken)
    {
        var normalizedKey = TenantKeyValidator.Normalize(tenantKey);
        return await platformDataAccess.FindTenantByKeyAsync(normalizedKey, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Tenant '{normalizedKey}' not found.");
    }

    /// <summary>保存に失敗したあと、別の DbContext でその上書きが今あるかを確かめる。追加が主キーに当たったのが同時の変更かを見分けるため。</summary>
    private async Task<bool> RowExistsAsync(Guid tenantId, TenantLimitKey key, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.TenantLimitOverrides
            .AnyAsync(row => row.TenantId == tenantId && row.LimitKey == key.Name, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>そのテナントのキーの上書きを追跡つきで読む。</summary>
    private static Task<TenantLimitOverrideRow?> FindRowAsync(
        CoreDbContext db,
        Guid tenantId,
        TenantLimitKey key,
        CancellationToken cancellationToken) =>
        db.TenantLimitOverrides
            .SingleOrDefaultAsync(row => row.TenantId == tenantId && row.LimitKey == key.Name, cancellationToken);
}
