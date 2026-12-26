using Microsoft.Extensions.Logging;

namespace Statevia.Core.Engine.Engine;

/// <summary>
/// <see cref="ExecutionEngine"/> の実行ログ用 <see cref="LoggerMessage"/> 定義（CA1848）。
/// </summary>
public sealed partial class ExecutionEngine
{
    /// <summary>
    /// ソース生成による高パフォーマンス ログ（<see cref="ExecutionEngineLogger"/> が <see cref="SafeLog"/> 内から呼び出す）。
    /// <see cref="StateContextLogger"/> の <c>ILogger.Log</c> と名前が衝突しないよう <c>ExecutionLog</c> とする。
    /// </summary>
    private static partial class ExecutionLog
    {
        [LoggerMessage(EventId = 50001, Level = LogLevel.Information, Message = "Execution started ExecutionId={ExecutionId} DefinitionName={DefinitionName} InitialState={InitialState}")]
        public static partial void ExecutionStarted(ILogger logger, string executionId, string definitionName, string initialState);

        [LoggerMessage(EventId = 50002, Level = LogLevel.Information, Message = "Execution cancel requested ExecutionId={ExecutionId}")]
        public static partial void ExecutionCancelRequested(ILogger logger, string executionId);

        [LoggerMessage(EventId = 50003, Level = LogLevel.Error, Message = "Execution run failed ExecutionId={ExecutionId} DefinitionName={DefinitionName}")]
        public static partial void ExecutionRunFailed(ILogger logger, Exception exception, string executionId, string definitionName);

        [LoggerMessage(EventId = 50004, Level = LogLevel.Information, Message = "State scheduled ExecutionId={ExecutionId} StateName={StateName} NodeId={NodeId}")]
        public static partial void StateScheduled(ILogger logger, string executionId, string stateName, string nodeId);

        [LoggerMessage(EventId = 50005, Level = LogLevel.Information, Message = "State scheduled ExecutionId={ExecutionId} StateName={StateName} NodeId={NodeId} Kind=Join")]
        public static partial void JoinStateScheduled(ILogger logger, string executionId, string stateName, string nodeId);

        [LoggerMessage(EventId = 50006, Level = LogLevel.Information, Message = "State completed ExecutionId={ExecutionId} StateName={StateName} NodeId={NodeId} Fact={Fact} ElapsedMs={ElapsedMs}")]
        public static partial void StateCompleted(ILogger logger, string executionId, string stateName, string nodeId, string fact, long elapsedMs);

        [LoggerMessage(EventId = 50007, Level = LogLevel.Information, Message = "State completed ExecutionId={ExecutionId} StateName={StateName} NodeId={NodeId} Fact={Fact}")]
        public static partial void JoinStateCompleted(ILogger logger, string executionId, string stateName, string nodeId, string fact);

        // 例外インスタンスは渡さない。渡すとプロバイダが ToString() で本文（Message）を書くため（U1: 型名とスタックだけ）。
        [LoggerMessage(EventId = 50008, Level = LogLevel.Error, Message = "State execute failed ExecutionId={ExecutionId} StateName={StateName} NodeId={NodeId} FailureCode={FailureCode} ErrorType={ErrorType} InnerErrorTypes={InnerErrorTypes} StackTrace={StackTrace}")]
        [System.Diagnostics.CodeAnalysis.SuppressMessage(
            "Major Code Smell",
            "S107:Methods should not have too many parameters",
            Justification = "LoggerMessage のテンプレートはプレースホルダごとに引数が必要。")]
        public static partial void StateExecuteFailed(ILogger logger, string executionId, string stateName, string nodeId, string failureCode, string errorType, string innerErrorTypes, string stackTrace);

        [LoggerMessage(EventId = 50009, Level = LogLevel.Information, Message = "Execution completed ExecutionId={ExecutionId} DefinitionName={DefinitionName}")]
        public static partial void ExecutionCompleted(ILogger logger, string executionId, string definitionName);

        [LoggerMessage(EventId = 50010, Level = LogLevel.Error, Message = "Execution terminal failure ExecutionId={ExecutionId} DefinitionName={DefinitionName} StateName={StateName} Fact={Fact}")]
        public static partial void ExecutionTerminalFailure(ILogger logger, string executionId, string definitionName, string stateName, string fact);

        [LoggerMessage(EventId = 50011, Level = LogLevel.Warning, Message = "Input evaluation warning ExecutionId={ExecutionId} StateName={StateName} InputKey={InputKey} Reason={Reason}")]
        public static partial void InputEvaluationWarning(ILogger logger, string executionId, string stateName, string inputKey, string reason);

