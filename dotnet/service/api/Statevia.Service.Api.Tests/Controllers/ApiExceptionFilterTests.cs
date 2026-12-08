using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Statevia.Core.Application.Contracts.Limits;
using Statevia.Infrastructure.Persistence;
using Statevia.Runtime.Observability;
using Statevia.Service.Api.Application.Actions.Versioning;
using Statevia.Service.Api.Contracts;
using Statevia.Service.Api.Hosting;
using Statevia.Service.Api.Tests.Infrastructure;

namespace Statevia.Service.Api.Tests.Controllers;

public sealed class ApiExceptionFilterTests
{
    private static ApiExceptionFilter CreateFilter(IUnexpectedExceptionReporter? reporter = null) =>
        new(
            NullLogger<ApiExceptionFilter>.Instance,
            reporter ?? NullUnexpectedExceptionReporter.Instance,
            NullTenantContextAccessor.Instance);

    private static ExceptionContext CreateContext(DefaultHttpContext http, Exception ex)
    {
        var actionContext = new Microsoft.AspNetCore.Mvc.ActionContext(http, new Microsoft.AspNetCore.Routing.RouteData(), new Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor());
        var context = new ExceptionContext(actionContext, []);
        context.Exception = ex;
        return context;
    }

    /// <summary>
    /// NotFoundExceptionを404のエラーレスポンスに変換する。
    /// </summary>
    [Fact]
    public void OnException_MapsNotFoundExceptionTo404()
    {
        // Arrange
        var http = new DefaultHttpContext();
        var filter = CreateFilter();
        var ctx = CreateContext(http, new NotFoundException("missing"));

        // Act
        filter.OnException(ctx);

        // Assert
        Assert.True(ctx.ExceptionHandled);
        var result = Assert.IsType<ObjectResult>(ctx.Result);
        Assert.Equal(StatusCodes.Status404NotFound, result.StatusCode);
        var payload = Assert.IsType<ErrorResponse>(result.Value);
        Assert.Equal("NOT_FOUND", payload.Error.Code);
    }

