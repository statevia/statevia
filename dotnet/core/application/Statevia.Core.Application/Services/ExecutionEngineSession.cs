using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Statevia.Core.Application.Configuration;
using Statevia.Core.Application.Infrastructure;
using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Definition;
using System.Text.Json;

namespace Statevia.Core.Application.Services;

/// <summary>
/// 実行 Engine の Load（checkpoint hydrate）共用ヘルパー。
/// </summary>
/// <remarks>
/// <para>Cancel / Publish / Resume / Recover / Join など複数ドメインから共有する。</para>
/// <para>Unload ゲートはドメイン固有のためここに含めない（肥大化防止）。</para>
/// </remarks>
/// <param name="engine">実行エンジン。</param>
/// <param name="compiler">定義コンパイル復元。</param>
/// <param name="definitions">定義リポジトリ。</param>
/// <param name="checkpointStore">runtime checkpoint 永続化。</param>
/// <param name="executor">トランザクション実行。</param>
/// <param name="deliveryPolicies">結果の分からない Action の配送ポリシーの解決。</param>
/// <param name="ownership">所有の世代と、復元した時点の進み具合の控え。</param>
/// <param name="restoreOptions">復元の連続回数の上限。</param>
/// <param name="logger">構造化ログ。</param>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Major Code Smell",
    "S107:Methods should not have too many parameters",
    Justification = "DI による明示的コンストラクタ注入。")]
