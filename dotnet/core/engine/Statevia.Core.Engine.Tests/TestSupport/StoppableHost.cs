using System.Collections.Concurrent;
using System.Text.Json;
using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Engine;

namespace Statevia.Core.Engine.Tests.TestSupport;

/// <summary>実行のどこで Host を止めるか。</summary>
/// <remarks>
/// 1 つのステップは「Action を呼ぶ → 結果を受け取る → 排他の中で遷移まで反映する → 保存する → 次の Action を呼ぶ」と進む。
/// 排他の中は同期で外から止められず、保存の前に止まれば反映は失われるので、「遷移の決定の後」は <see cref="BeforeSave"/> と同じ結果になる。
/// </remarks>
public enum StopKind
{
    /// <summary>Action を呼ぶ直前（発行済みは保存済み。本体は動いていない）。</summary>
    BeforeAction,

    /// <summary>Action の本体が終わり、結果を Engine が受け取る前。</summary>
    AfterAction,

    /// <summary>結果を受け取り、遷移まで反映した後で、保存する前。</summary>
    BeforeSave,

    /// <summary>保存した後で、次の Action を呼ぶ前。</summary>
    AfterSave
}

/// <summary>1 回の Action の呼び出し。</summary>
/// <param name="NodeId">ノード ID。</param>
/// <param name="StateName">State 名。</param>
/// <param name="Input">入力の JSON。</param>
/// <param name="WasSaved">呼んだ時点で、そのノードの発行済みが保存されていたか。</param>
internal sealed record ActionCall(string NodeId, string StateName, string Input, bool WasSaved);

