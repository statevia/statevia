using Statevia.Core.Engine.Abstractions;
using System.Diagnostics.CodeAnalysis;

namespace Statevia.Infrastructure.Modules.Manifests;

/// <summary><see cref="ActionEntrypointResolver"/> の結果。実行器のファクトリか、登録しない理由のどちらかを持つ。</summary>
public sealed class ActionEntrypointResolution
{
    private ActionEntrypointResolution(
        Func<IServiceProvider, IStateExecutor>? executorFactory,
        ActionEntrypointRejection? rejection,
        Exception? exception)
    {
        ExecutorFactory = executorFactory;
        Rejection = rejection;
        Exception = exception;
    }

    /// <summary>実行器のファクトリ。呼ぶたびに起動口の型を新しく生成する。登録できなければ <see langword="null"/>。</summary>
    /// <remarks>引数の <see cref="IServiceProvider"/> は使わない。Module のコードにホストの DI を渡さないため。</remarks>
    public Func<IServiceProvider, IStateExecutor>? ExecutorFactory { get; }

    /// <summary>登録しない理由。登録できるときは <see langword="null"/>。</summary>
    public ActionEntrypointRejection? Rejection { get; }

    /// <summary>理由になった例外。ログだけに使う（本文にパスが入る）。無ければ <see langword="null"/>。</summary>
    public Exception? Exception { get; }

    /// <summary>登録できるか。</summary>
    [MemberNotNullWhen(true, nameof(ExecutorFactory))]
    [MemberNotNullWhen(false, nameof(Rejection))]
    public bool IsResolved => ExecutorFactory is not null;

    /// <summary>登録できる結果を作る。</summary>
    /// <param name="executorFactory">実行器のファクトリ。</param>
    /// <returns>結果。</returns>
    internal static ActionEntrypointResolution Resolved(Func<IServiceProvider, IStateExecutor> executorFactory) =>
        new(executorFactory, null, null);

    /// <summary>登録しない結果を作る。</summary>
    /// <param name="rejection">理由。</param>
    /// <param name="exception">理由になった例外。</param>
    /// <returns>結果。</returns>
    internal static ActionEntrypointResolution Rejected(
        ActionEntrypointRejection rejection,
        Exception? exception = null) =>
        new(null, rejection, exception);
}

/// <summary>起動口を登録しない理由の種類。</summary>
public enum ActionEntrypointRejection
{
    /// <summary>起動口が無い、または使えない runtime である。</summary>
    UnsupportedRuntime,

    /// <summary>assembly のパスが Module ディレクトリの中を指していない。</summary>
    AssemblyOutsideModule,

    /// <summary>assembly のファイルが無い。</summary>
    AssemblyNotFound,

    /// <summary>assembly を load できない。</summary>
    AssemblyLoadFailed,

    /// <summary>型名の形式が正しくない（型引数を含む、長すぎるなど）。</summary>
    InvalidTypeName,

    /// <summary>型がその assembly に無い。</summary>
    TypeNotFound,

    /// <summary>型を読めない（依存する assembly が無いなど）。</summary>
    TypeLoadFailed,

    /// <summary>生成できる具象のクラスでない（抽象型、インターフェース、構造体、型引数の決まっていない型）。</summary>
    NotConcreteClass,

    /// <summary><c>IState&lt;,&gt;</c> をちょうど 1 つ実装していない。</summary>
    StateContractMismatch,

    /// <summary>公開の引数なしコンストラクタが無い。</summary>
    MissingPublicConstructor,
}
