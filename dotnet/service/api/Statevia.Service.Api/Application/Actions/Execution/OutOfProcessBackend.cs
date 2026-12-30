using Statevia.Core.Actions.Abstractions.Catalog;
using Statevia.Core.Actions.Abstractions.Execution;
using Statevia.Core.Application.Contracts.Limits;

namespace Statevia.Service.Api.Application.Actions.Execution;

/// <summary>Action Host 経由の OutOfProcess 実行 Backend。</summary>
/// <remarks>
/// <para>Engine 内部状態（<c>StateContext</c>）は渡さず、リクエストと入力のみを Host へ委譲する。</para>
/// <para>
/// 作者が <c>module.yaml</c> の <c>resources.timeoutSeconds</c> を書いていれば、送る時点からの期限にする。期限には、空いている Action Host を待つ時間も含む。
/// <c>cpu</c> と <c>memoryMiB</c> は、Action Host のプロセスを複数の Action で共有するので使わない。
/// </para>
/// </remarks>
internal sealed class OutOfProcessBackend : IActionExecutionBackend
{
    private readonly IActionHostExecutionClient _client;
    private readonly IActionBindingResolver? _bindingResolver;
    private readonly TimeProvider _timeProvider;

    /// <summary>OutOfProcess Backend を構築する。</summary>
    /// <param name="client">Action Host 実行クライアント。</param>
    /// <param name="bindingResolver">参照の解決。未登録で参照があるときは失敗する。</param>
    /// <param name="timeProvider">期限の計算に使う時計。省略時はシステムの時計。</param>
    public OutOfProcessBackend(
        IActionHostExecutionClient client,
        IActionBindingResolver? bindingResolver = null,
        TimeProvider? timeProvider = null)
    {
        _client = client;
        _bindingResolver = bindingResolver;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public ActionExecutionMode Mode => ActionExecutionMode.OutOfProcess;

    /// <inheritdoc />
    public string ProviderKey => "action-host";

    /// <inheritdoc />
    public async Task<ActionExecutionResult> ExecuteAsync(
        ActionBackendInvocation invocation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);

        var hostRequest = ActionExecutionRuntimeInputMapper.WithRuntimeInput(
            invocation.Request,
            invocation.RuntimeInput);
        var prepared = await ActionBindingDispatch
            .ResolveIfNeededAsync(hostRequest, _bindingResolver, cancellationToken)
            .ConfigureAwait(false);
        if (prepared.Failure is not null)
        {
            return prepared.Failure;
        }

        var request = WithRecommendedDeadline(
            prepared.Request,
            invocation.Registration?.Entry.ExecutionContract?.Resources);
        return await _client.ExecuteAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>作者のタイムアウトから期限を付ける。既に期限があれば、早いほうを使う。</summary>
    /// <remarks>
    /// Action タイムアウトのコード絶対天井を超える値は、天井まで下げる。上限の無い値をそのまま期限にすると、待ちのタイマーに設定できず例外になるため。
    /// </remarks>
    private ActionExecutionRequest WithRecommendedDeadline(
        ActionExecutionRequest request,
        ActionResourceRecommendation? recommendation)
    {
        if (recommendation?.TimeoutSeconds is not { } timeoutSeconds)
        {
            return request;
        }

        var recommended = _timeProvider.GetUtcNow()
            .AddSeconds(Math.Min(timeoutSeconds, TenantLimitCatalog.MaxSandboxTimeoutSeconds));
        return request.Deadline is { } existing && existing <= recommended
            ? request
            : request with { Deadline = recommended };
    }
}
