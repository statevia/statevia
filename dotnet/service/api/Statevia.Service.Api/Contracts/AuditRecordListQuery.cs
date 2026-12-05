using Microsoft.AspNetCore.Mvc;
using Statevia.Core.Application.Contracts.Auditing;
using System.ComponentModel.DataAnnotations;

namespace Statevia.Service.Api.Contracts;

/// <summary>
/// GET /v1/admin/audit-records のクエリパラメータ（ページングと絞り込み）。並びは <c>seq</c> の降順だけで、並び替えは受けない。
/// </summary>
/// <remarks>
/// <para>
/// <c>operation</c> は繰り返しで複数を受け、どれかに一致する記録を返す。値は操作名の閉じた一覧（<see cref="AuditOperations.All"/>）の中だけを受け、
/// 一覧に無い値は 422 にする（存在しない操作名を黙って 0 件にしない）。
/// </para>
/// <para>
/// 文字列の絞り込みは <c>audit_records</c> の列と等値で比べる。列の最大長を超える値は一致しようがないので 422 にする。
/// 空と空白だけの値は絞り込まない。条件はすべて AND で効く。テナントはクエリで受けず、呼び出し元のテナントで絞る。
/// </para>
/// <para><c>occurredFrom</c>（含む）/ <c>occurredTo</c>（含まない）は ISO 8601 で <c>Z</c> かオフセットが必須。</para>
/// </remarks>
public sealed class AuditRecordListQuery : IValidatableObject
{
    /// <summary>1 回に指定できる操作名の数の上限。閉じた一覧（29 種）を一度に全部選べる数より少し多めにした。</summary>
    public const int MaxOperations = 32;

    /// <summary>Actor の ID の最大長。<c>audit_records.actor_id</c> の列長と同じ。</summary>
    public const int MaxActorIdLength = 256;

    /// <summary>対象の種類の最大長。<c>audit_records.target_kind</c> の列長と同じ。</summary>
    public const int MaxTargetKindLength = 64;

    /// <summary>対象の ID の最大長。<c>audit_records.target_id</c> の列長と同じ。</summary>
    public const int MaxTargetIdLength = 256;

    /// <summary>相関 ID の最大長。<c>audit_records.correlation_id</c> の列長と同じ。</summary>
    public const int MaxCorrelationIdLength = 256;

    /// <summary>ページサイズ（必須。1〜500）。</summary>
    [FromQuery(Name = "limit")]
    [Required(ErrorMessage = "limit is required")]
    [Range(1, 500, ErrorMessage = "limit must be at most 500")]
    public int? Limit { get; init; }

    /// <summary>オフセット（0 以上）。</summary>
    [FromQuery(Name = "offset")]
    [Range(0, int.MaxValue, ErrorMessage = "offset must be >= 0")]
    public int? Offset { get; init; }

    /// <summary>操作名（繰り返しで複数可。どれかに一致）。</summary>
    [FromQuery(Name = "operation")]
    public IReadOnlyList<string>? Operation { get; init; }

    /// <summary>Actor の ID と等しい記録だけ。</summary>
    [FromQuery(Name = "actorId")]
    public string? ActorId { get; init; }

    /// <summary>対象の種類と等しい記録だけ。</summary>
    [FromQuery(Name = "targetKind")]
    public string? TargetKind { get; init; }

    /// <summary>対象の ID と等しい記録だけ。</summary>
    [FromQuery(Name = "targetId")]
    public string? TargetId { get; init; }

    /// <summary>Project ID と等しい記録だけ。</summary>
    [FromQuery(Name = "projectId")]
    public Guid? ProjectId { get; init; }

    /// <summary>相関 ID と等しい記録だけ。</summary>
    [FromQuery(Name = "correlationId")]
    public string? CorrelationId { get; init; }

    /// <summary>発生日時の下限（含む。ISO 8601、<c>Z</c> かオフセットが必須）。</summary>
    [FromQuery(Name = "occurredFrom")]
    public string? OccurredFrom { get; init; }

