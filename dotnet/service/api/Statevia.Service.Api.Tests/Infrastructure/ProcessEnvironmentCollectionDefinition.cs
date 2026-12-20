namespace Statevia.Service.Api.Tests.Infrastructure;

/// <summary>
/// プロセスの環境変数を変えるテストクラスをまとめ、ほかのどのテストとも同時に動かさないコレクション。
/// </summary>
/// <remarks>
/// <para>環境変数はプロセス全体で共有され、起動した子プロセスにも引き継がれる。Action Host は <c>DATABASE_URL</c> などがあると起動を拒否するので、設定する側と起動する側が同時に動くと、起動する側が落ちる。</para>
/// <para><see cref="Environment.SetEnvironmentVariable(string, string?)"/> を呼ぶテストクラスには、変数の名前によらず <c>[Collection(ProcessEnvironmentCollectionDefinition.Name)]</c> を付ける。読むだけのクラスと Action Host を起動するクラスには要らない。</para>
/// <para><c>DisableParallelization = true</c> のコレクションは、並列に動くコレクションがすべて終わってから 1 つずつ動く。</para>
/// </remarks>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessEnvironmentCollectionDefinition
{
    /// <summary>コレクション名。<see cref="CollectionAttribute"/> に渡す。</summary>
    public const string Name = "ProcessEnvironment";
}
