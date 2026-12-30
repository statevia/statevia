using Statevia.Core.Actions.Abstractions.Catalog;

namespace Statevia.Infrastructure.Modules;

/// <summary>Module load の監査レコード。</summary>
internal sealed record ModuleLoadRecord
{
    /// <summary>Module ID。<c>module.yaml</c> を読めなかったときは Module ディレクトリの名前。</summary>
    public required string ModuleId { get; init; }

    /// <summary>表示名。</summary>
    public required string Name { get; init; }

    /// <summary>バージョン。</summary>
    public required string Version { get; init; }

    /// <summary>load 状態。</summary>
    public required ModuleLoadStatus Status { get; init; }

    /// <summary>Module の全ファイルの一覧から計算した SHA-256（hex）。計算できなかったときは空文字。</summary>
    public required string Sha256 { get; init; }

    /// <summary>発見元ラベル。</summary>
    public string? SourceLabel { get; init; }

    /// <summary>load 完了 UTC。</summary>
    public required DateTimeOffset LoadedAtUtc { get; init; }

    /// <summary>状態説明（skip / failed 理由等）。テナント向けの一覧（<c>GET /v1/admin/modules</c>）にそのまま出るので、例外の本文、ファイルのパス、<c>module.yaml</c> に書かれた値を入れない。</summary>
    public string? Message { get; init; }

    /// <summary>Module ディレクトリの絶対パス。</summary>
    public required string ModuleDirectory { get; init; }

    /// <summary>
    /// 所有者テナント（<c>tenants.tenant_id</c> UUID 文字列）。
    /// 一覧 API のテナントフィルタに用いる。
    /// </summary>
    public required string OwnerTenantId { get; init; }

    /// <summary>load 成功時の Module メタデータ（Trust / Source / 署名枠）。</summary>
    public ModuleDescriptor? ModuleDescriptor { get; init; }
}
