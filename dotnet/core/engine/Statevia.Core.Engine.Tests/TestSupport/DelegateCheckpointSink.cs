using Statevia.Core.Engine.Abstractions;

namespace Statevia.Core.Engine.Tests.TestSupport;

/// <summary>受け取った Checkpoint の実行 ID を、渡された処理へ流すテスト用の渡し先。</summary>
/// <param name="onAccept">ステップごとに呼ぶ処理。</param>
internal sealed class DelegateCheckpointSink(Func<string, Task> onAccept) : ICheckpointSink
{
    /// <inheritdoc />
    public async ValueTask AcceptAsync(ExecutionRuntimeCheckpoint checkpoint, CancellationToken cancellationToken) =>
        await onAccept(checkpoint.ExecutionId);
}
