using Statevia.Core.Engine.Abstractions;

namespace Statevia.Tests.Fixtures.ActionModules.MalformedActionModule;

/// <summary>一部の Action だけに違反がある Module の、登録できる起動口。入力をそのまま返す。</summary>
internal sealed class PassThroughState : IState<object?, object?>
{
    /// <inheritdoc />
    public Task<object?> ExecuteAsync(StateContext ctx, object? input, CancellationToken ct) =>
        Task.FromResult(input);
}
