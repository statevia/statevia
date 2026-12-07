using Microsoft.Extensions.Options;
using Statevia.Core.Actions.Abstractions.Execution;
using Statevia.Core.Application.Contracts.Limits;

namespace Statevia.Service.Api.Application.Actions.Execution;

/// <summary>Container 隔離実行 Backend（Phase 4 スタブ。具体ランタイムは後続）。</summary>
/// <param name="runtimes">DI 登録されたサンドボックスランタイム群。</param>
/// <param name="options">サンドボックス設定を含む実行ポリシー設定。</param>
/// <param name="limits">テナント上限の実効値。</param>
/// <param name="bindingResolver">参照の解決。未登録で参照があるときは失敗する。</param>
internal sealed class ContainerActionBackend(
    IEnumerable<IActionSandboxRuntime> runtimes,
    IOptions<ExecutionPolicyOptions> options,
    ITenantLimitResolver limits,
    IActionBindingResolver? bindingResolver = null) : SandboxActionBackend(runtimes, options, limits, bindingResolver)
{
    /// <inheritdoc />
    public override ActionExecutionMode Mode => ActionExecutionMode.Container;

    /// <inheritdoc />
    public override string ProviderKey => "container";

    /// <inheritdoc />
    protected override string? ResolveRuntimeProviderKey(SandboxOptions sandbox) => sandbox.ContainerProvider;
}
