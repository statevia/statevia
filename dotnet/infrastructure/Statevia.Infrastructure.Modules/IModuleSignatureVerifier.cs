namespace Statevia.Infrastructure.Modules;

/// <summary>Module の detached 署名を検証し、信頼レベルを決定する。</summary>
internal interface IModuleSignatureVerifier
{
    /// <summary>
    /// Module ディレクトリの署名と、ファイル一覧と中身の一致を検証し、信頼レベルと署名メタデータを返す。
    /// </summary>
    /// <param name="moduleDirectory">Module ディレクトリの絶対パス。</param>
    /// <param name="files">Module ディレクトリの実際の中身から作ったファイル一覧。ロード記録と同じものを渡し、ファイルを 2 回読まない。</param>
    /// <returns>検証結果。検証例外時も fail-safe に <c>Untrusted</c> を返す（throw しない）。</returns>
    ModuleSignatureVerificationResult Verify(string moduleDirectory, ModuleFileList files);
}