internal sealed class ExecutionEngineSession(
    IExecutionEngine engine,
    IDefinitionCompilerService compiler,
    IDefinitionRepository definitions,
    IExecutionCheckpointStore checkpointStore,
    ICoreTransactionExecutor executor,
    IActionDeliveryPolicyResolver deliveryPolicies,
    ExecutionOwnershipTracker ownership,
    IOptions<ExecutionRestoreOptions> restoreOptions,
    ILogger<ExecutionEngineSession> logger)
{
    /// <summary>保存済みのステップがあるか。あれば実行は始まっていて、続きは復元から進める。</summary>
    /// <remarks>
    /// 連番で見分け、JSON の中身は読まない。壊れた Checkpoint を「まだ始まっていない」と取り違えて、最初からやり直さないため。
    /// 所有の獲得が作った空の文書の連番は 0。
    /// </remarks>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>保存済みのステップがあれば <see langword="true"/>。</returns>
    public async Task<bool> HasSavedStepAsync(Guid executionId, CancellationToken ct) =>
        await executor.ExecuteReadOnlyAsync(
                (uow, innerCt) => checkpointStore.GetByExecutionIdAsync(uow, executionId, innerCt),
                ct)
            .ConfigureAwait(false) is { CheckpointSeq: > 0 };

    /// <summary>
    /// ミューテーション前に Engine インスタンスを保証する（未ロードなら checkpoint から hydrate）。
    /// </summary>
    /// <remarks>
    /// <para>終端投影かつメモリ未ロード、または checkpoint 欠落・不正時は例外。二重 hydrate は 422 相当へ写像する。</para>
    /// <para>GraphHash を、実行を受け付けたとき・Checkpoint・固定した版のコンパイル結果の 3 つで比べる。1 つでも違えば、
    /// 配送ポリシーを確かめる前と復元の回数を数える前に、復元の失敗にする。</para>
    /// <para>受け付け済みの Cancel（<see cref="ExecutionRow.CancelRequested"/> か <paramref name="cancelBeforeRun"/>）は、
    /// Restore の後、Run の前に Engine へ渡す。取り消された実行の Action を再発行しないため。このとき Engine は終端で載る。</para>
    /// <para>発行済みのまま残った Action は、Module の作者が宣言した配送ポリシーに従う。<c>no-redeliver</c> なら呼ばずに、
    /// 結果不明（<c>action.outcome_unknown</c>）として実行を Failed で終える。配送ポリシーは Engine へ載せる前に確かめ、
    /// 確かめられなければ載せずに例外にする（後で試し直せるように、Engine に何も残さない）。</para>
    /// <para>載せる前に、復元の連続回数を数えて保存する。載せた後に Worker のプロセスが落ちても、回数に残すため。
    /// 上限に達していれば載せない。取り消すときと、待機か合流待ちしか残っていないときは、Action を呼ばないので数えない
    /// （同じ待機への重なった再開や、済んだ合流への子の終了の通知が続いても、待っているだけの実行を失敗にしないため）。</para>
    /// </remarks>
    /// <param name="executionId">実行 UUID。</param>
    /// <param name="execution">投影行（テナント・定義バージョン・status）。</param>
    /// <param name="ct">キャンセル。</param>
    /// <param name="cancelBeforeRun">呼び出し元がこれから Cancel を適用するか。新しく載せるときだけ効く。</param>
    /// <exception cref="ArgumentException">終端未ロード、保存済みのステップが無い、または二重 hydrate。</exception>
    /// <exception cref="NotFoundException">開始したときの定義の版が無いとき。</exception>
    /// <exception cref="InvalidOperationException">開始したときの定義の版を復元できないか、受け付けたときの定義と GraphHash が違うとき。</exception>
    /// <exception cref="CheckpointInvalidException">保存済みの Checkpoint を読めないか、実行が開始したときの定義（GraphHash）と合わないとき。</exception>
    /// <exception cref="CheckpointVersionNewerException">Checkpoint の形式の版が、この Worker より新しいとき。</exception>
    /// <exception cref="ExecutionRestoreLimitExceededException">進まない復元が、連続回数の上限に達していたとき。</exception>
    /// <exception cref="ExecutionOwnershipLostException">所有を持っていないか、失っていたとき。</exception>
    /// <exception cref="ActionDeliveryPolicyUnavailableException">発行済みのまま残った Action の配送ポリシーを確かめられないとき。</exception>
    /// <returns>Engine にランタイムが載ると完了するタスク。</returns>
    public async Task EnsureEngineRuntimeLoadedForMutationAsync(
        Guid executionId,
        ExecutionRow execution,
        CancellationToken ct,
        bool cancelBeforeRun = false)
    {
        ArgumentNullException.ThrowIfNull(execution);
        if (engine.GetSnapshot(executionId.ToString()) is not null)
            return;

        if (ExecutionProjectionStatuses.IsTerminal(execution.Status))
        {
            throw new ArgumentException(
                "The execution is already in a terminal state in the database projection, but there is no in-memory instance in this API process. Cancel or event delivery cannot be applied.");
        }

        var checkpointDocument = await executor.ExecuteReadOnlyAsync(
            (uow, innerCt) => checkpointStore.GetByExecutionIdAsync(uow, executionId, innerCt),
            ct).ConfigureAwait(false);
        if (checkpointDocument is not { CheckpointSeq: > 0 })
        {
            throw new ArgumentException(
                "The execution state is not loaded in this API process and no runtime checkpoint was found.");
        }

        if (checkpointDocument.SchemaVersion > ExecutionRuntimeCheckpoint.CurrentSchemaVersion)
        {
            throw new CheckpointVersionNewerException(
                $"Stored runtime checkpoint for execution '{executionId:D}' has schema version {checkpointDocument.SchemaVersion}, newer than supported {ExecutionRuntimeCheckpoint.CurrentSchemaVersion}.");
        }

        var versionRow = await executor.ExecuteReadOnlyAsync(
            (uow, innerCt) => definitions.GetVersionForExecutionByIdAsync(
                uow,
                execution.TenantId,
                execution.DefinitionVersionId,
                innerCt),
            ct).ConfigureAwait(false);
        if (versionRow is null)
            throw new NotFoundException(ExecutionValidationMessages.DefinitionNotFound);

        var compiled = RestoreCompiledDefinitionFromVersion(versionRow);
        EnsureSameDefinitionAsAccepted(execution, compiled);
        if (!TryParseRuntimeCheckpoint(checkpointDocument.CheckpointJson, out var checkpoint, out var parseError))
        {
            logger.RuntimeCheckpointInvalidForHydrate(
                executionId,
                checkpointDocument.CheckpointJson?.Length ?? 0,
                execution.TenantId);
            if (parseError is not null)
                logger.RuntimeCheckpointDeserializeFailed(parseError, executionId, execution.TenantId);

            throw new CheckpointInvalidException(
                $"Stored runtime checkpoint for execution '{executionId:D}' is empty or invalid and cannot be hydrated.");
        }

        if (!string.Equals(checkpoint.GraphHash, execution.GraphHash, StringComparison.Ordinal))
        {
            throw new CheckpointInvalidException(
                $"Stored runtime checkpoint for execution '{executionId:D}' was created from a different definition than the execution started with.");
        }

        var cancelled = cancelBeforeRun || execution.CancelRequested;
        // 取り消された実行は何も再発行しないので、確かめない（Module が無くても取り消せるようにする）。
        var policies = cancelled ? [] : ResolveDispatchedDeliveryPolicies(execution.TenantId, compiled, checkpoint);
        if (!cancelled)
            await CountRestoreAsync(executionId, checkpointDocument, checkpoint, ct).ConfigureAwait(false);

        var engineExecutionId = executionId.ToString();
        try
        {
            // 載せてから Run が反映されるまでに別の待機の再開が入ると、その再開が発行したノードを、結果の分からない Action として
            // 発行し直してしまう。再開の適用と同じゲートで並べる。Run は反映だけを行い、保存を待たずに戻る。
            using var saveGate = await ExecutionCheckpointService.EnterSaveGateAsync(executionId, ct).ConfigureAwait(false);
            engine.Restore(engineExecutionId, compiled, checkpoint);
            if (cancelled)
                await engine.CancelAsync(engineExecutionId).ConfigureAwait(false);

            engine.Run(engineExecutionId, stateName => policies[stateName]);
        }
        catch (InvalidOperationException ex)
            when (ex is not (CheckpointInvalidException or CheckpointVersionNewerException))
        {
            // 二重 hydrate 等はクライアント向け 422（ArgumentException）へ写像する。
            throw new ArgumentException(ex.Message, ex);
        }
    }

    /// <summary>
    /// 固定した版のコンパイル結果が、実行を受け付けたときの定義と同じか（GraphHash）を確かめる。
    /// </summary>
    /// <remarks>
    /// 最初の開始と Restore の両方で、Action を呼ぶ前に使う。受け付けた後に、コンパイル結果の変わる版へ更新されても、
    /// 違う内容の定義で動かさないため。違えば直らない失敗（復元の失敗）にする。
    /// </remarks>
    /// <param name="execution">受け付けた実行。</param>
    /// <param name="compiled">固定した版のコンパイル結果。</param>
    /// <exception cref="InvalidOperationException">GraphHash が違うか、実行に GraphHash が無いとき。</exception>
    internal static void EnsureSameDefinitionAsAccepted(ExecutionRow execution, CompiledWorkflowDefinition compiled)
    {
        if (!string.Equals(execution.GraphHash, GraphHasher.Compute(compiled), StringComparison.Ordinal))
            throw new InvalidOperationException(ExecutionValidationMessages.StoredDefinitionVersionInvalid);
    }

    /// <summary>これから復元することを数え、進み具合の比べる元を控える。上限に達していれば載せない。</summary>
    private async Task CountRestoreAsync(
        Guid executionId,
        ExecutionCheckpointDocument document,
        ExecutionRuntimeCheckpoint checkpoint,
        CancellationToken ct)
    {
        var completedNodeCount = ExecutionOwnershipTracker.CountCompletedNodes(checkpoint);
        if (IsParked(checkpoint))
        {
            // 前に数えた回数が残っていることがある。この後に進んだら 0 に戻せるように、比べる元だけは控える。
            ownership.SetRestoredProgress(executionId, completedNodeCount);
            return;
        }

        var limit = restoreOptions.Value.MaxConsecutiveRestores;
        if (document.RestoreCount >= limit)
        {
            throw new ExecutionRestoreLimitExceededException(
                $"Execution '{executionId:D}' was restored {document.RestoreCount} times in a row without completing a node (limit {limit}).");
        }

        var generation = ownership.RequireEngineGeneration(executionId);
        var counted = await executor.ExecuteReadCommittedAsync(
                (uow, innerCt) => checkpointStore.TryCountRestoreAsync(uow, executionId, generation, innerCt),
                ct)
            .ConfigureAwait(false);
        if (counted is null)
            throw ExecutionOwnershipLostException.ForGeneration(executionId, generation);

        ownership.SetRestoredProgress(executionId, completedNodeCount);
    }

    /// <summary>載せても待機か合流待ちに戻るだけで、Action を呼ばない断面か。</summary>
    private static bool IsParked(ExecutionRuntimeCheckpoint checkpoint) =>
        checkpoint.Phase is ExecutionPhase.Parked
        && checkpoint.Graph.Nodes.All(node => node.State is not NodeState.Dispatched);

    /// <summary>発行済みのまま残った Action の State だけ、配送ポリシーを確かめる。</summary>
    /// <param name="tenantId">実行のテナント ID。</param>
    /// <param name="compiled">実行が開始したときの版の定義。</param>
    /// <param name="checkpoint">復元する Checkpoint。</param>
    /// <returns>State 名 → 配送ポリシー。</returns>
    private Dictionary<string, ActionDeliveryPolicy> ResolveDispatchedDeliveryPolicies(
        Guid tenantId,
        CompiledWorkflowDefinition compiled,
        ExecutionRuntimeCheckpoint checkpoint) =>
        checkpoint.Graph.Nodes
            .Where(node => node.State is NodeState.Dispatched)
            .Select(node => node.NodeName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                stateName => stateName,
                stateName => deliveryPolicies.Resolve(tenantId, compiled, stateName),
                StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 永続 checkpoint JSON を hydrate 用に検証・デシリアライズする。
    /// </summary>
    /// <remarks>
    /// <c>BeginOwnedSessionAsync</c> の seed <c>{}</c> や必須欠落は不正とし、Import しない。
    /// </remarks>
    /// <param name="checkpointJson">永続化された checkpoint JSON。</param>
    /// <param name="checkpoint">成功時のデシリアライズ結果。</param>
    /// <param name="parseError">JSON 例外時のみ設定。形式不正（必須欠落）は null。</param>
    /// <returns>hydrate 可能なとき true。</returns>
    internal static bool TryParseRuntimeCheckpoint(
        string? checkpointJson,
        out ExecutionRuntimeCheckpoint checkpoint,
        out Exception? parseError)
    {
        checkpoint = null!;
        parseError = null;

        if (string.IsNullOrWhiteSpace(checkpointJson))
            return false;

        var trimmed = checkpointJson.Trim();
        if (trimmed is "{}" or "null")
            return false;

        try
        {
            var parsed = JsonSerializer.Deserialize<ExecutionRuntimeCheckpoint>(
                checkpointJson,
                JsonSerializerProfiles.CamelCase);
            if (parsed is null
                || string.IsNullOrWhiteSpace(parsed.ExecutionId)
                || string.IsNullOrWhiteSpace(parsed.DefinitionName)
                || parsed.ActiveStates is null
                || parsed.Graph is null
                || parsed.Join is null
                || parsed.Context is null
                || parsed.PendingWaits is null)
            {
                return false;
            }

            // 物理 Join 待ち中は ActiveStates / PendingWaits が空の正規断面になり得る（Fork Unload 後）。
            // 空配列だけでは破損とみなさない（seed "{}" は上で拒否済み）。

            checkpoint = parsed;
            return true;
        }
        catch (JsonException ex)
        {
            parseError = ex;
            return false;
        }
    }

    /// <summary>
    /// 永続化された定義バージョンからコンパイル済み定義を復元する。
    /// </summary>
    private CompiledWorkflowDefinition RestoreCompiledDefinitionFromVersion(DefinitionVersionRow versionRow)
    {
        try
        {
            return compiler.RestoreFromStoredVersion(versionRow.SourceYaml, versionRow.CompiledJson);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException(ExecutionValidationMessages.StoredDefinitionVersionInvalid, ex);
        }
    }
}
