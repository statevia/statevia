using System.Collections.ObjectModel;

namespace Statevia.Core.Engine.Definition.Validation;

/// <summary>定義の検証エラーを上限の件数まで集めるコレクション。上限を超えた分は捨て、捨てたことを <see cref="IsTruncated"/> に残す。</summary>
/// <remarks>
/// 1 件のエラーは状態名などを複製するので、件数に上限が無いと、サイズの上限に収まる小さな定義でもメモリを使い切れる。
/// 集める側のループは <see cref="IsTruncated"/> を見て早く抜ける。見落としても、ここに溜まる件数は上限を超えない。
/// </remarks>
/// <typeparam name="T">エラーの型。</typeparam>
/// <param name="maxCount">溜める件数の上限。</param>
internal sealed class BoundedErrorCollection<T>(int maxCount) : Collection<T>
{
    /// <summary>上限を超えて捨てたエラーがあるか。</summary>
    public bool IsTruncated { get; private set; }

    /// <inheritdoc />
    /// <remarks>上限に達していれば足さず、<see cref="IsTruncated"/> を立てる。</remarks>
    protected override void InsertItem(int index, T item)
    {
        if (Count >= maxCount)
        {
            IsTruncated = true;
            return;
        }

        base.InsertItem(index, item);
    }
}