/// <summary>
/// Checkpoint を JSON でメモリに保存しながら実行を流し、決めた所で止められる、テスト用の Host。1 つが 1 つのプロセスに当たる。
/// </summary>
/// <remarks>
/// <para>止めるときは、以後の保存をすべて拒み、Engine を Abort する。続きは、保存した Checkpoint から別の <see cref="StoppableHost"/> で始める。</para>
/// <para>終わりと待機は Engine からの通知で知り、間隔を空けて見に行かない。</para>
/// <para>枝が並ぶと保存の呼び出しは連番の順に来るとは限らず、終端より後に古い連番が届くこともある。連番の大きいものだけを残し、
/// 終端までのすべての連番が届いてから終わりとする。</para>
/// </remarks>
internal sealed class StoppableHost : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    // 失敗したときにだけ効く上限。通常は通知で終わる。
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private readonly object _gate = new();
    private readonly TaskCompletionSource<bool> _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentQueue<ActionCall> _calls = new();
    private readonly ConcurrentQueue<long> _savedSeqs = new();
    private readonly HashSet<string> _savedNodeIds = [];
    private readonly StopKind? _stopKind;
    private readonly int _stopAt;
    private readonly Func<ExecutionRuntimeCheckpoint, bool>? _stopWhenSaved;
    private readonly bool _resumeWaits;
    private readonly (string State, int Visit)? _hold;
    private readonly TaskCompletionSource _stopSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CompiledWorkflowDefinition _definition;
    private string _executionId = string.Empty;
    private string _storedJson = string.Empty;
    private long _storedSeq = -1;
    private long? _terminalSeq;
    private long _firstSeq;
    private int _actionCount;
    private bool _stopped;

    /// <summary>Host を作る。</summary>
    /// <param name="scenario">流す定義。</param>
    /// <param name="stopKind">止める所。null なら種類では止めない。</param>
    /// <param name="stopAt">何番目で止めるか。Action は呼び出しの順（1 始まり）、保存は連番。</param>
    /// <param name="stopWhenSaved">保存した Checkpoint がこの条件を満たしたら、その直後に止める。</param>
    /// <param name="resumeWaits">待機に着いたらすぐイベントを送るか。</param>
    /// <param name="hold">止めるまで実行中のままにする Action（State 名と、何回目の呼び出しか）。</param>
    public StoppableHost(
        DurabilityScenario scenario,
        StopKind? stopKind = null,
        int stopAt = 0,
        Func<ExecutionRuntimeCheckpoint, bool>? stopWhenSaved = null,
        bool resumeWaits = true,
        (string State, int Visit)? hold = null)
    {
        _stopKind = stopKind;
        _stopAt = stopAt;
        _stopWhenSaved = stopWhenSaved;
        _resumeWaits = resumeWaits;
        _hold = hold;
        _definition = scenario.Compile(CallActionAsync);
        Engine = ExecutionEngineTestHarness.Create(maxParallelism: 4);
        Engine.SetCheckpointSink(new Sink(this));
    }

    /// <summary>この Host の Engine。</summary>
    public ExecutionEngine Engine { get; }

    /// <summary>この Host が呼んだ Action。</summary>
    public IReadOnlyList<ActionCall> Calls => [.. _calls];

    /// <summary>保存した Checkpoint の連番（保存の呼び出しが来た順）。</summary>
    public IReadOnlyList<long> SavedSeqs => [.. _savedSeqs];

    /// <summary>最後に保存した Checkpoint。JSON から読み直す。</summary>
    public ExecutionRuntimeCheckpoint Stored
    {
        get
        {
            lock (_gate)
                return JsonSerializer.Deserialize<ExecutionRuntimeCheckpoint>(_storedJson, JsonOptions)!;
        }
    }

    /// <summary>新しい実行を始め、終端か、止める所まで流す。</summary>
    /// <returns>止める所で止まったら true、終端に着いたら false。</returns>
    public Task<bool> StartAsync()
    {
        var created = Engine.Create(_definition);
        _executionId = created.ExecutionId;
        Save(created);
        Engine.Run(_executionId);
        return _finished.Task.WaitAsync(Deadline);
    }

    /// <summary>保存した Checkpoint から Restore して、終端まで流す。</summary>
    /// <param name="checkpoint">前の Host が最後に保存した Checkpoint。</param>
    /// <returns>止める所で止まったら true、終端に着いたら false。</returns>
    public Task<bool> ContinueAsync(ExecutionRuntimeCheckpoint checkpoint)
    {
        _executionId = checkpoint.ExecutionId;
        _firstSeq = checkpoint.CheckpointSeq;
        Save(checkpoint);
        Engine.Restore(checkpoint.ExecutionId, _definition, checkpoint);
        Engine.Run(_executionId);
        foreach (var wait in checkpoint.PendingWaits)
            ResumeWait(wait.NodeId);
        if (checkpoint.IsTerminal)
            _finished.TrySetResult(false);
        return _finished.Task.WaitAsync(Deadline);
    }

    /// <inheritdoc />
    public void Dispose() => Engine.Dispose();

    private void ResumeWait(string nodeId)
    {
        if (!_resumeWaits)
            return;
        var wait = Engine.ExportCheckpoint(_executionId)?.PendingWaits.FirstOrDefault(pending => pending.NodeId == nodeId);
        if (wait is not null)
            Engine.ResumeWaitNode(_executionId, nodeId, wait.AllowedEvents[0]);
    }

    private async Task<object?> CallActionAsync(StateContext context, object? input, Func<object?> body)
    {
        var number = Interlocked.Increment(ref _actionCount);
        if (_stopKind is StopKind.BeforeAction && number == _stopAt)
        {
            Stop();
            return null;
        }

        bool wasSaved;
        lock (_gate)
            wasSaved = _savedNodeIds.Contains(context.NodeId!);
        _calls.Enqueue(new ActionCall(context.NodeId!, context.StateName, CanonicalJson.Write(input), wasSaved));
        var output = body();
        await Task.Yield();
        if (_hold is { } hold
            && hold.State == context.StateName
            && hold.Visit == _calls.Count(call => call.StateName == context.StateName))
        {
            await _stopSignal.Task;
        }

        if (_stopKind is StopKind.AfterAction && number == _stopAt)
            Stop();

        // 止めた後に返す結果は、Abort 済みの Engine が捨てる。
        return output;
    }

    private void Stop()
    {
        lock (_gate)
            _stopped = true;
        Engine.Abort(_executionId);
        _stopSignal.TrySetResult();
        _finished.TrySetResult(true);
    }

    private void Save(ExecutionRuntimeCheckpoint checkpoint)
    {
        if (checkpoint.CheckpointSeq <= _storedSeq)
            return;
        _storedSeq = checkpoint.CheckpointSeq;
        _storedJson = JsonSerializer.Serialize(checkpoint, JsonOptions);
    }

    private async ValueTask AcceptAsync(ExecutionRuntimeCheckpoint checkpoint)
    {
        await Task.Yield();
        if (_stopKind is StopKind.BeforeSave && checkpoint.CheckpointSeq == _stopAt)
            Stop();

        bool stopHere;
        bool allSaved;
        List<string> reachedWaits;
        lock (_gate)
        {
            if (_stopped)
                throw new InvalidOperationException("The host has stopped.");
            Save(checkpoint);
            _savedSeqs.Enqueue(checkpoint.CheckpointSeq);
            reachedWaits = [.. checkpoint.PendingWaits.Select(wait => wait.NodeId).Where(nodeId => !_savedNodeIds.Contains(nodeId))];
            _savedNodeIds.UnionWith(checkpoint.Graph.Nodes.Select(node => node.NodeId));
            if (checkpoint.IsTerminal)
                _terminalSeq = checkpoint.CheckpointSeq;
            allSaved = _terminalSeq == _firstSeq + _savedSeqs.Count;
            stopHere = (_stopKind is StopKind.AfterSave && checkpoint.CheckpointSeq == _stopAt)
                || (checkpoint.CheckpointSeq == _storedSeq && _stopWhenSaved?.Invoke(checkpoint) == true);

            // 並行する枝が、狙った断面より新しい断面を保存しないようにする。
            _stopped |= stopHere;
        }

        if (stopHere)
        {
            Stop();
            return;
        }

        if (allSaved)
            _finished.TrySetResult(false);
        foreach (var nodeId in reachedWaits)
            ResumeWait(nodeId);
    }

    private sealed class Sink(StoppableHost host) : ICheckpointSink
    {
        public ValueTask AcceptAsync(ExecutionRuntimeCheckpoint checkpoint, CancellationToken cancellationToken) =>
            host.AcceptAsync(checkpoint);
    }
}