    /// <summary>発生日時の上限（含まない。ISO 8601、<c>Z</c> かオフセットが必須）。</summary>
    [FromQuery(Name = "occurredTo")]
    public string? OccurredTo { get; init; }

    /// <summary>検証済みのクエリのページ指定。</summary>
    /// <returns>ページ。</returns>
    public PageQuery ToPageQuery() => new(Offset ?? 0, Limit!.Value);

    /// <summary>検証済みのクエリを絞り込み条件にする。検証を通った後に呼ぶ。</summary>
    /// <returns>絞り込み条件。</returns>
    public AuditRecordListFilter ToFilter() =>
        new(
            Operations: NormalizedOperations(),
            ActorId: ListQueryValidation.Normalize(ActorId),
            TargetKind: ListQueryValidation.Normalize(TargetKind),
            TargetId: ListQueryValidation.Normalize(TargetId),
            ProjectId: ProjectId is Guid projectId && projectId != Guid.Empty ? projectId : null,
            CorrelationId: ListQueryValidation.Normalize(CorrelationId),
            OccurredFrom: ListQueryValidation.ResolveUtc(OccurredFrom),
            OccurredTo: ListQueryValidation.ResolveUtc(OccurredTo));

    /// <inheritdoc />
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        var operations = NormalizedOperations();
        if (operations.Count > MaxOperations)
        {
            yield return new ValidationResult($"operation must be at most {MaxOperations} values", [nameof(Operation)]);
        }

        var unknownOperations = operations.Where(operation => !AuditOperations.All.Contains(operation)).ToList();
        if (unknownOperations.Count > 0)
        {
            yield return new ValidationResult(
                $"operation has unknown values: {string.Join(", ", unknownOperations)}",
                [nameof(Operation)]);
        }

        var lengthErrors = new[]
            {
                (Value: ActorId, MaxLength: MaxActorIdLength, FieldName: "actorId", MemberName: nameof(ActorId)),
                (Value: TargetKind, MaxLength: MaxTargetKindLength, FieldName: "targetKind", MemberName: nameof(TargetKind)),
                (Value: TargetId, MaxLength: MaxTargetIdLength, FieldName: "targetId", MemberName: nameof(TargetId)),
                (Value: CorrelationId, MaxLength: MaxCorrelationIdLength, FieldName: "correlationId", MemberName: nameof(CorrelationId)),
            }
            .Where(field => ListQueryValidation.Normalize(field.Value) is { } normalized && normalized.Length > field.MaxLength)
            .Select(field => new ValidationResult(
                $"{field.FieldName} must be at most {field.MaxLength} characters",
                [field.MemberName]));

        var rangeErrors = ListQueryValidation.ValidateDateTimeRange(
            new DateTimeRangeField("occurredFrom", OccurredFrom, nameof(OccurredFrom)),
            new DateTimeRangeField("occurredTo", OccurredTo, nameof(OccurredTo)));

        foreach (var error in lengthErrors.Concat(rangeErrors))
            yield return error;
    }

    private List<string> NormalizedOperations() =>
        (Operation ?? [])
            .Select(ListQueryValidation.Normalize)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToList();
}

/// <summary>監査記録の一覧の絞り込み条件。すべて AND で効き、<see langword="null"/> や空の項目は絞らない。</summary>
/// <param name="Operations">操作名。どれかに一致。空なら絞らない。</param>
/// <param name="ActorId">Actor の ID と等しい。</param>
/// <param name="TargetKind">対象の種類と等しい。</param>
/// <param name="TargetId">対象の ID と等しい。</param>
/// <param name="ProjectId">Project ID と等しい。</param>
/// <param name="CorrelationId">相関 ID と等しい。</param>
/// <param name="OccurredFrom">発生日時の下限（含む。UTC）。</param>
/// <param name="OccurredTo">発生日時の上限（含まない。UTC）。</param>
public sealed record AuditRecordListFilter(
    IReadOnlyList<string> Operations,
    string? ActorId,
    string? TargetKind,
    string? TargetId,
    Guid? ProjectId,
    string? CorrelationId,
    DateTime? OccurredFrom,
    DateTime? OccurredTo);
