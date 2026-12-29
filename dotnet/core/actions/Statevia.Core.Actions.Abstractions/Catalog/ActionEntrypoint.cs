namespace Statevia.Core.Actions.Abstractions.Catalog;

/// <summary>Action の起動口。runtime ごとに派生の型を持つ。</summary>
/// <remarks>いま使える runtime は <c>dotnet</c>（<see cref="DotnetActionEntrypoint"/>）だけ。</remarks>
/// <param name="Runtime"><c>module.yaml</c> の <c>execution.runtime</c> に書く値。</param>
public abstract record ActionEntrypoint(string Runtime);

/// <summary><c>runtime: dotnet</c> の起動口。<c>IState&lt;,&gt;</c> を実装した型を指す。</summary>
/// <param name="Assembly">Module ディレクトリからの相対パスで書いた assembly。区切りは <c>/</c>。</param>
/// <param name="Type">名前空間を含む型名。</param>
public sealed record DotnetActionEntrypoint(string Assembly, string Type) : ActionEntrypoint(RuntimeName)
{
    /// <summary><c>module.yaml</c> に書く runtime の値。</summary>
    public const string RuntimeName = "dotnet";
}
