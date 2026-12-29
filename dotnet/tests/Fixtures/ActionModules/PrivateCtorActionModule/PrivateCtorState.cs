using Statevia.Core.Engine.Abstractions;

namespace Statevia.Tests.Fixtures.ActionModules.PrivateCtorActionModule;

/// <summary>公開のコンストラクタが無く、起動口として登録できないテスト state。</summary>
#pragma warning disable S3453 // テスト用: 公開コンストラクタの無い起動口を再現する
public sealed class PrivateCtorState : IState<object?, object?>
#pragma warning restore S3453
{
    private PrivateCtorState()
    {
    }

    /// <inheritdoc />
    public Task<object?> ExecuteAsync(StateContext ctx, object? input, CancellationToken ct) =>
        Task.FromResult(input);
}