        [LoggerMessage(EventId = 50012, Level = LogLevel.Warning, Message = "Condition path resolution warning ExecutionId={ExecutionId} StateName={StateName} Fact={Fact} Path={Path} Reason={Reason}")]
        public static partial void ConditionPathResolutionWarning(ILogger logger, string executionId, string stateName, string fact, string path, string reason);

        [LoggerMessage(EventId = 50013, Level = LogLevel.Error, Message = "No transition ExecutionId={ExecutionId} StateName={StateName} Fact={Fact}")]
        public static partial void NoTransition(ILogger logger, string executionId, string stateName, string fact);

        [LoggerMessage(EventId = 50014, Level = LogLevel.Warning, Message = "Node completion handler failed ExecutionId={ExecutionId}")]
        public static partial void NodeCompletedHandlerFailed(ILogger logger, Exception exception, string executionId);

        [LoggerMessage(EventId = 50015, Level = LogLevel.Information, Message = "Execution cancel suppressed transition ExecutionId={ExecutionId} DefinitionName={DefinitionName} StateName={StateName} Fact={Fact}")]
        public static partial void ExecutionCancelSuppressedTransition(ILogger logger, string executionId, string definitionName, string stateName, string fact);

        [LoggerMessage(EventId = 50016, Level = LogLevel.Information, Message = "Execution cancelled ExecutionId={ExecutionId} DefinitionName={DefinitionName} StateName={StateName} Fact={Fact}")]
        public static partial void ExecutionCancelled(ILogger logger, string executionId, string definitionName, string stateName, string fact);

        [LoggerMessage(EventId = 50017, Level = LogLevel.Error, Message = "Fork expansion handler failed ExecutionId={ExecutionId}")]
        public static partial void ForkExpansionHandlerFailed(ILogger logger, Exception exception, string executionId);

        [LoggerMessage(EventId = 50018, Level = LogLevel.Information, Message = "Execution failure suppressed transition ExecutionId={ExecutionId} DefinitionName={DefinitionName} StateName={StateName} Fact={Fact}")]
        public static partial void ExecutionFailureSuppressedTransition(ILogger logger, string executionId, string definitionName, string stateName, string fact);

        [LoggerMessage(EventId = 50019, Level = LogLevel.Error, Message = "Fork has no paired join ExecutionId={ExecutionId} DefinitionName={DefinitionName} StateName={StateName}")]
        public static partial void ForkWithoutPairedJoin(ILogger logger, string executionId, string definitionName, string stateName);

        [LoggerMessage(EventId = 50020, Level = LogLevel.Error, Message = "Join reached outside its fork branch ExecutionId={ExecutionId} DefinitionName={DefinitionName} JoinState={JoinState} ExpectedJoinState={ExpectedJoinState}")]
        public static partial void JoinReachedOutsideBranch(ILogger logger, string executionId, string definitionName, string joinState, string? expectedJoinState);

        [LoggerMessage(EventId = 50021, Level = LogLevel.Error, Message = "Wait route unresolved ExecutionId={ExecutionId} DefinitionName={DefinitionName} StateName={StateName} NodeId={NodeId} EventName={EventName}")]
        public static partial void WaitRouteUnresolved(ILogger logger, string executionId, string definitionName, string stateName, string nodeId, string? eventName);

        [LoggerMessage(EventId = 50022, Level = LogLevel.Error, Message = "State executor not found ExecutionId={ExecutionId} DefinitionName={DefinitionName} StateName={StateName}")]
        public static partial void ExecutorNotFound(ILogger logger, string executionId, string definitionName, string stateName);

        [LoggerMessage(EventId = 50023, Level = LogLevel.Error, Message = "Action outcome unknown and not redelivered ExecutionId={ExecutionId} DefinitionName={DefinitionName} StateName={StateName} NodeId={NodeId} DeliveryCount={DeliveryCount}")]
        public static partial void ActionOutcomeUnknown(ILogger logger, string executionId, string definitionName, string stateName, string nodeId, int deliveryCount);

        [LoggerMessage(EventId = 50024, Level = LogLevel.Information, Message = "Execution aborted ExecutionId={ExecutionId} DefinitionName={DefinitionName}")]
        public static partial void ExecutionAborted(ILogger logger, string executionId, string definitionName);

        [LoggerMessage(EventId = 50025, Level = LogLevel.Information, Message = "Execution parked ExecutionId={ExecutionId} DefinitionName={DefinitionName}")]
        public static partial void ExecutionParked(ILogger logger, string executionId, string definitionName);
    }
}
