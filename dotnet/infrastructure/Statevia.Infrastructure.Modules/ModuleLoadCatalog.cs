namespace Statevia.Infrastructure.Modules;

/// <summary>Module load 結果の読み取り専用カタログ。</summary>
internal sealed class ModuleLoadCatalog
{
    private readonly object _sync = new();
    private readonly List<ModuleLoadRecord> _records = [];

    /// <summary>登録済みレコードのスナップショットを返す。</summary>
    /// <returns>呼び出し時点のレコードのコピー。後の <see cref="Upsert"/> の影響を受けない。</returns>
    public IReadOnlyList<ModuleLoadRecord> GetRecords()
    {
        lock (_sync)
        {
            return _records.ToList();
        }
    }

    /// <summary>load 結果を追記する（同じ Module ディレクトリは上書き更新）。</summary>
    /// <param name="record">追記するレコード。</param>
    public void Upsert(ModuleLoadRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        lock (_sync)
        {
            var index = _records.FindIndex(
                existing => ModuleDirectoryEquals(existing.ModuleDirectory, record.ModuleDirectory));
            if (index >= 0)
            {
                _records[index] = record;
                return;
            }

            _records.Add(record);
        }
    }

    /// <summary>Module ディレクトリが Loaded のレコードとして存在するか。</summary>
    /// <param name="moduleDirectory">Module ディレクトリの絶対パス。大文字小文字を区別せずに比べる。</param>
    /// <returns>同じ Module ディレクトリのレコードがあり、状態が <see cref="ModuleLoadStatus.Loaded"/> なら <see langword="true"/>。</returns>
    public bool IsLoaded(string moduleDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(moduleDirectory);

        lock (_sync)
        {
            return _records.Any(
                record => ModuleDirectoryEquals(record.ModuleDirectory, moduleDirectory)
                    && record.Status == ModuleLoadStatus.Loaded);
        }
    }

    private static bool ModuleDirectoryEquals(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
