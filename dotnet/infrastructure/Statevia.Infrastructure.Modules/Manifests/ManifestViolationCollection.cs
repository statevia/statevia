using System.Collections.ObjectModel;

namespace Statevia.Infrastructure.Modules.Manifests;

/// <summary>読み取り中に見つけた違反の入れ物。上限を超えた分は持たない。</summary>
/// <remarks>違反だらけのファイルで、メモリとログが膨らむのを防ぐ。違反が 1 つでもあれば拒否するので、上限で切っても判定は変わらない。</remarks>
internal sealed class ManifestViolationCollection : Collection<ModuleManifestViolation>
{
    /// <summary>持つ違反の数の上限。作者が一度に直す量として足りる数にする。</summary>
    public const int MaxCount = 20;

    /// <summary>上限に達したか。達した後に見つけた違反は捨てるので、読み取りを打ち切ってよい。</summary>
    public bool IsFull => Count >= MaxCount;

    /// <inheritdoc />
    protected override void InsertItem(int index, ModuleManifestViolation item)
    {
        if (!IsFull)
        {
            base.InsertItem(index, item);
        }
    }
}
