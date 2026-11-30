using Microsoft.Extensions.Logging;
using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Definition;
using Statevia.Core.Engine.Engine;
using Statevia.Core.Engine.Execution;
using Statevia.Core.Engine.FSM;
using System.Diagnostics;
using Xunit;

namespace Statevia.Core.Engine.Tests.Engine;

public sealed partial class ExecutionEngineLoggingTests
{
    /// <summary>正常完走時に Execution 開始・State スケジュール・State 完了（ElapsedMs 付き）が Information ログに残ることを検証する。</summary>
    [Fact]
    public async Task Logging_CapturesExecutionStart_StateScheduleComplete_WithElapsedMs()
    {
        // Arrange
        var sink = new ListLogger();
        var def = CreateMinimalDefinition();
        var engine = ExecutionEngineTestHarness.Create(maxParallelism: 1, executionLogger: sink);

        // Act
        var id = engine.Start(def);
        await Task.Delay(200);

        // Assert
        Assert.Contains(sink.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("Execution started", StringComparison.Ordinal) && e.Message.Contains(id, StringComparison.Ordinal));
        Assert.Contains(sink.Entries, e => e.Message.Contains("State scheduled", StringComparison.Ordinal) && e.Message.Contains("Start", StringComparison.Ordinal));
        var completed = Assert.Single(sink.Entries, e => e.Message.Contains("State completed", StringComparison.Ordinal) && e.Message.Contains("ElapsedMs=", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Information, completed.Level);
        Assert.Contains("Fact=Completed", completed.Message, StringComparison.Ordinal);
    }

    /// <summary>状態が例外で失敗したときに State execute failed・Fact=Failed・Execution terminal failure がログに残ることを検証する。</summary>
    [Fact]
    public async Task Logging_StateFailure_EmitsErrorAndCompletedWithFailedFact()
    {
        // Arrange
        var sink = new ListLogger();
        var def = CreateDefinitionWithFailingState();
        var engine = ExecutionEngineTestHarness.Create(maxParallelism: 1, executionLogger: sink);

        // Act
        engine.Start(def);
        await Task.Delay(200);

        // Assert
        Assert.Contains(sink.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("State execute failed", StringComparison.Ordinal));
        Assert.Contains(sink.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("Fact=Failed", StringComparison.Ordinal));
        Assert.Contains(sink.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("Execution terminal failure", StringComparison.Ordinal));
    }

    /// <summary>
    /// 状態失敗のログは公開コード・例外の型名（内側を含む）・スタックトレースだけを持ち、
    /// 外側と内側の例外の本文を含まず、例外インスタンスもロガーへ渡さないことを検証する。
    /// </summary>
    [Fact]
    public async Task Logging_StateFailure_WritesCodeTypesAndStackWithoutMessages()
    {
        // Arrange
        const string outerMessage = "connection=Host=db;Password=s3cr3t";
        const string innerMessage = "token=abc123-secret";
        var sink = new ListLogger();
        var def = new CompiledWorkflowDefinition
        {
            Name = "FailureLog",
            Transitions = new Dictionary<string, IReadOnlyDictionary<string, TransitionTarget>>
            {
                ["Charge"] = new Dictionary<string, TransitionTarget>(StringComparer.Ordinal)
                {
                    [Fact.Completed] = new TransitionTarget { End = true },
                },
            },
            ConditionalTransitions = new Dictionary<string, IReadOnlyDictionary<string, CompiledFactTransition>>(),
            ForkTable = new Dictionary<string, IReadOnlyList<string>>(),
            JoinTable = new Dictionary<string, IReadOnlyList<string>>(),
            WaitEventRouteTable = new Dictionary<string, IReadOnlyDictionary<string, WaitEventRouteDefinition>>(StringComparer.OrdinalIgnoreCase),
            InitialState = "Charge",
            StateExecutorFactory = new DictionaryStateExecutorFactory(new Dictionary<string, IStateExecutor>
            {
                ["Charge"] = new DefaultStateExecutor((_, _, _) => ThrowNestedAsync(outerMessage, innerMessage)),
            }),
        };
        var engine = ExecutionEngineTestHarness.Create(maxParallelism: 1, executionLogger: sink);

        // Act
        var id = engine.Start(def);
        (LogLevel Level, string Message, Exception? Exception)? entry = null;
        var elapsed = Stopwatch.StartNew();
        while (entry is null && elapsed.Elapsed < TimeSpan.FromSeconds(5))
        {
            lock (sink.Entries)
            {
                var index = sink.Entries.FindIndex(e => e.Message.Contains("State execute failed", StringComparison.Ordinal));
                entry = index >= 0 ? sink.Entries[index] : null;
            }

            await Task.Delay(20);
        }

        // Assert
        Assert.NotNull(entry);
        var (level, message, exception) = entry.Value;
        Assert.Equal(LogLevel.Error, level);
        Assert.Null(exception);
        Assert.Contains(id, message, StringComparison.Ordinal);
        Assert.Contains($"FailureCode={NodeFailure.GenericCode}", message, StringComparison.Ordinal);
        Assert.Contains("ErrorType=System.InvalidOperationException", message, StringComparison.Ordinal);
        Assert.Contains("InnerErrorTypes=System.ArgumentException", message, StringComparison.Ordinal);
        Assert.Contains(nameof(ThrowNestedAsync), message, StringComparison.Ordinal);
        Assert.DoesNotContain(outerMessage, message, StringComparison.Ordinal);
        Assert.DoesNotContain(innerMessage, message, StringComparison.Ordinal);
    }

    private static async Task<object?> ThrowNestedAsync(string outerMessage, string innerMessage)
    {
        await Task.Yield();
        try
        {
            throw new ArgumentException(innerMessage);
        }
        catch (ArgumentException inner)
        {
            throw new InvalidOperationException(outerMessage, inner);
        }
    }

    /// <summary>
    /// 協調 Cancel の実行終端は Information であり、terminal failure（Error）を出さないことを検証する。
    /// エンジンはユーザー操作とサービス起因を区別しない。
    /// </summary>
    [Fact]
    public async Task Logging_Cancel_EmitsInformationAndDoesNotEmitTerminalFailure()
    {
        // Arrange
        var sink = new ListLogger();
        var def = CreateDefinitionWithCancellableDelayState();
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 1, executionLogger: sink);
        var id = engine.Start(def);
        await Task.Delay(50);

        // Act
        await engine.CancelAsync(id);
        ExecutionSnapshot? snapshot = null;
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(2))
        {
            snapshot = engine.GetSnapshot(id);
            // ActiveStates の除去は終端ログより先に起きるため、Cancelled ログの出力も待つ。
            bool cancelledLogged;
            lock (sink.Entries)
            {
                cancelledLogged = sink.Entries.Exists(e => e.Message.Contains("Execution cancelled", StringComparison.Ordinal));
            }

            if (snapshot is { IsCancelled: true, ActiveStates.Count: 0 } && cancelledLogged)
            {
                break;
            }

            await Task.Delay(20);
        }