    /// <summary>
    /// ArgumentExceptionを422の検証エラーとして返す。
    /// </summary>
    [Fact]
    public void OnException_MapsArgumentExceptionTo422()
    {
        // Arrange
        var http = new DefaultHttpContext();
        var filter = CreateFilter();
        var ctx = CreateContext(http, new ArgumentException("bad arg"));

        // Act
        filter.OnException(ctx);

        // Assert
        Assert.True(ctx.ExceptionHandled);
        var result = Assert.IsType<ObjectResult>(ctx.Result);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, result.StatusCode);
        var payload = Assert.IsType<ErrorResponse>(result.Value);
        Assert.Equal("VALIDATION_ERROR", payload.Error.Code);
    }

    /// <summary>
    /// ApiValidationException を details 付き 422 として返す。
    /// </summary>
    [Fact]
    public void OnException_MapsApiValidationExceptionTo422WithDetails()
    {
        // Arrange
        var http = new DefaultHttpContext();
        var filter = CreateFilter();
        var details = new[] { new { message = "yaml invalid", field = "yaml" } };
        var ctx = CreateContext(http, new ApiValidationException("validation failed", details));

        // Act
        filter.OnException(ctx);

        // Assert
        Assert.True(ctx.ExceptionHandled);
        var result = Assert.IsType<ObjectResult>(ctx.Result);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, result.StatusCode);
        var payload = Assert.IsType<ErrorResponse>(result.Value);
        Assert.Equal("VALIDATION_ERROR", payload.Error.Code);
        Assert.NotNull(payload.Error.Details);
    }

    /// <summary>
    /// 原因の InvalidOperationException を内側に持つ ApiValidationException は、外側の型で 422 として返す。
    /// </summary>
    /// <remarks>イベント送信で当てはまる待機が 0 件のとき、Engine の例外を包んだ検証例外が 500 になった不具合の回帰。</remarks>
    [Fact]
    public void OnException_WhenApiValidationExceptionWrapsInvalidOperation_Maps422()
    {
        // Arrange
        var http = new DefaultHttpContext();
        var filter = CreateFilter();
        var cause = new InvalidOperationException("PublishEvent requires exactly one active Wait node (found 0).");
        var ctx = CreateContext(http, new ApiValidationException(cause.Message, cause));

        // Act
        filter.OnException(ctx);

        // Assert
        var result = Assert.IsType<ObjectResult>(ctx.Result);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, result.StatusCode);
        var payload = Assert.IsType<ErrorResponse>(result.Value);
        Assert.Equal("VALIDATION_ERROR", payload.Error.Code);
        Assert.Equal(cause.Message, payload.Error.Message);
    }

    /// <summary>外側が契約外の例外でも、内側の契約例外で写す。</summary>
    [Fact]
    public void OnException_WhenUnmappedExceptionWrapsNotFound_Maps404()
    {
        // Arrange
        var http = new DefaultHttpContext();
        var filter = CreateFilter();
        var ctx = CreateContext(http, new InvalidOperationException("outer", new NotFoundException("missing")));

        // Act
        filter.OnException(ctx);

        // Assert
        var result = Assert.IsType<ObjectResult>(ctx.Result);
        Assert.Equal(StatusCodes.Status404NotFound, result.StatusCode);
    }

    /// <summary>IdempotencyConflictException を 409 に写像する。</summary>
    [Fact]
    public void OnException_MapsIdempotencyConflictExceptionTo409()
    {
        // Arrange
        var http = new DefaultHttpContext();
        var filter = CreateFilter();
        var ctx = CreateContext(http, new IdempotencyConflictException());

        // Act
        filter.OnException(ctx);

        // Assert
        Assert.True(ctx.ExceptionHandled);
        var result = Assert.IsType<ObjectResult>(ctx.Result);
        Assert.Equal(StatusCodes.Status409Conflict, result.StatusCode);
        var payload = Assert.IsType<ErrorResponse>(result.Value);
        Assert.Equal("IDEMPOTENCY_KEY_CONFLICT", payload.Error.Code);
    }

    /// <summary>StateConflictException を 409 に写像する。</summary>
    [Fact]
    public void OnException_MapsStateConflictExceptionTo409()
    {
        // Arrange
        var http = new DefaultHttpContext();
        var filter = CreateFilter();
        var ctx = CreateContext(http, new StateConflictException("not deleted"));

        // Act
        filter.OnException(ctx);

        // Assert
        Assert.True(ctx.ExceptionHandled);
        var result = Assert.IsType<ObjectResult>(ctx.Result);
        Assert.Equal(StatusCodes.Status409Conflict, result.StatusCode);
        var payload = Assert.IsType<ErrorResponse>(result.Value);
        Assert.Equal("STATE_CONFLICT", payload.Error.Code);
    }

    /// <summary>パラメータ無し NotFoundException を 404 に写像する。</summary>
    [Fact]
    public void OnException_MapsDefaultNotFoundExceptionTo404()
    {
        // Arrange
        var http = new DefaultHttpContext();
        var filter = CreateFilter();
        var ctx = CreateContext(http, new NotFoundException());

        // Act
        filter.OnException(ctx);

        // Assert
        Assert.True(ctx.ExceptionHandled);
        var result = Assert.IsType<ObjectResult>(ctx.Result);
        Assert.Equal(StatusCodes.Status404NotFound, result.StatusCode);
    }

    /// <summary>DefinitionMigrationRequiredException を DEFINITION_MIGRATION_REQUIRED（422）に写像する。</summary>
    [Fact]
    public void OnException_MapsDefinitionMigrationRequiredExceptionTo422()
    {
        // Arrange
        var http = new DefaultHttpContext();
        var filter = CreateFilter();
        var ctx = CreateContext(http, new DefinitionMigrationRequiredException("recompile required"));

        // Act
        filter.OnException(ctx);

        // Assert
        Assert.True(ctx.ExceptionHandled);
        var result = Assert.IsType<ObjectResult>(ctx.Result);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, result.StatusCode);
        var payload = Assert.IsType<ErrorResponse>(result.Value);
        Assert.Equal(ApiErrorCodes.DefinitionMigrationRequired, payload.Error.Code);
    }

    /// <summary>TenantLimitExceededException を TENANT_LIMIT_EXCEEDED（422）に写像し、details にキーと上限を入れる。VALIDATION_ERROR にはしない。</summary>
    [Fact]
    public void OnException_MapsTenantLimitExceededExceptionTo422WithLimitDetails()
    {
        // Arrange
        var http = new DefaultHttpContext();
        var filter = CreateFilter();
        var ctx = CreateContext(http, new TenantLimitExceededException(TenantLimitCatalog.TenantProjects, 200));

        // Act
        filter.OnException(ctx);

        // Assert
        Assert.True(ctx.ExceptionHandled);
        var result = Assert.IsType<ObjectResult>(ctx.Result);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, result.StatusCode);
        var payload = Assert.IsType<ErrorResponse>(result.Value);
        Assert.Equal(ApiErrorCodes.TenantLimitExceeded, payload.Error.Code);
        Assert.Equal("The tenant limit 'tenant.projects' (200) has been reached.", payload.Error.Message);
        Assert.Equal(
            """{"limitKey":"tenant.projects","limit":200}""",
            System.Text.Json.JsonSerializer.Serialize(payload.Error.Details));
    }

    /// <summary>
    /// その他の例外を500の内部エラーとして返す。
    /// </summary>
    [Fact]
    public void OnException_MapsOtherExceptionTo500()
    {
        // Arrange
        var http = new DefaultHttpContext();
        var filter = CreateFilter();
        var wrapped = new Exception("outer", new InvalidOperationException("inner"));
        var ctx = CreateContext(http, wrapped);

        // Act
        filter.OnException(ctx);

        // Assert
        Assert.True(ctx.ExceptionHandled);
        var result = Assert.IsType<ObjectResult>(ctx.Result);
        Assert.Equal(StatusCodes.Status500InternalServerError, result.StatusCode);
        var payload = Assert.IsType<ErrorResponse>(result.Value);
        Assert.Equal("INTERNAL_ERROR", payload.Error.Code);
    }

    /// <summary>想定外 500 はエラー監視へ報告する。</summary>
    [Fact]
    public void OnException_WhenInternalError_ReportsUnexpectedException()
    {
        // Arrange
        var http = new DefaultHttpContext();
        http.Items[RequestLogContext.TraceIdItemKey] = "trace-500";
        http.Items[RequestLogContext.ExecutionDisplayIdItemKey] = "wf-500";
        var reporter = new RecordingUnexpectedExceptionReporter();
        var tenant = new SettableTenantContextAccessor();
        tenant.Set(TestTenantIds.T1Context);
        var filter = new ApiExceptionFilter(
            NullLogger<ApiExceptionFilter>.Instance,
            reporter,
            tenant);
        var thrown = new InvalidOperationException("boom");
        var ctx = CreateContext(http, thrown);

        // Act
        filter.OnException(ctx);

        // Assert
        var report = Assert.Single(reporter.Reports);
        Assert.Same(thrown, report.Exception);
        Assert.Equal("trace-500", report.Tags.TraceId);
        Assert.Equal(TestTenantIds.T1TenantId, report.Tags.TenantId);
        Assert.Equal("wf-500", report.Tags.ExecutionId);
        Assert.Null(report.Tags.WorkItemId);
    }

    /// <summary>Trace / Execution が欠ける 500 は空タグで報告する。</summary>
    [Fact]
    public void OnException_WhenInternalErrorWithoutContext_ReportsEmptyTags()
    {
        // Arrange
        var reporter = new RecordingUnexpectedExceptionReporter();
        var filter = CreateFilter(reporter);
        var thrown = new InvalidOperationException("boom");
        var ctx = CreateContext(new DefaultHttpContext(), thrown);

        // Act
        filter.OnException(ctx);

        // Assert
        var report = Assert.Single(reporter.Reports);
        Assert.Same(thrown, report.Exception);
        Assert.Null(report.Tags.TraceId);
        Assert.Null(report.Tags.TenantId);
        Assert.Null(report.Tags.ExecutionId);
        Assert.Null(report.Tags.WorkItemId);
    }

    /// <summary>空文字の Items はタグに載せない。</summary>
    [Fact]
    public void OnException_WhenInternalErrorHasEmptyItemStrings_OmitsTags()
    {
        // Arrange
        var http = new DefaultHttpContext();
        http.Items[RequestLogContext.TraceIdItemKey] = string.Empty;
        http.Items[RequestLogContext.ExecutionDisplayIdItemKey] = string.Empty;
        var reporter = new RecordingUnexpectedExceptionReporter();
        var filter = CreateFilter(reporter);
        var ctx = CreateContext(http, new InvalidOperationException("boom"));

        // Act
        filter.OnException(ctx);

        // Assert
        var report = Assert.Single(reporter.Reports);
        Assert.Null(report.Tags.TraceId);
        Assert.Null(report.Tags.ExecutionId);
    }

    /// <summary>契約上の 4xx はエラー監視へ送らない。</summary>
    [Fact]
    public void OnException_WhenNotFound_DoesNotReport()
    {
        // Arrange
        var reporter = new RecordingUnexpectedExceptionReporter();
        var filter = CreateFilter(reporter);
        var ctx = CreateContext(new DefaultHttpContext(), new NotFoundException("missing"));

        // Act
        filter.OnException(ctx);

        // Assert
        Assert.Empty(reporter.Reports);
    }

    /// <summary>
    /// テナント上限による作成の拒否は、テナント・操作した Principal・キー・上限を Warning（10102）で 1 件だけ残し、エラー監視へは送らない。
    /// </summary>
    [Fact]
    public void OnException_WhenTenantLimitExceeded_LogsWarningWithTenantAndActor()
    {
        // Arrange
        var principalId = Guid.Parse("00000000-0000-4000-8000-0000000000c1");
        var tenant = new SettableTenantContextAccessor();
        tenant.Set(TestTenantIds.T1Context with { PrincipalId = principalId });
        var logger = new ListLogger();
        var reporter = new RecordingUnexpectedExceptionReporter();
        var filter = new ApiExceptionFilter(logger, reporter, tenant);
        var ctx = CreateContext(
            new DefaultHttpContext(),
            new TenantLimitExceededException(TenantLimitCatalog.TenantDefinitions, 2000));

        // Act
        filter.OnException(ctx);

        // Assert
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(10102, entry.EventId);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Equal(
            $"Tenant limit reached, creation rejected: TenantId={TestTenantIds.T1TenantId} ActorPrincipalId={principalId} LimitKey=tenant.definitions Limit=2000",
            entry.Message);
        Assert.Empty(reporter.Reports);
    }

    /// <summary>入力の誤り（VALIDATION_ERROR）では、上限の拒否のログを出さない。</summary>
    [Fact]
    public void OnException_WhenValidationError_DoesNotLogTenantLimit()
    {
        // Arrange
        var logger = new ListLogger();
        var filter = new ApiExceptionFilter(logger, new RecordingUnexpectedExceptionReporter(), new SettableTenantContextAccessor());
        var ctx = CreateContext(new DefaultHttpContext(), new ArgumentException("bad input"));

        // Act
        filter.OnException(ctx);

        // Assert
        Assert.Empty(logger.Entries);
    }

    private sealed record LogEntry(int EventId, LogLevel Level, string Message);

    private sealed class ListLogger : ILogger<ApiExceptionFilter>
    {
        public List<LogEntry> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add(new LogEntry(eventId.Id, logLevel, formatter(state, exception)));
    }
}
