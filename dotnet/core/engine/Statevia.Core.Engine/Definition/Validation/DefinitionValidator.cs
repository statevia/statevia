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
