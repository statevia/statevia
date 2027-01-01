using System.Data;

namespace Statevia.Infrastructure.Persistence;

/// <summary>
/// <see cref="ICoreTransactionExecutor"/> の実装。
/// </summary>
internal sealed class CoreTransactionExecutor : ICoreTransactionExecutor
{
    private readonly ICoreUnitOfWorkFactory _unitOfWorkFactory;

    /// <summary>
    /// 新しいインスタンスを初期化する。
    /// </summary>
    /// <param name="unitOfWorkFactory">トランザクションごとにユニットオブワークを作るファクトリ。</param>
    public CoreTransactionExecutor(ICoreUnitOfWorkFactory unitOfWorkFactory) =>
        _unitOfWorkFactory = unitOfWorkFactory;

    /// <inheritdoc />
    public Task ExecuteReadCommittedAsync(
        Func<ICoreUnitOfWork, CancellationToken, Task> work,
        CancellationToken cancellationToken = default) =>
        ExecuteReadCommittedAsync(
            async (uow, ct) =>
            {
                await work(uow, ct).ConfigureAwait(false);
                return true;
            },
            cancellationToken);

    /// <inheritdoc />
    public async Task<T> ExecuteReadCommittedAsync<T>(
        Func<ICoreUnitOfWork, CancellationToken, Task<T>> work,
        CancellationToken cancellationToken = default)
    {
        await using var uow = await _unitOfWorkFactory.CreateAsync(cancellationToken).ConfigureAwait(false);
        await uow.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);

        try
        {
            var result = await work(uow, cancellationToken).ConfigureAwait(false);
            await uow.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
            return result;
        }
        catch
        {
            await uow.RollbackAsync(cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc />
    public Task<T> ExecuteSingleStatementAsync<T>(
        Func<ICoreUnitOfWork, CancellationToken, Task<T>> work,
        CancellationToken cancellationToken = default) =>
        RunWithoutTransactionAsync(work, cancellationToken);

    /// <inheritdoc />
    public Task ExecuteReadOnlyAsync(
        Func<ICoreUnitOfWork, CancellationToken, Task> work,
        CancellationToken cancellationToken = default) =>
        ExecuteReadOnlyAsync(
            async (uow, ct) =>
            {
                await work(uow, ct).ConfigureAwait(false);
                return true;
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<T> ExecuteReadOnlyAsync<T>(
        Func<ICoreUnitOfWork, CancellationToken, Task<T>> work,
        CancellationToken cancellationToken = default) =>
        RunWithoutTransactionAsync(work, cancellationToken);

    private async Task<T> RunWithoutTransactionAsync<T>(
        Func<ICoreUnitOfWork, CancellationToken, Task<T>> work,
        CancellationToken cancellationToken)
    {
        await using var uow = await _unitOfWorkFactory.CreateAsync(cancellationToken).ConfigureAwait(false);
        return await work(uow, cancellationToken).ConfigureAwait(false);
    }
}
