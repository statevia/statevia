using Microsoft.Extensions.Options;
using Statevia.Core.Actions.Abstractions.Catalog;
using Statevia.Core.Actions.Abstractions.Execution;
using Statevia.Core.Application.Contracts.Limits;

namespace Statevia.Service.Api.Application.Actions.Execution;

/// <summary>サンドボックス隔離（Container / WASM）系 Backend の共通基底。</summary>
/// <remarks>
/// <para>設定された ProviderKey に対応する <see cref="IActionSandboxRuntime"/> を解決して実行を委譲する。</para>
/// <para>ランタイム未構成・未登録時は <c>SandboxRuntimeNotConfigured</c> で安全側に失敗する（fail-safe）。要求のテナント ID が UUID として読めないときも、上限を引かずに <c>ActionExecutionFailed</c> で失敗する。</para>
/// <para>Engine 内部状態（<c>StateContext</c>）は委譲せず、リクエストと入力のみを渡す。</para>
/// <para>
/// ランタイムへ渡す <see cref="SandboxLimits"/> は、開始のたびにそのテナントのテナント上限の実効値から組む（メモリ・CPU・タイムアウト）。
/// 上書きのあるキーはその実効値、上書きの無いキーは Sandbox 設定のまま。ただしメモリと CPU で Sandbox 設定が無く天井キーだけがあるときは、その天井を渡す。
/// 作者が <c>module.yaml</c> の <c>resources</c> に推奨値を書いていれば、その制限の中に収めて使う。推奨値で制限が広がることはない。
/// 開始後の実行には再適用しないので、上書きを変えても動いている実行は開始時の制限のまま終わる。
/// </para>
/// </remarks>
/// <param name="runtimes">DI 登録されたサンドボックスランタイム群。</param>
/// <param name="options">サンドボックス設定を含む実行ポリシー設定。</param>
/// <param name="limits">テナント上限の実効値。</param>
/// <param name="bindingResolver">参照の解決。未登録で参照があるときは失敗する。</param>
internal abstract class SandboxActionBackend(
    IEnumerable<IActionSandboxRuntime> runtimes,
    IOptions<ExecutionPolicyOptions> options,
    ITenantLimitResolver limits,
    IActionBindingResolver? bindingResolver = null) : IActionExecutionBackend
{
    private readonly Dictionary<string, IActionSandboxRuntime> _runtimesByProviderKey = runtimes
        .GroupBy(runtime => runtime.ProviderKey, StringComparer.Ordinal)
        .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

    private readonly ExecutionPolicyOptions _options = options.Value;

    /// <inheritdoc />
    public abstract ActionExecutionMode Mode { get; }

    /// <inheritdoc />
    public abstract string ProviderKey { get; }

    /// <summary>この Mode が使用するランタイムの ProviderKey を設定から解決する。</summary>
    /// <param name="sandbox">サンドボックス設定。</param>
    /// <returns>ProviderKey。設定が無ければ <see langword="null"/>。</returns>
    protected abstract string? ResolveRuntimeProviderKey(SandboxOptions sandbox);

    /// <inheritdoc />
    public async Task<ActionExecutionResult> ExecuteAsync(
        ActionBackendInvocation invocation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);

        var sandbox = _options.Sandbox;
        var runtimeProviderKey = ResolveRuntimeProviderKey(sandbox);

        if (string.IsNullOrWhiteSpace(runtimeProviderKey)
            || !_runtimesByProviderKey.TryGetValue(runtimeProviderKey, out var runtime))
        {
            return new ActionExecutionResult
            {
                Success = false,
                ErrorCode = ActionExecutionErrorCodes.SandboxRuntimeNotConfigured,
                ErrorMessage = $"No sandbox runtime is configured for execution mode '{Mode}'.",
            };
        }

        var request = ActionExecutionRuntimeInputMapper.WithRuntimeInput(
            invocation.Request,
            invocation.RuntimeInput);
        var prepared = await ActionBindingDispatch
            .ResolveIfNeededAsync(request, bindingResolver, cancellationToken)
            .ConfigureAwait(false);
        if (prepared.Failure is not null)
        {
            return prepared.Failure;
        }

        if (!Guid.TryParse(prepared.Request.TenantId, out var tenantId))
        {
            // テナントの上限を引けないまま開始しない。値はサーバーが詰める UUID なので、通常は起きない。
            return new ActionExecutionResult
            {
                Success = false,
                ErrorCode = ActionExecutionErrorCodes.ActionExecutionFailed,
                ErrorMessage = "The tenant of the action execution request is invalid.",
            };
        }

        var recommendation = invocation.Registration?.Entry.ExecutionContract?.Resources;
        return await runtime
            .RunAsync(prepared.Request, ResolveLimits(sandbox, tenantId, recommendation), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>テナントの実効値と Sandbox 設定に作者の推奨値を重ね、この開始の制限を組む。</summary>
    /// <remarks>
    /// <para>上書きの無いキーで実効値を使わず Sandbox 設定を渡すのは、上書きの無いテナントの開始引数を変えないため。タイムアウトの設定も推奨値も無いときは、ランタイム既定（Docker 既定秒など）のまま値を渡さない。</para>
    /// <para>メモリと CPU で Sandbox 設定が無いときの実効値は、天井キーがあればその天井、無ければ値なし（ランタイム既定）になる。</para>
    /// <para>推奨値の無い項目は、推奨値を重ねる前の制限のまま渡す。</para>
    /// <para>タイムアウトに推奨値があり、上書きも Sandbox 設定も無いときは、Docker 既定秒を制限として扱う。推奨値で打ち切りが延びたり、停滞点検の閾値より長く動いたりしないようにするため。</para>
    /// </remarks>
    /// <param name="sandbox">Sandbox 設定。</param>
    /// <param name="tenantId">開始するテナント。</param>
    /// <param name="recommendation">作者が推奨するリソース。宣言が無ければ <see langword="null"/>。</param>
    /// <returns>ランタイムへ渡す制限。</returns>
    private SandboxLimits ResolveLimits(SandboxOptions sandbox, Guid tenantId, ActionResourceRecommendation? recommendation)
    {
        var timeoutResolution = limits.Resolve(tenantId, TenantLimitCatalog.SandboxTimeoutSeconds);
        var cpu = ResolveCpu(limits.Resolve(tenantId, TenantLimitCatalog.SandboxCpu), sandbox.CpuLimit);
        var memory = ResolveMemory(limits.Resolve(tenantId, TenantLimitCatalog.SandboxMemoryMiB), sandbox.MemoryLimitMiB);
        var timeout = ResolveTimeout(timeoutResolution, sandbox.TimeoutSeconds);

        return new SandboxLimits(
            recommendation?.Cpu is { } recommendedCpu
                ? FitWithinLimit(recommendedCpu, TenantLimitCatalog.SandboxCpu, cpu)
                : cpu,
            recommendation?.MemoryMiB is { } recommendedMemory
                ? (int)FitWithinLimit(recommendedMemory, TenantLimitCatalog.SandboxMemoryMiB, memory)
                : memory,
            recommendation?.TimeoutSeconds is { } recommendedSeconds
                ? TimeSpan.FromSeconds(FitWithinLimit(
                    recommendedSeconds,
                    TenantLimitCatalog.SandboxTimeoutSeconds,
                    timeout?.TotalSeconds ?? (double?)timeoutResolution.Value))
                : timeout);
    }

    /// <summary>作者の推奨値を、コード下限まで引き上げてから、いまの制限（無ければコード絶対天井）まで下げる。</summary>
    /// <remarks>制限を最後に当てるので、下限より小さい制限があっても、制限を超えない。</remarks>
    private static double FitWithinLimit(double recommended, TenantLimitKey key, double? limit) =>
        Math.Min(Math.Max(recommended, (double)key.Minimum), limit ?? (double)key.Maximum);

    /// <summary>CPU: 上書き → Sandbox 設定 → 実効値（天井キーだけのときの天井）→ ランタイム既定の順。</summary>
    private static double? ResolveCpu(TenantLimitResolution resolution, double? configured) => (resolution, configured) switch
    {
        ({ Source: TenantLimitValueSource.Override, Value: { } value }, _) => (double)value,
        (_, { } value) => value,
        ({ Value: { } value }, null) => (double)value,
        _ => null,
    };

    /// <summary>メモリ: 上書き → Sandbox 設定 → 実効値（天井キーだけのときの天井）→ ランタイム既定の順。</summary>
    private static int? ResolveMemory(TenantLimitResolution resolution, int? configured) => (resolution, configured) switch
    {
        ({ Source: TenantLimitValueSource.Override, Value: { } value }, _) => decimal.ToInt32(value),
        (_, { } value) => value,
        ({ Value: { } value }, null) => decimal.ToInt32(value),
        _ => null,
    };

    /// <summary>タイムアウト: 上書き → Sandbox 設定 → ランタイム既定の順。Docker 既定秒から来た実効値は渡さない（ランタイム側が同じ既定を持つ）。</summary>
    private static TimeSpan? ResolveTimeout(TenantLimitResolution resolution, int? configuredSeconds) => (resolution, configuredSeconds) switch
    {
        ({ Source: TenantLimitValueSource.Override, Value: { } value }, _) => TimeSpan.FromSeconds(decimal.ToInt32(value)),
        (_, { } seconds) => TimeSpan.FromSeconds(seconds),
        _ => null,
    };
}
