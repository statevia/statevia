using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Engine;
using Statevia.Core.Engine.FSM;

namespace Statevia.Core.Engine.Join;

/// <summary>
/// IJoinTracker の実装。Join テーブルと完了ポリシーに基づいて依存状態の事実を追跡し、
/// ポリシーを満たした Join 状態を返します。
/// </summary>
public sealed class JoinTracker : IJoinTracker
{
    private readonly IReadOnlyDictionary<string, IReadOnlyList<string>> _joinTable;
    private readonly Dictionary<string, Dictionary<string, JoinObservedState>> _joinStateResults = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, string>> _joinSourceNodeIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IJoinCompletionPolicy> _completionPolicies = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _startedJoins = new(StringComparer.OrdinalIgnoreCase);
    private ExecutionLock _sync = new();

    /// <summary>
    /// コンパイル済み定義の Join テーブルに基づきトラッカーを構築する。
    /// </summary>
    /// <param name="definition">Join テーブルを含む定義。</param>
    /// <param name="policyFactory">完了ポリシーのファクトリ。省略時は <see cref="JoinCompletionPolicyFactory"/>。</param>
    public JoinTracker(CompiledWorkflowDefinition definition, IJoinCompletionPolicyFactory? policyFactory = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        _joinTable = definition.JoinTable;
        var factory = policyFactory ?? new JoinCompletionPolicyFactory();
        foreach (var (joinStateName, dependencies) in _joinTable)
        {
            _completionPolicies[joinStateName] = factory.Create(joinStateName, JoinConditionKind.AllOf, dependencies);
        }
    }

    /// <summary>実行ごとの排他を、実行が持つ 1 つに差し替える（作った直後、使う前に 1 回だけ呼ぶ）。</summary>
    /// <param name="sync">実行が持つ排他。</param>
    internal void ShareLock(ExecutionLock sync) => _sync = sync;

