using Microsoft.Extensions.Logging;
using Statevia.Core.Application.Infrastructure;
using Statevia.Core.Engine.Abstractions;
using System.Text.Json;

namespace Statevia.Core.Application.Services;

/// <summary>
/// 実行 Engine の Load（checkpoint hydrate）共用ヘルパー。
/// </summary>
/// <remarks>
/// <para>Cancel / Publish / Resume / Recover / Join など複数ドメインから共有する。</para>
/// <para>Unload ゲートや Wait quiesce 待機はドメイン固有のためここに含めない（肥大化防止）。</para>
/// </remarks>
/// <param name="engine">実行エンジン。</param>
/// <param name="compiler">定義コンパイル復元。</param>
/// <param name="definitions">定義リポジトリ。</param>
/// <param name="checkpointStore">runtime checkpoint 永続化。</param>
/// <param name="executor">トランザクション実行。</param>
/// <param name="deliveryPolicies">結果の分からない Action の配送ポリシーの解決。</param>
/// <param name="logger">構造化ログ。</param>
internal sealed class ExecutionEngineSession(
    IExecutionEngine engine,
    IDefinitionCompilerService compiler,
    IDefinitionRepository definitions,
    IExecutionCheckpointStore checkpointStore,
    ICoreTransactionExecutor executor,
    IActionDeliveryPolicyResolver deliveryPolicies,
    ILogger<ExecutionEngineSession> logger)
{
    /// <summary>
    /// ミューテーション前に Engine インスタンスを保証する（未ロードなら checkpoint から hydrate）。
    /// </summary>
    /// <remarks>
    /// <para>終端投影かつメモリ未ロード、または checkpoint 欠落・不正時は例外。二重 hydrate は 422 相当へ写像する。</para>
    /// <para>受け付け済みの Cancel（<see cref="ExecutionRow.CancelRequested"/> か <paramref name="cancelBeforeRun"/>）は、
    /// Restore の後、Run の前に Engine へ渡す。取り消された実行の Action を再発行しないため。このとき Engine は終端で載る。</para>
    /// <para>発行済みのまま残った Action は、Module の作者が宣言した配送ポリシーに従う。<c>no-redeliver</c> なら呼ばずに、
    /// 結果不明（<c>action.outcome_unknown</c>）として実行を Failed で終える。配送ポリシーは Engine へ載せる前に確かめ、
    /// 確かめられなければ載せずに例外にする（後で試し直せるように、Engine に何も残さない）。</para>
    /// </remarks>
    /// <param name="executionId">実行 UUID。</param>
    /// <param name="execution">投影行（テナント・定義バージョン・status）。</param>
    /// <param name="ct">キャンセル。</param>
    /// <param name="cancelBeforeRun">呼び出し元がこれから Cancel を適用するか。新しく載せるときだけ効く。</param>
    /// <exception cref="ArgumentException">終端未ロード、checkpoint 欠落、または二重 hydrate。</exception>
    /// <exception cref="InvalidOperationException">定義バージョン欠落または checkpoint 不正。</exception>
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
        if (checkpointDocument is null)
        {
            throw new ArgumentException(
                "The execution state is not loaded in this API process and no runtime checkpoint was found.");
        }

        var versionRow = await executor.ExecuteReadOnlyAsync(
            (uow, innerCt) => definitions.GetVersionForExecutionByIdAsync(
                uow,
                execution.TenantId,
                execution.DefinitionVersionId,
                innerCt),
            ct).ConfigureAwait(false);
        if (versionRow is null)
        {
            throw new InvalidOperationException(
                $"Definition version '{execution.DefinitionVersionId}' was not found for execution '{executionId}'.");
        }

        var compiled = RestoreCompiledDefinitionFromVersion(versionRow);
        if (!TryParseRuntimeCheckpoint(checkpointDocument.CheckpointJson, out var checkpoint, out var parseError))
        {
            logger.RuntimeCheckpointInvalidForHydrate(
                executionId,
                checkpointDocument.CheckpointJson?.Length ?? 0,
                execution.TenantId);
            if (parseError is not null)
                logger.RuntimeCheckpointDeserializeFailed(parseError, executionId, execution.TenantId);

            throw new InvalidOperationException(
                $"Stored runtime checkpoint for execution '{executionId:D}' is empty or invalid and cannot be hydrated.");
        }

        var cancelled = cancelBeforeRun || execution.CancelRequested;
        // 取り消された実行は何も再発行しないので、確かめない（Module が無くても取り消せるようにする）。
        var policies = cancelled ? [] : ResolveDispatchedDeliveryPolicies(execution.TenantId, compiled, checkpoint);
        var engineExecutionId = executionId.ToString();
        try
        {
            engine.Restore(engineExecutionId, compiled, checkpoint);
            if (cancelled)
                await engine.CancelAsync(engineExecutionId).ConfigureAwait(false);

            engine.Run(engineExecutionId, stateName => policies[stateName]);
        }
        catch (InvalidOperationException ex)
        {
            // 二重 hydrate 等はクライアント向け 422（ArgumentException）へ写像する。
            throw new ArgumentException(ex.Message, ex);
        }
    }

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
