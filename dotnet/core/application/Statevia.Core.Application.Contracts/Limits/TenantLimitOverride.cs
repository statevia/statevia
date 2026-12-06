namespace Statevia.Core.Application.Contracts.Limits;

/// <summary>テナント上限の 1 件のテナント上書き。<c>tenant_limit_overrides</c> テーブルの 1 件に当たる。</summary>
/// <param name="TenantId">上書きを持つテナント。</param>
/// <param name="LimitKey">カタログのキー文字列。カタログに無いキーもそのまま返る。</param>
/// <param name="Value">上書きの値。</param>
public sealed record TenantLimitOverride(Guid TenantId, string LimitKey, decimal Value);