    /// <inheritdoc />
    public string? RecordFact(string stateName, string fact, object? output, string? nodeId = null)
    {
        using (_sync.Enter())
        {
            foreach (var (joinState, allOf) in _joinTable)
            {
                if (!allOf.Contains(stateName, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (!_joinStateResults.TryGetValue(joinState, out var results))
                {
                    results = new Dictionary<string, JoinObservedState>(StringComparer.OrdinalIgnoreCase);
                    _joinStateResults[joinState] = results;
                }
                results[stateName] = new JoinObservedState(fact, output);
                if (!_joinSourceNodeIds.TryGetValue(joinState, out var sourceNodeIds))
                {
                    sourceNodeIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    _joinSourceNodeIds[joinState] = sourceNodeIds;
                }
                if (fact == Fact.Completed && !string.IsNullOrWhiteSpace(nodeId))
                {
                    sourceNodeIds[stateName] = nodeId;
                }
                else
                {
                    sourceNodeIds.Remove(stateName);
                }
                if (fact is Fact.Failed or Fact.Cancelled)
                {
                    continue;
                }
                if (_completionPolicies.TryGetValue(joinState, out var completionPolicy)
                    && completionPolicy.IsSatisfied(results))
                {
                    return joinState;
                }
            }
        }
        return null;
    }

    /// <inheritdoc />
    public IReadOnlyDictionary<string, object?> GetJoinInputs(string joinStateName)
    {
        using (_sync.Enter())
        {
            if (!_joinStateResults.TryGetValue(joinStateName, out var results))
            {
                return new Dictionary<string, object?>();
            }
            return results.Where(r => r.Value.Fact == Fact.Completed).ToDictionary(k => k.Key, v => v.Value.Output, StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<string> GetJoinSourceNodeIds(string joinStateName)
    {
        using (_sync.Enter())
        {
            if (!_joinTable.TryGetValue(joinStateName, out var dependencies)
                || !_joinSourceNodeIds.TryGetValue(joinStateName, out var sourceNodeIds))
            {
                return [];
            }

            var ordered = new List<string>(dependencies.Count);
            foreach (var dependency in dependencies)
            {
                if (sourceNodeIds.TryGetValue(dependency, out var nodeId))
                {
                    ordered.Add(nodeId);
                }
            }

            return ordered;
        }
    }

    /// <inheritdoc />
    public bool TryBeginJoinExecution(string joinStateName)
    {
        using (_sync.Enter())
        {
            if (_startedJoins.Contains(joinStateName))
            {
                return false;
            }
            if (!IsJoinReadyToExecuteUnlocked(joinStateName))
            {
                return false;
            }

            _startedJoins.Add(joinStateName);
            return true;
        }
    }

    /// <inheritdoc />
    public void ResetForPhysicalJoinReentry(string joinStateName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(joinStateName);
        using (_sync.Enter())
        {
            _startedJoins.Remove(joinStateName);
            _joinStateResults.Remove(joinStateName);
            _joinSourceNodeIds.Remove(joinStateName);
        }
    }

    /// <summary>
    /// Join の依存事実が揃い、まだ開始されていないときに実行可能か（開始マークはしない）。
    /// </summary>
    /// <param name="joinStateName">Join 状態名。</param>
    /// <returns>実行可能なら <see langword="true"/>。</returns>
    public bool IsJoinReadyToExecute(string joinStateName)
    {
        using (_sync.Enter())
        {
            if (_startedJoins.Contains(joinStateName))
                return false;

            return IsJoinReadyToExecuteUnlocked(joinStateName);
        }
    }

    private bool IsJoinReadyToExecuteUnlocked(string joinStateName)
    {
        if (!_joinTable.TryGetValue(joinStateName, out var dependencies) || dependencies.Count == 0)
            return false;
        if (!_joinStateResults.TryGetValue(joinStateName, out var results))
            return false;
        return _completionPolicies.TryGetValue(joinStateName, out var completionPolicy)
            && completionPolicy.IsSatisfied(results);
    }

    /// <summary>可変状態をチェックポイントへエクスポートする。</summary>
    /// <returns>Join の追跡状態の断面。</returns>
    public CheckpointJoinData ExportCheckpoint()
    {
        using (_sync.Enter())
        {
            var results = new Dictionary<string, IReadOnlyDictionary<string, CheckpointJoinObserved>>(
                StringComparer.OrdinalIgnoreCase);
            foreach (var (joinState, sources) in _joinStateResults)
            {
                results[joinState] = sources.ToDictionary(
                    kv => kv.Key,
                    kv => new CheckpointJoinObserved
                    {
                        Fact = kv.Value.Fact,
                        Output = CheckpointJson.ToElement(kv.Value.Output)
                    },
                    StringComparer.OrdinalIgnoreCase);
            }

            var sourceNodeIds = new Dictionary<string, IReadOnlyDictionary<string, string>>(
                StringComparer.OrdinalIgnoreCase);
            foreach (var (joinState, map) in _joinSourceNodeIds)
            {
                sourceNodeIds[joinState] = new Dictionary<string, string>(map, StringComparer.OrdinalIgnoreCase);
            }

            return new CheckpointJoinData
            {
                JoinStateResults = results,
                JoinSourceNodeIds = sourceNodeIds,
                StartedJoins = _startedJoins.ToList()
            };
        }
    }

    /// <summary>チェックポイントから可変状態を復元する。</summary>
    /// <param name="data">Join 断面。</param>
    public void ImportFromCheckpoint(CheckpointJoinData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        using (_sync.Enter())
        {
            _joinStateResults.Clear();
            _joinSourceNodeIds.Clear();
            _startedJoins.Clear();

            foreach (var (joinState, sources) in data.JoinStateResults)
            {
                var map = new Dictionary<string, JoinObservedState>(StringComparer.OrdinalIgnoreCase);
                foreach (var (source, observed) in sources)
                {
                    map[source] = new JoinObservedState(observed.Fact, CheckpointJson.FromElement(observed.Output));
                }

                _joinStateResults[joinState] = map;
            }

            foreach (var (joinState, map) in data.JoinSourceNodeIds)
            {
                _joinSourceNodeIds[joinState] = new Dictionary<string, string>(map, StringComparer.OrdinalIgnoreCase);
            }

            foreach (var join in data.StartedJoins)
            {
                _startedJoins.Add(join);
            }
        }
    }

}
