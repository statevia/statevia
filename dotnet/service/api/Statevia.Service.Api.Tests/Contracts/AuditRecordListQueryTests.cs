using System.ComponentModel.DataAnnotations;
using System.Reflection;
using Statevia.Core.Application.Contracts.Auditing;
using Statevia.Service.Api.Contracts;

namespace Statevia.Service.Api.Tests.Contracts;

/// <summary>監査記録の一覧のクエリの検証と、絞り込み条件・ページへの変換を確かめる。</summary>
public sealed class AuditRecordListQueryTests
{
    private static List<ValidationResult> Validate(object query)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(query, new ValidationContext(query), results, validateAllProperties: true);
        return results;
    }

    /// <summary>操作名の集合は、AuditOperations の定数とちょうど一致する（定数の足し忘れを検出する）。</summary>
    [Fact]
    public void AuditOperationsAll_MatchesAllConstants()
    {
        // Arrange
        var constants = typeof(AuditOperations)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field is { IsLiteral: true, IsInitOnly: false } && field.FieldType == typeof(string))
            .Select(field => (string)field.GetRawConstantValue()!)
            .ToHashSet(StringComparer.Ordinal);

        // Act
        var all = AuditOperations.All;

        // Assert
        Assert.True(constants.SetEquals(all));
    }

    /// <summary>limit だけのクエリは検証を通り、絞り込みの無い条件と先頭のページになる。</summary>
    [Fact]
    public void Validate_WhenOnlyLimit_HasNoErrorsAndEmptyFilter()
    {
        // Arrange
        var query = new AuditRecordListQuery { Limit = 50 };

        // Act
        var results = Validate(query);
        var filter = query.ToFilter();
        var page = query.ToPageQuery();

        // Assert
        Assert.Empty(results);
        Assert.Empty(filter.Operations);
        Assert.Null(filter.ActorId);
        Assert.Null(filter.OccurredFrom);
        Assert.Equal(0, page.Offset);
        Assert.Equal(50, page.Limit);
    }

    /// <summary>limit が無いクエリは limit のエラーになる。</summary>
    [Fact]
    public void Validate_WhenLimitMissing_ReturnsLimitError()
    {
        // Arrange
        var query = new AuditRecordListQuery();

        // Act
        var error = Assert.Single(Validate(query));

        // Assert
        Assert.Contains(nameof(AuditRecordListQuery.Limit), error.MemberNames);
    }

    /// <summary>閉じた一覧にある操作名は通り、重複と空白は除いて条件に写る。</summary>
    [Fact]
    public void Validate_WhenOperationsAreKnown_NormalizesIntoFilter()
    {
        // Arrange
        var query = new AuditRecordListQuery
        {
            Limit = 10,
            Operation = [AuditOperations.ApiKeyIssued, " ", $" {AuditOperations.ApiKeyIssued} ", AuditOperations.UserCreated],
        };

        // Act
        var results = Validate(query);
        var filter = query.ToFilter();

        // Assert
        Assert.Empty(results);
        Assert.Equal([AuditOperations.ApiKeyIssued, AuditOperations.UserCreated], filter.Operations);
    }

    /// <summary>閉じた一覧に無い操作名は、黙って 0 件にせず operation のエラーになる。大文字小文字を区別する。</summary>
    [Theory]
    [InlineData("api_key.created")]
    [InlineData("API_KEY.ISSUED")]
    public void Validate_WhenOperationIsUnknown_ReturnsOperationError(string operation)
    {
        // Arrange
        var query = new AuditRecordListQuery { Limit = 10, Operation = [operation] };

        // Act
        var error = Assert.Single(Validate(query));

        // Assert
        Assert.Contains(nameof(AuditRecordListQuery.Operation), error.MemberNames);
        Assert.Equal($"operation has unknown values: {operation}", error.ErrorMessage);
    }

    /// <summary>操作名が上限を超えると operation のエラーになる。</summary>
    [Fact]
    public void Validate_WhenTooManyOperations_ReturnsOperationError()
    {
        // Arrange
        var operations = Enumerable.Range(0, AuditRecordListQuery.MaxOperations + 1).Select(index => $"unknown.{index}").ToArray();
        var query = new AuditRecordListQuery { Limit = 10, Operation = operations };

        // Act
        var results = Validate(query);

        // Assert
        Assert.Contains(results, result => result.ErrorMessage == $"operation must be at most {AuditRecordListQuery.MaxOperations} values");
    }

    /// <summary>列の最大長を超える文字列の絞り込みは、その項目のエラーになる。</summary>
    [Fact]
    public void Validate_WhenStringFiltersTooLong_ReturnsLengthErrors()
    {
        // Arrange
        var query = new AuditRecordListQuery
        {
            Limit = 10,
            ActorId = new string('a', AuditRecordListQuery.MaxActorIdLength + 1),
            TargetKind = new string('k', AuditRecordListQuery.MaxTargetKindLength + 1),
            TargetId = new string('t', AuditRecordListQuery.MaxTargetIdLength + 1),
            CorrelationId = new string('c', AuditRecordListQuery.MaxCorrelationIdLength + 1),
        };

        // Act
        var memberNames = Validate(query).SelectMany(result => result.MemberNames).ToList();

        // Assert
        Assert.Equal(
            [nameof(AuditRecordListQuery.ActorId), nameof(AuditRecordListQuery.TargetKind), nameof(AuditRecordListQuery.TargetId), nameof(AuditRecordListQuery.CorrelationId)],
            memberNames);
    }

    /// <summary>発生日時の下限が上限以上なら occurredFrom のエラーになる。</summary>
    [Fact]
    public void Validate_WhenOccurredFromNotEarlier_ReturnsRangeError()
    {
        // Arrange
        var query = new AuditRecordListQuery { Limit = 10, OccurredFrom = "2026-12-04T00:00:00Z", OccurredTo = "2026-12-04T09:00:00+09:00" };

        // Act
        var error = Assert.Single(Validate(query));

        // Assert
        Assert.Contains(nameof(AuditRecordListQuery.OccurredFrom), error.MemberNames);
        Assert.Equal("occurredFrom must be earlier than occurredTo", error.ErrorMessage);
    }

    /// <summary>タイムゾーンの無い発生日時は occurredTo のエラーになる。</summary>
    [Fact]
    public void Validate_WhenOccurredToHasNoZone_ReturnsFormatError()
    {
        // Arrange
        var query = new AuditRecordListQuery { Limit = 10, OccurredTo = "2026-12-04T00:00:00" };

        // Act
        var error = Assert.Single(Validate(query));

        // Assert
        Assert.Contains(nameof(AuditRecordListQuery.OccurredTo), error.MemberNames);
    }

    /// <summary>検証を通った値は、前後の空白を除き、日時を UTC に直して条件に写る。空の GUID の Project は絞らない。</summary>
    [Fact]
    public void ToFilter_WhenValuesGiven_MapsNormalizedValues()
    {
        // Arrange
        var projectId = Guid.NewGuid();
        var query = new AuditRecordListQuery
        {
            Limit = 20,
            Offset = 40,
            ActorId = " actor ",
            TargetKind = "api_key",
            TargetId = "  ",
            ProjectId = projectId,
            CorrelationId = "trace-1",
            OccurredFrom = "2026-12-04T09:00:00+09:00",
            OccurredTo = "2026-12-05T00:00:00Z",
        };

        // Act
        var filter = query.ToFilter();
        var page = query.ToPageQuery();
        var emptyProjectFilter = new AuditRecordListQuery { Limit = 1, ProjectId = Guid.Empty }.ToFilter();

        // Assert
        Assert.Equal("actor", filter.ActorId);
        Assert.Equal("api_key", filter.TargetKind);
        Assert.Null(filter.TargetId);
        Assert.Equal(projectId, filter.ProjectId);
        Assert.Equal("trace-1", filter.CorrelationId);
        Assert.Equal(new DateTime(2026, 12, 4, 0, 0, 0, DateTimeKind.Utc), filter.OccurredFrom);
        Assert.Equal(new DateTime(2026, 12, 5, 0, 0, 0, DateTimeKind.Utc), filter.OccurredTo);
        Assert.Equal(40, page.Offset);
        Assert.Null(emptyProjectFilter.ProjectId);
    }
}
