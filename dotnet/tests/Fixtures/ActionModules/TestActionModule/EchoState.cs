using Statevia.Core.Engine.Abstractions;

namespace Statevia.Tests.Fixtures.ActionModules.TestActionModule;

/// <summary>入力をそのまま返すテスト state。</summary>
internal sealed class EchoState : IState<object?, object?>
{
    /// <inheritdoc />
    public Task<object?> ExecuteAsync(StateContext ctx, object? input, CancellationToken ct) =>
        Task.FromResult(input);
}
