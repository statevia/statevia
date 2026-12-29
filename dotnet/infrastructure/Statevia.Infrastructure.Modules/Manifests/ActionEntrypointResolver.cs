using Statevia.Core.Actions.Abstractions.Catalog;
using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Execution;
using System.Reflection;

namespace Statevia.Infrastructure.Modules.Manifests;

/// <summary>1 つの Module の起動口を load し、型の契約を確かめて、実行器のファクトリを返す。</summary>
/// <remarks>
/// <para>
/// 確かめるときは型の情報だけを見る。Module のコンストラクタも <c>ExecuteAsync</c> も呼ばず、ホストの DI も渡さない。
/// Module のコードが動くのは、Policy が決めた Execution Mode で Action を実行するときだけになる。
/// </para>
/// <para>
/// 契約: <see cref="IState{TInput, TOutput}"/> をちょうど 1 つ実装する具象のクラスで、公開の引数なしコンストラクタを持つ。
/// 型そのものは <c>internal</c> でもよい。
/// </para>
/// <para>
/// assembly ごとに 1 つの <see cref="ModuleAssemblyLoadContext"/> を作り、同じ assembly を指す Action で共有する。
/// load した assembly は回収できないので、Module ごとに 1 つのインスタンスを使う。複数のスレッドから同時に呼ばない。
/// </para>
/// </remarks>
/// <param name="moduleDirectory">Module ディレクトリのパス。</param>
public sealed class ActionEntrypointResolver(string moduleDirectory)
{
    private static readonly MethodInfo CreateExecutorMethod =
        ((Func<ConstructorInfo, IStateExecutor>)CreateExecutor<object, object>).Method.GetGenericMethodDefinition();

    private readonly string _moduleDirectory = Path.GetFullPath(moduleDirectory);
    private readonly Dictionary<string, Assembly> _assemblies = new(StringComparer.Ordinal);

    /// <summary>起動口を確かめる。</summary>
    /// <param name="entrypoint">Manifest に書かれた起動口。</param>
    /// <returns>実行器のファクトリ、または登録しない理由。契約の違反と load の失敗は例外にしない。</returns>
    public ActionEntrypointResolution Resolve(ActionEntrypoint? entrypoint) =>
        entrypoint is DotnetActionEntrypoint dotnet
            ? ResolveDotnet(dotnet)
            : ActionEntrypointResolution.Rejected(ActionEntrypointRejection.UnsupportedRuntime);

    private ActionEntrypointResolution ResolveDotnet(DotnetActionEntrypoint entrypoint)
    {
        if (!ModuleRelativePath.IsValid(entrypoint.Assembly))
        {
            return ActionEntrypointResolution.Rejected(ActionEntrypointRejection.AssemblyOutsideModule);
        }

        if (!ManifestTextRules.IsTypeName(entrypoint.Type))
        {
            return ActionEntrypointResolution.Rejected(ActionEntrypointRejection.InvalidTypeName);
        }

        var assemblyPath = Path.GetFullPath(Path.Combine(_moduleDirectory, entrypoint.Assembly));
        if (!File.Exists(assemblyPath))
        {
            return ActionEntrypointResolution.Rejected(ActionEntrypointRejection.AssemblyNotFound);
        }

        Assembly assembly;
        try
        {
            assembly = LoadAssembly(assemblyPath);
        }
        catch (Exception ex) when (IsLoadFailure(ex))
        {
            return ActionEntrypointResolution.Rejected(ActionEntrypointRejection.AssemblyLoadFailed, ex);
        }

        try
        {
            // 別の assembly へ転送された型は、Manifest が指す assembly の型ではないので受け付けない。
            return assembly.GetType(entrypoint.Type, throwOnError: false) is { } type && type.Assembly == assembly
                ? ResolveType(type)
                : ActionEntrypointResolution.Rejected(ActionEntrypointRejection.TypeNotFound);
        }
        catch (Exception ex) when (IsLoadFailure(ex))
        {
            return ActionEntrypointResolution.Rejected(ActionEntrypointRejection.TypeLoadFailed, ex);
        }
    }

    private Assembly LoadAssembly(string assemblyPath)
    {
        if (!_assemblies.TryGetValue(assemblyPath, out var assembly))
        {
            assembly = new ModuleAssemblyLoadContext(assemblyPath).LoadFromAssemblyPath(assemblyPath);
            _assemblies[assemblyPath] = assembly;
        }

        return assembly;
    }

    private static ActionEntrypointResolution ResolveType(Type type)
    {
        if (type is not { IsClass: true, IsAbstract: false, ContainsGenericParameters: false })
        {
            return ActionEntrypointResolution.Rejected(ActionEntrypointRejection.NotConcreteClass);
        }

        var stateContracts = type.GetInterfaces()
            .Where(contract => contract.IsGenericType && contract.GetGenericTypeDefinition() == typeof(IState<,>))
            .ToList();
        if (stateContracts is not [var stateContract])
        {
            return ActionEntrypointResolution.Rejected(ActionEntrypointRejection.StateContractMismatch);
        }

        if (type.GetConstructor(Type.EmptyTypes) is not { } constructor)
        {
            return ActionEntrypointResolution.Rejected(ActionEntrypointRejection.MissingPublicConstructor);
        }

        var createExecutor = CreateExecutorMethod
            .MakeGenericMethod(stateContract.GetGenericArguments())
            .CreateDelegate<Func<ConstructorInfo, IStateExecutor>>();
        return ActionEntrypointResolution.Resolved(_ => createExecutor(constructor));
    }

    private static DefaultStateExecutor CreateExecutor<TInput, TOutput>(ConstructorInfo constructor)
    {
        // コンストラクタの例外は包まずに投げ、new で生成したときと同じ失敗にする。
        var state = constructor.Invoke(BindingFlags.DoNotWrapExceptions, binder: null, parameters: null, culture: null);
        return DefaultStateExecutor.Create((IState<TInput, TOutput>)state);
    }

    private static bool IsLoadFailure(Exception exception) =>
        exception is IOException
            or UnauthorizedAccessException
            or BadImageFormatException
            or TypeLoadException
            or ArgumentException
            or InvalidOperationException
            or NotSupportedException;
}
