using Statevia.Service.Api.Contracts.Admin;

namespace Statevia.Service.Api.Abstractions.Services;

/// <summary>Module load 状態の参照と明示 reload。</summary>
public interface IModuleManagementService
{
    /// <summary>ModuleHost へ discover / load を再実行する。</summary>
    /// <remarks>
    /// 対象は呼び出し元テナントのディレクトリにある Module。全体で共有するリモートの取得元（OCI / S3 / Git）は、
    /// 起動時と同じく、default テナントが呼んだときだけ対象に含める。
    /// </remarks>
    /// <param name="cancellationToken">キャンセル。</param>
    /// <returns>discover と load が終わると完了するタスク。</returns>
    Task ReloadAsync(CancellationToken cancellationToken);

    /// <summary>load catalog のスナップショットを返す。</summary>
    /// <returns>Module の一覧。</returns>
    IReadOnlyList<AdminModuleListItemDto> ListModules();
}
