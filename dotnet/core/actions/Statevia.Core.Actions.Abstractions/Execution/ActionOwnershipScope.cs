namespace Statevia.Core.Actions.Abstractions.Execution;

/// <summary>この呼び出しを発行した Worker の所有の世代を、その Action の 1 回の非同期文脈に置く。</summary>
/// <remarks>
/// <para>世代は、実行の持ち主が替わるたびに増える。書き込み先が世代を比べられるなら、
/// 所有を失った古い Worker の遅れた書き込みを拒否する（fencing）のに使える。</para>
/// <para>Engine は所有を知らないので、<see cref="Statevia.Core.Engine.Abstractions.StateContext"/> には載せない。
/// 実行モードによらず同じ値が読める。スコープ外と、所有を持たない経路では null。破棄で直前の文脈へ戻す。</para>
/// </remarks>
public static class ActionOwnershipScope
{
    private static readonly AsyncLocal<long?> CurrentSlot = new();

    /// <summary>現在の呼び出しの所有の世代。スコープ外と、所有を持たない経路では null。</summary>
    public static long? OwnerGeneration => CurrentSlot.Value;

    /// <summary>所有の世代を現在の文脈に置き、破棄で元に戻す。</summary>
    /// <param name="ownerGeneration">この呼び出しの所有の世代。所有を持たなければ null。</param>
    /// <returns>破棄すると <see cref="OwnerGeneration"/> が戻るスコープ。</returns>
    public static IDisposable Begin(long? ownerGeneration) => new Scope(ownerGeneration);

    private sealed class Scope : IDisposable
    {
        private readonly long? _previous;
        private bool _disposed;

        public Scope(long? ownerGeneration)
        {
            _previous = CurrentSlot.Value;
            CurrentSlot.Value = ownerGeneration;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CurrentSlot.Value = _previous;
        }
    }
}
