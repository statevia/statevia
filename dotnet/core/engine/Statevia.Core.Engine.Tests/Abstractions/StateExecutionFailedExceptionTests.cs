using Statevia.Core.Engine.Abstractions;
using Xunit;

namespace Statevia.Core.Engine.Tests.Abstractions;

/// <summary>
/// <see cref="StateExecutionFailedException"/> の各コンストラクターが、Node に残す失敗理由を正しく持つことを検証する。
/// </summary>
public sealed class StateExecutionFailedExceptionTests
{
    /// <summary>理由を指定しないと、失敗理由は汎用の action.failed になる。</summary>
    [Fact]
    public void Constructor_NoArguments_UsesGenericFailure()
    {
        // Act
        var exception = new StateExecutionFailedException();

        // Assert
        Assert.Same(NodeFailure.Generic, exception.Failure);
    }

    /// <summary>本文だけを指定すると、本文は例外に残り、失敗理由は汎用の action.failed になる。</summary>
    [Fact]
    public void Constructor_MessageOnly_KeepsMessageAndUsesGenericFailure()
    {
        // Act
        var exception = new StateExecutionFailedException("internal detail");

        // Assert
        Assert.Equal("internal detail", exception.Message);
        Assert.Same(NodeFailure.Generic, exception.Failure);
    }

    /// <summary>本文と原因を指定すると、両方が例外に残り、失敗理由は汎用の action.failed になる。</summary>
    [Fact]
    public void Constructor_MessageAndInner_KeepsInnerAndUsesGenericFailure()
    {
        // Arrange
        var inner = new InvalidOperationException("cause");

        // Act
        var exception = new StateExecutionFailedException("internal detail", inner);

        // Assert
        Assert.Same(inner, exception.InnerException);
        Assert.Same(NodeFailure.Generic, exception.Failure);
    }

    /// <summary>失敗理由を指定すると、その理由を持ち、本文はコードだけを含む。</summary>
    [Fact]
    public void Constructor_Failure_KeepsFailureAndMessageHasOnlyCode()
    {
        // Arrange
        var failure = new NodeFailure("action.timeout", new Dictionary<string, string>(StringComparer.Ordinal));
        var inner = new TimeoutException("Host=db;Password=s3cr3t");

        // Act
        var exception = new StateExecutionFailedException(failure, inner);

        // Assert
        Assert.Same(failure, exception.Failure);
        Assert.Same(inner, exception.InnerException);
        Assert.Contains("action.timeout", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Password", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>失敗理由に null を渡すと ArgumentNullException になる。</summary>
    [Fact]
    public void Constructor_NullFailure_Throws()
    {
        // Act & Assert
        Assert.Throws<ArgumentNullException>(() => new StateExecutionFailedException((NodeFailure)null!));
    }

    /// <summary>コードが空白の失敗理由を渡すと ArgumentException になる。</summary>
    [Fact]
    public void Constructor_BlankCode_Throws()
    {
        // Arrange
        var failure = new NodeFailure(" ", new Dictionary<string, string>(StringComparer.Ordinal));

        // Act & Assert
        Assert.Throws<ArgumentException>(() => new StateExecutionFailedException(failure));
    }
}
