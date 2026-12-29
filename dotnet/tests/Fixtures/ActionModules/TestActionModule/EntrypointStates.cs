using Statevia.Core.Engine.Abstractions;

namespace Statevia.Tests.Fixtures.ActionModules.TestActionModule;

/// <summary>生成された回数を <see cref="AppContext"/> に残し、出力に自分の assembly を返すテスト state。</summary>
/// <remarks>隔離した ALC の中の型はテストから直接見えないので、プロセス全体で共有される場所に回数を残す。</remarks>
internal sealed class RecordingState : IState<object?, object?>
{
    /// <summary>生成された回数を残すキー。</summary>
    public const string ConstructionCountKey = "Statevia.Tests.RecordingState.ConstructionCount";

    /// <summary>生成された回数を 1 つ増やす。</summary>
    public RecordingState() =>
        AppContext.SetData(ConstructionCountKey, (AppContext.GetData(ConstructionCountKey) as int? ?? 0) + 1);

    /// <inheritdoc />
    public Task<object?> ExecuteAsync(StateContext ctx, object? input, CancellationToken ct) =>
        Task.FromResult<object?>(GetType().Assembly);
}

/// <summary>出力に自分の assembly を返す、型付きのテスト state。</summary>
public sealed class TypedState : IState<string, object>
{
    /// <inheritdoc />
    public Task<object> ExecuteAsync(StateContext ctx, string input, CancellationToken ct) =>
        Task.FromResult<object>(GetType().Assembly);
}

/// <summary>コンストラクタが失敗するテスト state。</summary>
public sealed class ThrowingConstructorState : IState<object?, object?>
{
    /// <summary>必ず失敗する。</summary>
    /// <exception cref="InvalidOperationException">いつも投げる。</exception>
    public ThrowingConstructorState() => throw new InvalidOperationException("constructor failed");

    /// <inheritdoc />
    public Task<object?> ExecuteAsync(StateContext ctx, object? input, CancellationToken ct) =>
        Task.FromResult(input);
}

/// <summary><c>IState&lt;,&gt;</c> を実装していない型。</summary>
public sealed class NotAState
{
    /// <summary>型を空にしないための値。</summary>
    public string Description { get; } = "not a state";
}

/// <summary><c>IState&lt;,&gt;</c> を 2 つ実装した型。</summary>
public sealed class TwoContractsState : IState<string, string>, IState<int, int>
{
    /// <inheritdoc />
    public Task<string> ExecuteAsync(StateContext ctx, string input, CancellationToken ct) => Task.FromResult(input);

    /// <inheritdoc />
    public Task<int> ExecuteAsync(StateContext ctx, int input, CancellationToken ct) => Task.FromResult(input);
}

/// <summary>抽象型の state。</summary>
#pragma warning disable S1694 // テスト用: 抽象クラスの起動口を再現する
public abstract class AbstractState : IState<object?, object?>
{
    /// <inheritdoc />
    public abstract Task<object?> ExecuteAsync(StateContext ctx, object? input, CancellationToken ct);
}
#pragma warning restore S1694

/// <summary>型引数の決まっていない state。</summary>
/// <typeparam name="T">入力と出力の型。</typeparam>
public sealed class OpenGenericState<T> : IState<T, T>
{
    /// <inheritdoc />
    public Task<T> ExecuteAsync(StateContext ctx, T input, CancellationToken ct) => Task.FromResult(input);
}

/// <summary>コンストラクタが公開されていない state。</summary>
public sealed class InternalConstructorState : IState<object?, object?>
{
    internal InternalConstructorState()
    {
    }

    /// <inheritdoc />
    public Task<object?> ExecuteAsync(StateContext ctx, object? input, CancellationToken ct) =>
        Task.FromResult(input);
}