        elapsed.Stop();

        // Assert
        Assert.NotNull(snapshot);
        Assert.True(snapshot.IsCancelled);
        Assert.Contains(
            sink.Entries,
            e => e.Level == LogLevel.Information && e.Message.Contains("Execution cancel requested", StringComparison.Ordinal));
        Assert.Contains(
            sink.Entries,
            e => e.Level == LogLevel.Information && e.Message.Contains("Execution cancelled", StringComparison.Ordinal) && e.Message.Contains("Fact=Cancelled", StringComparison.Ordinal));
        Assert.DoesNotContain(
            sink.Entries,
            e => e.Message.Contains("Execution terminal failure", StringComparison.Ordinal));
        Assert.DoesNotContain(sink.Entries, e => e.Level == LogLevel.Error);
    }

    /// <summary>Join 完了ログに ElapsedMs が含まれないことを検証する。</summary>
    [Fact]
    public async Task Logging_JoinCompletedLine_OmitsElapsedMs()
    {
        // Arrange
        var sink = new ListLogger();
        var def = CreateDefinitionWithForkJoin();
        var engine = ExecutionEngineTestHarness.Create(maxParallelism: 2, executionLogger: sink);

        // Act
        engine.Start(def);
        await Task.Delay(600);

        // Assert
        Assert.Contains(sink.Entries, e => e.Message.Contains("Kind=Join", StringComparison.Ordinal));
        var joinCompletes = sink.Entries.FindAll(e =>
            e.Message.Contains("State completed", StringComparison.Ordinal) &&
            e.Message.Contains("Fact=Joined", StringComparison.Ordinal));
        Assert.NotEmpty(joinCompletes);
        Assert.DoesNotContain(joinCompletes, e => e.Message.Contains("ElapsedMs", StringComparison.Ordinal));
    }

    /// <summary>state input の path が raw に存在しないとき Input evaluation warning が出ることを検証する（入力評価警告）。</summary>
    [Fact]
    public async Task Logging_StateInputPathSegmentMissing_EmitsWarning()
    {
        // Arrange
        var sink = new ListLogger();
        var def = new CompiledWorkflowDefinition
        {
            Name = "InputWarn",
            Transitions = new Dictionary<string, IReadOnlyDictionary<string, TransitionTarget>>
            {
                ["A"] = new Dictionary<string, TransitionTarget> { ["Completed"] = new TransitionTarget { Next = "B" } },
                ["B"] = new Dictionary<string, TransitionTarget> { ["Completed"] = new TransitionTarget { End = true } }
            },
            ForkTable = new Dictionary<string, IReadOnlyList<string>>(),
            JoinTable = new Dictionary<string, IReadOnlyList<string>>(),
            WaitEventRouteTable = new Dictionary<string, IReadOnlyDictionary<string, WaitEventRouteDefinition>>(StringComparer.OrdinalIgnoreCase),
            StateInputs = new Dictionary<string, StateInputDefinition>(StringComparer.OrdinalIgnoreCase)
            {
                ["B"] = new StateInputDefinition { Path = "$.missing" }
            },
            InitialState = "A",
            StateExecutorFactory = new DictionaryStateExecutorFactory(new Dictionary<string, IStateExecutor>
            {
                ["A"] = DefaultStateExecutor.Create(new ConstantOutputState(new Dictionary<string, object?>())),
                ["B"] = DefaultStateExecutor.Create(new ImmediateState())
            })
        };
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 1, executionLogger: sink);

        // Act
        engine.Start(def);
        await Task.Delay(300);

        // Assert
        Assert.Contains(
            sink.Entries,
            static e =>
                e.Level == LogLevel.Warning &&
                e.Message.Contains("Input evaluation warning", StringComparison.Ordinal) &&
                e.Message.Contains("Reason=PathSegmentMissing", StringComparison.Ordinal) &&
                e.Message.Contains("InputKey=$.missing", StringComparison.Ordinal) &&
                e.Message.Contains("StateName=B", StringComparison.Ordinal));
    }

    /// <summary>FSM に Completed 遷移が無く停止するとき No transition の Warning が出ることを検証する（遷移なし警告）。</summary>
    [Fact]
    public async Task Logging_NoFsmTransitionStall_EmitsWarning()
    {
        // Arrange
        var sink = new ListLogger();
        var def = new CompiledWorkflowDefinition
        {
            Name = "NoTransition",
            Transitions = new Dictionary<string, IReadOnlyDictionary<string, TransitionTarget>>
            {
                ["Start"] = new Dictionary<string, TransitionTarget>()
            },
            ForkTable = new Dictionary<string, IReadOnlyList<string>>(),
            JoinTable = new Dictionary<string, IReadOnlyList<string>>(),
            WaitEventRouteTable = new Dictionary<string, IReadOnlyDictionary<string, WaitEventRouteDefinition>>(StringComparer.OrdinalIgnoreCase),
            InitialState = "Start",
            StateExecutorFactory = new DictionaryStateExecutorFactory(new Dictionary<string, IStateExecutor>
            {
                ["Start"] = DefaultStateExecutor.Create(new ImmediateState())
            })
        };
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 1, executionLogger: sink);

        // Act
        engine.Start(def);
        await Task.Delay(200);

        // Assert
        Assert.Contains(
            sink.Entries,
            static e =>
                e.Level == LogLevel.Warning &&
                e.Message.Contains("No transition", StringComparison.Ordinal) &&
                e.Message.Contains("StateName=Start", StringComparison.Ordinal) &&
                e.Message.Contains("Fact=Completed", StringComparison.Ordinal));
    }

    /// <summary>状態の実行器が無いとき、実行 ID・定義名・状態名を載せた Error ログを残す。</summary>
    [Fact]
    public async Task Logging_ExecutorNotFound_EmitsErrorWithExecutionDefinitionAndState()
    {
        // Arrange
        var sink = new ListLogger();
        var def = new CompiledWorkflowDefinition
        {
            Name = "MissingExecutor",
            Transitions = new Dictionary<string, IReadOnlyDictionary<string, TransitionTarget>>
            {
                ["Ghost"] = new Dictionary<string, TransitionTarget> { ["Completed"] = new TransitionTarget { End = true } }
            },
            ForkTable = new Dictionary<string, IReadOnlyList<string>>(),
            JoinTable = new Dictionary<string, IReadOnlyList<string>>(),
            WaitEventRouteTable = new Dictionary<string, IReadOnlyDictionary<string, WaitEventRouteDefinition>>(StringComparer.OrdinalIgnoreCase),
            InitialState = "Ghost",
            StateExecutorFactory = new DictionaryStateExecutorFactory(new Dictionary<string, IStateExecutor>())
        };
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 1, executionLogger: sink);

        // Act
        var id = engine.Start(def);
        await Task.Delay(200);

        // Assert
        Assert.True(engine.GetSnapshot(id)!.IsFailed);
        Assert.Contains(
            sink.Entries,
            e =>
                e.Level == LogLevel.Error &&
                e.Message.Contains("State executor not found", StringComparison.Ordinal) &&
                e.Message.Contains($"ExecutionId={id}", StringComparison.Ordinal) &&
                e.Message.Contains("DefinitionName=MissingExecutor", StringComparison.Ordinal) &&
                e.Message.Contains("StateName=Ghost", StringComparison.Ordinal));
    }

    /// <summary>ログ実装が例外を投げても実行完走が継続することを検証する（ログ失敗を遷移に伝播させない）。</summary>
    [Fact]
    public async Task Logging_ThrowingLogger_DoesNotFailExecution()
    {
        // Arrange
        var def = CreateMinimalDefinition();
        using var engine = ExecutionEngineTestHarness.Create(
            maxParallelism: 1,
            executionLogger: new ThrowingExecutionEngineLogger());

        // Act
        var executionId = engine.Start(def);
        await Task.Delay(200);

        // Assert
        var snapshot = engine.GetSnapshot(executionId);
        Assert.NotNull(snapshot);
        Assert.True(snapshot.IsCompleted);
    }

    /// <summary>ctx.Logger のログに ExecutionId/StateName の文脈が自動付与されることを検証する（ログに ExecutionId / StateName を付与）。</summary>
    [Fact]
    public async Task Logging_StateContextLogger_ContainsExecutionAndStateScope()
    {
        // Arrange
        var sink = new ListLogger();
        var def = new CompiledWorkflowDefinition
        {
            Name = "CtxLogger",
            Transitions = new Dictionary<string, IReadOnlyDictionary<string, TransitionTarget>>
            {
                ["Start"] = new Dictionary<string, TransitionTarget> { ["Completed"] = new TransitionTarget { End = true } }
            },
            ForkTable = new Dictionary<string, IReadOnlyList<string>>(),
            JoinTable = new Dictionary<string, IReadOnlyList<string>>(),
            WaitEventRouteTable = new Dictionary<string, IReadOnlyDictionary<string, WaitEventRouteDefinition>>(StringComparer.OrdinalIgnoreCase),
            InitialState = "Start",
            StateExecutorFactory = new DictionaryStateExecutorFactory(new Dictionary<string, IStateExecutor>
            {
                ["Start"] = DefaultStateExecutor.Create(new LoggingState())
            })
        };
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 1, executionLogger: sink);

        // Act
        var executionId = engine.Start(def);
        await Task.Delay(250);

        // Assert
        Assert.Contains(
            sink.Entries,
            e =>
                e.Level == LogLevel.Information &&
                e.Message.Contains("StateContext user log", StringComparison.Ordinal) &&
                e.Message.Contains($"ExecutionId={executionId}", StringComparison.Ordinal) &&
                e.Message.Contains("StateName=Start", StringComparison.Ordinal));
    }

    /// <summary>
    /// Fork 展開ハンドラが失敗すると Fork expansion handler failed（Error）を例外つきで残し、実行は Failed にしないことを検証する。
    /// </summary>
    [Fact]
    public async Task Logging_ForkExpansionHandlerFailure_EmitsErrorWithoutFailingExecution()
    {
        // Arrange
        var sink = new ListLogger();
        var def = CreateDefinitionWithForkJoin();
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 2, executionLogger: sink);
        var handlerFailure = new InvalidOperationException("fork expansion handler failure");
        engine.SetForkExpansionHandler(_ => Task.FromException(handlerFailure));

        // Act
        var id = engine.Start(def);
        // ハンドラは Engine ループと非同期に呼ばれるため、失敗ログが出るまで待つ。
        (LogLevel Level, string Message, Exception? Exception)? failureEntry = null;
        var elapsed = Stopwatch.StartNew();
        while (failureEntry is null && elapsed.Elapsed < TimeSpan.FromSeconds(2))
        {
            lock (sink.Entries)
            {
                var index = sink.Entries.FindIndex(e => e.Message.Contains("Fork expansion handler failed", StringComparison.Ordinal));
                if (index >= 0)
                {
                    failureEntry = sink.Entries[index];
                }
            }

            if (failureEntry is null)
            {
                await Task.Delay(20);
            }
        }

        elapsed.Stop();
        var snapshot = engine.GetSnapshot(id);

        // Assert
        Assert.NotNull(failureEntry);
        Assert.Equal(LogLevel.Error, failureEntry.Value.Level);
        Assert.Contains($"ExecutionId={id}", failureEntry.Value.Message, StringComparison.Ordinal);
        Assert.Same(handlerFailure, failureEntry.Value.Exception);
        Assert.NotNull(snapshot);
        Assert.False(snapshot.IsFailed);
    }

    private sealed class ThrowingExecutionEngineLogger : ILogger<ExecutionEngine.ExecutionEngineLogger>
    {
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            throw new InvalidOperationException("logger failure");

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();
            public void Dispose() { }
        }
    }

    private sealed class ListLogger : ILogger<ExecutionEngine.ExecutionEngineLogger>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];
        private readonly AsyncLocal<Stack<object>> _scopes = new();

        public IDisposable BeginScope<TState>(TState state) where TState : notnull
        {
            var stack = _scopes.Value ??= new Stack<object>();
            stack.Push(state);
            return new Scope(() => stack.Pop());
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            var stack = _scopes.Value;
            if (stack is not null && stack.Count > 0)
            {
                foreach (var scope in stack)
                {
                    if (scope is IEnumerable<KeyValuePair<string, object?>> structuredScope)
                    {
                        foreach (var (key, value) in structuredScope)
                        {
                            message += $" {key}={value}";
                        }
                    }
                }
            }

            lock (Entries)
            {
                Entries.Add((logLevel, message, exception));
            }
        }

        private sealed class Scope : IDisposable
        {
            private readonly Action _onDispose;

            public Scope(Action onDispose) => _onDispose = onDispose;

            public void Dispose() => _onDispose();
        }
    }

    private static CompiledWorkflowDefinition CreateMinimalDefinition() => new()
    {
        Name = "Minimal",
        Transitions = new Dictionary<string, IReadOnlyDictionary<string, TransitionTarget>>
        {
            ["Start"] = new Dictionary<string, TransitionTarget> { ["Completed"] = new TransitionTarget { End = true } }
        },
        ForkTable = new Dictionary<string, IReadOnlyList<string>>(),
        JoinTable = new Dictionary<string, IReadOnlyList<string>>(),
        WaitEventRouteTable = new Dictionary<string, IReadOnlyDictionary<string, WaitEventRouteDefinition>>(StringComparer.OrdinalIgnoreCase),
        InitialState = "Start",
        StateExecutorFactory = new DictionaryStateExecutorFactory(new Dictionary<string, IStateExecutor>
        {
            ["Start"] = DefaultStateExecutor.Create(new ImmediateState())
        })
    };

    private static CompiledWorkflowDefinition CreateDefinitionWithCancellableDelayState() => new()
    {
        Name = "Cancel",
        Transitions = new Dictionary<string, IReadOnlyDictionary<string, TransitionTarget>>
        {
            ["Start"] = new Dictionary<string, TransitionTarget> { ["Completed"] = new TransitionTarget { End = true } }
        },
        ForkTable = new Dictionary<string, IReadOnlyList<string>>(),
        JoinTable = new Dictionary<string, IReadOnlyList<string>>(),
        WaitEventRouteTable = new Dictionary<string, IReadOnlyDictionary<string, WaitEventRouteDefinition>>(StringComparer.OrdinalIgnoreCase),
        InitialState = "Start",
        StateExecutorFactory = new DictionaryStateExecutorFactory(new Dictionary<string, IStateExecutor>
        {
            ["Start"] = DefaultStateExecutor.Create(new CancellableDelayState())
        })
    };

    private static CompiledWorkflowDefinition CreateDefinitionWithFailingState() => new()
    {
        Name = "Fail",
        Transitions = new Dictionary<string, IReadOnlyDictionary<string, TransitionTarget>>
        {
            ["Bad"] = new Dictionary<string, TransitionTarget>()
        },
        ForkTable = new Dictionary<string, IReadOnlyList<string>>(),
        JoinTable = new Dictionary<string, IReadOnlyList<string>>(),
        WaitEventRouteTable = new Dictionary<string, IReadOnlyDictionary<string, WaitEventRouteDefinition>>(StringComparer.OrdinalIgnoreCase),
        InitialState = "Bad",
        StateExecutorFactory = new DictionaryStateExecutorFactory(new Dictionary<string, IStateExecutor>
        {
            ["Bad"] = DefaultStateExecutor.Create(new ThrowingState())
        })
    };

    private static CompiledWorkflowDefinition CreateDefinitionWithForkJoin() => new()
    {
        Name = "ForkJoin",
        Transitions = new Dictionary<string, IReadOnlyDictionary<string, TransitionTarget>>
        {
            ["Start"] = new Dictionary<string, TransitionTarget> { ["Completed"] = new TransitionTarget { Fork = new[] { "A", "B" } } },
            ["A"] = new Dictionary<string, TransitionTarget> { ["Completed"] = new TransitionTarget { Next = "Join1" } },
            ["B"] = new Dictionary<string, TransitionTarget> { ["Completed"] = new TransitionTarget { Next = "Join1" } },
            ["Join1"] = new Dictionary<string, TransitionTarget> { ["Joined"] = new TransitionTarget { End = true } }
        },
        ForkTable = new Dictionary<string, IReadOnlyList<string>> { ["Start"] = new[] { "A", "B" } },
        JoinTable = new Dictionary<string, IReadOnlyList<string>> { ["Join1"] = new[] { "A", "B" } },
        WaitEventRouteTable = new Dictionary<string, IReadOnlyDictionary<string, WaitEventRouteDefinition>>(StringComparer.OrdinalIgnoreCase),
        InitialState = "Start",
        StateExecutorFactory = new DictionaryStateExecutorFactory(new Dictionary<string, IStateExecutor>
        {
            ["Start"] = DefaultStateExecutor.Create(new ImmediateState()),
            ["A"] = DefaultStateExecutor.Create(new ImmediateState()),
            ["B"] = DefaultStateExecutor.Create(new ImmediateState())
        })
    };

    private sealed class ImmediateState : IState<Unit, Unit>
    {
        public Task<Unit> ExecuteAsync(StateContext ctx, Unit _, CancellationToken ct) => Task.FromResult(Unit.Value);
    }

    private sealed class ConstantOutputState : IState<object?, object?>
    {
        private readonly object? _output;

        public ConstantOutputState(object? output) => _output = output;

        public Task<object?> ExecuteAsync(StateContext ctx, object? input, CancellationToken ct) =>
            Task.FromResult(_output);
    }

    private static void LogStateContextUserMessage(ILogger logger) =>
        logger.LogInformation("StateContext user log");

    private sealed class LoggingState : IState<Unit, Unit>
    {
        public Task<Unit> ExecuteAsync(StateContext ctx, Unit _, CancellationToken ct)
        {
            LogStateContextUserMessage(ctx.Logger);
            return Task.FromResult(Unit.Value);
        }
    }

    private sealed class CancellableDelayState : IState<Unit, Unit>
    {
        public async Task<Unit> ExecuteAsync(StateContext ctx, Unit _, CancellationToken ct)
        {
            await Task.Delay(5000, ct).ConfigureAwait(false);
            return Unit.Value;
        }
    }

    private sealed class ThrowingState : IState<Unit, Unit>
    {
        public Task<Unit> ExecuteAsync(StateContext ctx, Unit _, CancellationToken ct) => throw new InvalidOperationException("boom");
    }
}
