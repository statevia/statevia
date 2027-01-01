using System.Reflection;
using Statevia.Core.Engine.Abstractions;

namespace Statevia.Service.Api.Scenario.Tests.Infrastructure;

/// <summary>Fork 展開のハンドラの登録だけを無視する Engine の代理。</summary>
/// <remarks>
/// ハンドラが無い Engine は、並列分岐の枝を 1 つの Execution の中で動かす。製品の Host が切り替わる前に、
/// 複数の待機を持つ実行を Host が正しく扱えるかを確かめるために使う。切り替えたら、この代理は要らない。
/// </remarks>
public class LogicalForkEngineProxy : DispatchProxy
{
    private IExecutionEngine _inner = null!;

    /// <summary>代理を作る。</summary>
    /// <param name="inner">本物の Engine。</param>
    /// <returns>代理。</returns>
    public static IExecutionEngine Wrap(IExecutionEngine inner)
    {
        var proxy = Create<IExecutionEngine, LogicalForkEngineProxy>();
        ((LogicalForkEngineProxy)(object)proxy)._inner = inner;
        return proxy;
    }

    /// <inheritdoc />
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        return targetMethod.Name == nameof(IExecutionEngine.SetForkExpansionHandler)
            ? null
            : targetMethod.Invoke(_inner, BindingFlags.DoNotWrapExceptions, binder: null, args, culture: null);
    }
}
