namespace Statevia.Core.Application.Contracts.Persistence;

/// <summary>
/// ReadCommitted / ReadOnly の定型トランザクション実行。
/// </summary>
public interface ICoreTransactionExecutor
{
    /// <summary>ReadCommitted で 1 トランザクションを実行し、成功時にコミットする。</summary>
    /// <param name="work">ユニットオブワークとキャンセル トークンを受け取って実行する処理。</param>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>コミットが終わると完了するタスク。</returns>
    Task ExecuteReadCommittedAsync(
        Func<ICoreUnitOfWork, CancellationToken, Task> work,
        CancellationToken cancellationToken = default);

    /// <summary>ReadCommitted で 1 トランザクションを実行し、結果を返す。</summary>
    /// <typeparam name="T">処理の結果の型。</typeparam>
    /// <param name="work">ユニットオブワークとキャンセル トークンを受け取って実行する処理。</param>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns><paramref name="work"/> の結果を返すタスク。コミットしてから完了する。</returns>
    Task<T> ExecuteReadCommittedAsync<T>(
        Func<ICoreUnitOfWork, CancellationToken, Task<T>> work,
        CancellationToken cancellationToken = default);

    /// <summary>トランザクションを開かずに、それだけで完結する 1 文の書き込みを実行し、結果を返す。</summary>
    /// <remarks>
    /// 開始とコミットの往復を省くために使う。複数の文で書くと途中までの書き込みが残るので、2 文以上を書く処理には使わない（書けなかった理由を続けて読むのはよい）。
    /// 追跡中の変更は保存しない。
    /// </remarks>
    /// <typeparam name="T">処理の結果の型。</typeparam>
    /// <param name="work">ユニットオブワークとキャンセル トークンを受け取って実行する処理。</param>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns><paramref name="work"/> の結果を返すタスク。</returns>
    Task<T> ExecuteSingleStatementAsync<T>(
        Func<ICoreUnitOfWork, CancellationToken, Task<T>> work,
        CancellationToken cancellationToken = default);

    /// <summary>トランザクションなしの短命 UoW で読み取りのみ実行する。</summary>
    /// <param name="work">ユニットオブワークとキャンセル トークンを受け取って実行する処理。</param>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns><paramref name="work"/> が終わると完了するタスク。</returns>
    Task ExecuteReadOnlyAsync(
        Func<ICoreUnitOfWork, CancellationToken, Task> work,
        CancellationToken cancellationToken = default);

    /// <summary>トランザクションなしの短命 UoW で読み取りのみ実行し、結果を返す。</summary>
    /// <typeparam name="T">処理の結果の型。</typeparam>
    /// <param name="work">ユニットオブワークとキャンセル トークンを受け取って実行する処理。</param>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns><paramref name="work"/> の結果を返すタスク。</returns>
    Task<T> ExecuteReadOnlyAsync<T>(
        Func<ICoreUnitOfWork, CancellationToken, Task<T>> work,
        CancellationToken cancellationToken = default);
}
