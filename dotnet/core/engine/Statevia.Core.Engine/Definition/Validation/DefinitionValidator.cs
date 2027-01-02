namespace Statevia.Core.Engine.Definition.Validation;

/// <summary>
/// <see cref="IValidationRule"/> 列をフェーズ順に実行するオーケストレータ。
/// Structural（旧 Level1）→ Reachability（旧 Level2）→ ForkRegion の順。先行フェーズ失敗時は後続をスキップする。
/// </summary>
/// <remarks>1 回の検証で返す指摘は <see cref="MaxIssues"/> 件まで。超えたら収集を打ち切り、末尾に <see cref="TruncationNotice"/> を足す。</remarks>
public static class DefinitionValidator
{
    /// <summary>1 回の検証で返すエラーの件数の上限（100 件）。</summary>
    /// <remarks>
    /// <para>人が一度に読んで直せる件数として十分で、名前の上限（256 文字）いっぱいのエラーが並んでも応答は数百 KB に収まる。</para>
    /// <para>Action の input schema の検証も同じ値を使う。</para>
    /// </remarks>
    public const int MaxIssues = 100;

    /// <summary>1 つの Fork が持てる枝の数の上限（64 本）。</summary>
    /// <remarks>
    /// <para>Engine は 1 つの実行の枝をすべて同じプロセスで動かすので、1 つの実行がプロセスを独占しないように制限する。64 は、性能を計測している最大の枝の数に合わせた値。</para>
    /// <para>入れ子の Fork は、Fork ごとに別々に数える。</para>
    /// <para>Studio のエディタ（<c>validateGraphDocument.ts</c> の <c>MAX_FORK_BRANCHES</c>）も同じ値を使うので、変えるときは両方を直す。</para>
    /// </remarks>
    public const int MaxForkBranches = 64;

    /// <summary>エラーが <see cref="MaxIssues"/> 件を超え、残りを省いたことを知らせる指摘。</summary>
    /// <remarks>件数の上限とは別に、一覧の末尾に 1 件だけ足す。</remarks>
    public static ValidationIssue TruncationNotice { get; } = new(
        "Validation.TooManyErrors",
        $"Too many validation errors. Only the first {MaxIssues} are listed; fix them and validate again.");

    /// <summary>
    /// ワークフロー定義を検証し、エラー一覧を返します。
    /// </summary>
    /// <param name="definition">検証対象。</param>
    /// <returns>指摘付きの検証結果。</returns>
    public static ValidationResult Validate(WorkflowDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return ValidationPipeline.Run(definition, onlyPhase: null);
    }
}
