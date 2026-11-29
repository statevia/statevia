using Statevia.Core.Actions.Abstractions.Execution;
using Statevia.Core.Engine.Abstractions;
using Statevia.Service.Api.Application.Actions.Execution;

namespace Statevia.Service.Api.Tests.Application.Actions.Execution;

/// <summary><see cref="ActionFailureMapper"/> が内部コードを公開コードの表どおりに写し、許可しない引数を捨てることを検証する。</summary>
public sealed class ActionFailureMapperTests
{
    /// <summary>表にある内部コードは、対応する公開コードになる。</summary>
    [Theory]
    [InlineData("ActionBindingRejected", "action.binding.rejected")]
    [InlineData("ActionBindingUnavailable", "action.binding.unavailable")]
    [InlineData("ActionHostNotConfigured", "action.host.not_configured")]
    [InlineData("ActionHostBusy", "action.host.busy")]
    [InlineData("ActionHostUnavailable", "action.host.unavailable")]
    [InlineData("SandboxTimeout", "action.timeout")]
    [InlineData("DeadlineExceeded", "action.timeout")]
    [InlineData("UnknownAction", "action.not_found")]
    [InlineData("ActionNotVisible", "action.not_found")]
    [InlineData("SandboxRuntimeNotConfigured", "action.sandbox.not_configured")]
    public void Map_KnownCode_ReturnsPublicCode(string internalCode, string publicCode)
    {
        // Arrange
        var result = Failure(internalCode);

        // Act
        var failure = ActionFailureMapper.Map(result);

        // Assert
        Assert.Equal(publicCode, failure.Code);
        Assert.Empty(failure.Arguments);
    }

    /// <summary>表に無いコード・空・null は、引数なしの action.failed になる。</summary>
    [Theory]
    [InlineData("ActionExecutionFailed")]
    [InlineData("acme.module.custom")]
    [InlineData("")]
    [InlineData(null)]
    public void Map_UnknownCode_ReturnsGeneric(string? internalCode)
    {
        // Arrange
        var result = Failure(internalCode) with { ErrorArguments = Arguments("slot", "pageSize") };

        // Act
        var failure = ActionFailureMapper.Map(result);

        // Assert
        Assert.Equal(NodeFailure.GenericCode, failure.Code);
        Assert.Empty(failure.Arguments);
    }

    /// <summary>バインディング未解決は、解決側が分けたスロット名と参照名を引数に残し、本文は読まない。</summary>
    [Fact]
    public void Map_BindingUnavailableWithArguments_KeepsSlotAndBindingName()
    {
        // Arrange
        var result = Failure(ActionBindingDispatch.UnavailableCode) with
        {
            ErrorMessage = "Binding 'other-slot' was not found.",
            ErrorArguments = Arguments("slot", "pageSize", "bindingName", "order-page-size"),
        };

        // Act
        var failure = ActionFailureMapper.Map(result);

        // Assert
        Assert.Equal(ActionFailureMapper.BindingUnavailableCode, failure.Code);
        Assert.Equal(2, failure.Arguments.Count);
        Assert.Equal("pageSize", failure.Arguments["slot"]);
        Assert.Equal("order-page-size", failure.Arguments["bindingName"]);
    }

    /// <summary>値らしき文字列（識別子の規則に反する、または 64 文字を超える）と許可しないキーは捨てる。</summary>
    [Fact]
    public void Map_BindingUnavailableWithValueLikeArguments_DropsThem()
    {
        // Arrange
        var result = Failure(ActionBindingDispatch.UnavailableCode) with
        {
            ErrorArguments = Arguments(
                "slot", "Host=db;Password=s3cr3t",
                "bindingName", "a" + new string('b', 64),
                "value", "order-page-size"),
        };

        // Act
        var failure = ActionFailureMapper.Map(result);

        // Assert
        Assert.Equal(ActionFailureMapper.BindingUnavailableCode, failure.Code);
        Assert.Empty(failure.Arguments);
    }

    /// <summary>引数を許可しない公開コードでは、渡された引数を捨てる。</summary>
    [Fact]
    public void Map_CodeWithoutAllowedArguments_DropsArguments()
    {
        // Arrange
        var result = Failure("ActionHostBusy") with { ErrorArguments = Arguments("slot", "pageSize") };

        // Act
        var failure = ActionFailureMapper.Map(result);

        // Assert
        Assert.Equal(ActionFailureMapper.HostBusyCode, failure.Code);
        Assert.Empty(failure.Arguments);
    }

    private static ActionExecutionResult Failure(string? code) =>
        new()
        {
            Success = false,
            ErrorCode = code,
            ErrorMessage = "internal message",
        };

    private static Dictionary<string, string> Arguments(params string[] keyValues) =>
        keyValues
            .Chunk(2)
            .ToDictionary(pair => pair[0], pair => pair[1], StringComparer.Ordinal);
}
