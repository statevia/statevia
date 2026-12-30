using System.IO.Compression;

namespace Statevia.Service.Api.Tests.Application.Actions.Modules;

/// <summary>ビルド済みのテスト用 Module（<c>test.module</c>）を、Module ディレクトリや zip の形にする。</summary>
/// <remarks>共有アセンブリはホストのものが使われるので、起動口の DLL と <c>module.yaml</c> だけを置く。</remarks>
internal static class TestModuleFiles
{
    /// <summary>テスト用 Module の Module ID と、Module ディレクトリの名前。</summary>
    public const string ModuleId = "test.module";

    /// <summary>起動口の DLL の名前。<c>module.yaml</c> の <c>assembly</c> と同じ。</summary>
    public const string AssemblyFileName = "test.module.dll";

    /// <summary>Module ディレクトリを作り、起動口の DLL と <c>module.yaml</c> を置く。</summary>
    /// <param name="parentDirectory">Module ディレクトリの親。</param>
    /// <param name="moduleDirectoryName">Module ディレクトリの名前。</param>
    /// <returns>Module ディレクトリの絶対パス。</returns>
    public static string WriteModule(string parentDirectory, string moduleDirectoryName = ModuleId)
    {
        var moduleDirectory = Path.Combine(parentDirectory, moduleDirectoryName);
        Directory.CreateDirectory(moduleDirectory);
        File.Copy(
            Path.Combine(AppContext.BaseDirectory, "TestActionModule.dll"),
            Path.Combine(moduleDirectory, AssemblyFileName),
            overwrite: true);

        // 監視のテストで、そろう前の Module を読ませないように、module.yaml を最後に置く。
        File.Copy(
            Path.Combine(AppContext.BaseDirectory, "TestActionModule.module.yaml"),
            Path.Combine(moduleDirectory, ModuleManifest.FileName),
            overwrite: true);
        return moduleDirectory;
    }

    /// <summary>配布 zip を作る。</summary>
    /// <param name="includeManifest"><see langword="false"/> なら <c>module.yaml</c> を入れない。</param>
    /// <param name="flat"><see langword="true"/> なら、Module ディレクトリを作らずにファイルを zip の直下へ置く。</param>
    /// <returns>zip のバイト列。</returns>
    public static byte[] BuildZip(bool includeManifest = true, bool flat = false)
    {
        var staging = Directory.CreateTempSubdirectory("statevia-test-module-").FullName;
        var moduleDirectory = WriteModule(staging);
        if (!includeManifest)
        {
            File.Delete(Path.Combine(moduleDirectory, ModuleManifest.FileName));
        }

        var zipPath = Path.Combine(
            Directory.CreateTempSubdirectory("statevia-test-module-").FullName, $"{ModuleId}.zip");
        ZipFile.CreateFromDirectory(flat ? moduleDirectory : staging, zipPath, CompressionLevel.Optimal, includeBaseDirectory: false);
        return File.ReadAllBytes(zipPath);
    }
}
