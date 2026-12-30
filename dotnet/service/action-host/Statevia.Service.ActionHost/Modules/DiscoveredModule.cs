namespace Statevia.Service.ActionHost.Modules;

/// <summary>filesystem から発見した 1 Action Module。</summary>
/// <param name="ModuleDirectoryName">Module ディレクトリの名前。</param>
/// <param name="ModuleDirectory">Module ディレクトリの絶対パス。</param>
internal sealed record DiscoveredModule(string ModuleDirectoryName, string ModuleDirectory);
