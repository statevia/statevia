using Statevia.Core.Application.Contracts.Auditing;
using Statevia.Core.Application.Contracts.Validation;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Statevia.Core.Application.Contracts.Services;

/// <summary>
/// 冪等コマンドの HTTP メタデータ（dedup キー組み立て用）。
/// </summary>
/// <param name="Method">HTTP メソッド、<c>WORKER</c>、またはスケジュール発火の <c>SCHEDULER</c>。</param>
/// <param name="Path">リクエストパス（クエリなし）。</param>
/// <param name="ParentExecutionId">組み込み workflow Action の親実行 ID。HTTP Start では省略する。</param>
/// <param name="ScheduleId">スケジュール発火の対象 ID。HTTP / Worker の Start では null。</param>
/// <param name="AuditOrigin">
/// 監査イベントに残す Actor と相関 ID。テナント文脈の Principal と違う Actor を残す経路（定期実行の発火、
/// HTTP で受け付けた work item を処理する Worker）だけ指定する。null なら今の要求から決める。
/// </param>
/// <param name="PublishingExecutionId">
/// Builtin <c>event.publish</c> の Resume を処理するときの、発行した実行。EventPublished のペイロードに残す。それ以外は null。
/// </param>
/// <param name="WorkItemId">Worker が処理している work item の ID。取り直した再開を二度適用しないために使う。Worker 以外では null。</param>
public sealed record CommandRequestContext(
    string Method,
    string Path,
    Guid? ParentExecutionId = null,
    Guid? ScheduleId = null,
    AuditOrigin? AuditOrigin = null,
    Guid? PublishingExecutionId = null,
    Guid? WorkItemId = null);

/// <summary>POST /v1/executions のリクエスト本文。</summary>
public class StartExecutionRequest : IValidatableObject
{
    /// <summary>開始に用いる定義 ID（display または UUID）。</summary>
    [Required(ErrorMessage = "definitionId is required")]
    [NotWhitespace(ErrorMessage = "definitionId is required")]
    public string DefinitionId { get; set; } = "";

    /// <summary>開始に用いる版番号（省略時は latestVersion）。</summary>
    [JsonPropertyName("definitionVersion")]
    public int? DefinitionVersion { get; set; }

    /// <summary>開始に用いる版 UUID（definitionVersion より優先）。</summary>
    [JsonPropertyName("definitionVersionId")]
    public Guid? DefinitionVersionId { get; set; }

    /// <summary>実行開始時の入力（任意）。</summary>
    public JsonElement? Input { get; set; }

    /// <summary>
    /// 開始状態名（省略時は定義の InitialState）。
    /// Hosted の Fork 子 execution が分岐先頭から開始するときに使う。
    /// </summary>
    [JsonPropertyName("initialState")]
    public string? InitialState { get; set; }

    /// <inheritdoc />
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (string.IsNullOrWhiteSpace(InitialState))
            yield break;

        var trimmedState = InitialState.Trim();
        if (!IdentifierConstraints.IsValid(trimmedState, IdentifierConstraints.StateNameMaxLength))
            yield return new ValidationResult(IdentifierConstraints.FormatErrorMessage, [nameof(InitialState)]);
    }
}

/// <summary>POST …/events のリクエスト本文。</summary>
public class PublishEventRequest
{
    /// <summary>発行するイベント名。</summary>
    [Required(ErrorMessage = "name is required")]
    [NotWhitespace(ErrorMessage = "name is required")]
    [MaxLength(IdentifierConstraints.EventNameMaxLength)]
    [RegularExpression(IdentifierConstraints.AllowedPattern, ErrorMessage = IdentifierConstraints.FormatErrorMessage)]
    public string Name { get; set; } = "";
}

/// <summary>ワークフロー一覧・単票の JSON 応答形。</summary>
public class ExecutionResponse
{
    /// <summary>表示用ワークフロー ID。</summary>
    [JsonPropertyName("displayId")]
    public string DisplayId { get; set; } = "";

    /// <summary>ワークフローのリソース UUID。</summary>
    [JsonPropertyName("resourceId")]
    public Guid ResourceId { get; set; }

    /// <summary>定義グラフ ID。</summary>
    [JsonPropertyName("graphId")]
    public string GraphId { get; set; } = "";

    /// <summary>状態文字列。</summary>
    [JsonPropertyName("status")]
    public string Status { get; set; } = "";

    /// <summary>開始日時（UTC）。</summary>
    [JsonPropertyName("startedAt")]
    public DateTime StartedAt { get; set; }

    /// <summary>最終更新日時（UTC）。</summary>
    [JsonPropertyName("updatedAt")]
    public DateTime? UpdatedAt { get; set; }

    /// <summary>キャンセル要求フラグ。</summary>
    [JsonPropertyName("cancelRequested")]
    public bool CancelRequested { get; set; }

    /// <summary>待機中か。実行ステータスの値ではない。</summary>
    /// <remarks>
    /// 自身または子孫の物理子 Execution が、人や外部の入力を待つ Wait（<c>EventWait</c> / <c>CallbackWait</c>）を持つ <c>ACTIVE</c> の実行で <see langword="true"/>。
    /// 期限で自動に再開する <c>DelayWait</c> は数えない。投影（<c>execution_waits</c>）から読むため、グラフより遅れることがある。開始の 201 では常に <see langword="false"/>。
    /// </remarks>
    [JsonPropertyName("waiting")]
    public bool Waiting { get; set; }

    /// <summary>グラフが、実行の記録に追いついているか。単体の取得（<c>GET /v1/executions/{id}</c>）だけが値を入れる。</summary>
    /// <remarks>
    /// 終端の実行で <see langword="true"/> なら、この応答の後に読むグラフは最終のもの。<see langword="false"/> なら、グラフはあとで変わる。
    /// 終端でない実行では、保存済みの最後のステップまでグラフに出ていれば、Worker が動かしている間も <see langword="true"/>。一覧と開始の 201 では <see langword="null"/>。
    /// 終端の実行では、合成して返す分岐の子孫のグラフも追いついてから <see langword="true"/> になる。
    /// </remarks>
    [JsonPropertyName("graphUpToDate")]
    public bool? GraphUpToDate { get; set; }
}

/// <summary><c>GET /v1/executions/counts</c> の応答。ルートの実行だけを数える。</summary>
/// <remarks>
/// 範囲は実行の一覧と同じ。待機中は <see cref="ExecutionResponse.Waiting"/> と同じ判定、要対応は待機中または <c>FAILED</c>（期間で区切らない）。
/// 一覧とは別の呼び出しのため、間に書き込みがあれば一覧の件数と一致しないことがある。
/// </remarks>
public sealed class ExecutionCountsResponse
{
    /// <summary>全体の件数。</summary>
    [JsonPropertyName("total")]
    public int Total { get; init; }

    /// <summary>実行ステータス（契約の値）ごとの件数。</summary>
    [JsonPropertyName("byStatus")]
    public required ExecutionStatusCountsResponse ByStatus { get; init; }

    /// <summary>待機中の件数。</summary>
    [JsonPropertyName("waiting")]
    public int Waiting { get; init; }

    /// <summary>要対応（待機中または <c>FAILED</c>）の件数。</summary>
    [JsonPropertyName("needsAttention")]
    public int NeedsAttention { get; init; }
}

/// <summary>実行ステータス（契約の値）ごとの件数。5 つの和は <see cref="ExecutionCountsResponse.Total"/> と等しい。</summary>
public sealed class ExecutionStatusCountsResponse
{
    /// <summary><c>ACTIVE</c> の件数。</summary>
    [JsonPropertyName("ACTIVE")]
    public int Active { get; init; }

    /// <summary><c>COMPLETED</c> の件数。</summary>
    [JsonPropertyName("COMPLETED")]
    public int Completed { get; init; }

    /// <summary><c>FAILED</c> の件数。</summary>
    [JsonPropertyName("FAILED")]
    public int Failed { get; init; }

    /// <summary><c>CANCELED</c> の件数。</summary>
    [JsonPropertyName("CANCELED")]
    public int Canceled { get; init; }

    /// <summary><c>UNKNOWN</c>（投影の値が想定外）の件数。</summary>
    [JsonPropertyName("UNKNOWN")]
    public int Unknown { get; init; }
}

/// <summary>UI <c>ExecutionView</c> に近い形（camelCase JSON）。GET …/state 等で返す。</summary>
public sealed class ExecutionViewDto
{
    /// <summary>表示用ワークフロー ID。</summary>
    public string DisplayId { get; init; } = string.Empty;

    /// <summary>ワークフローのリソース UUID。</summary>
    public string ResourceId { get; init; } = string.Empty;

    /// <summary>定義グラフ ID（定義の resource_id の文字列化）。</summary>
    public string GraphId { get; init; } = string.Empty;

    /// <summary>ワークフロー状態文字列（Running 等）。</summary>
    public string Status { get; init; } = string.Empty;

    /// <summary>開始日時（UTC）。</summary>
    public DateTime StartedAt { get; init; }

    /// <summary>最終更新日時（UTC）。未更新なら <see langword="null"/>。</summary>
    public DateTime? UpdatedAt { get; init; }

    /// <summary>キャンセル要求が出ているか。</summary>
    public bool CancelRequested { get; init; }

    /// <summary>実行ノードの一覧。</summary>
    public IReadOnlyList<ExecutionViewNodeDto> Nodes { get; init; } = Array.Empty<ExecutionViewNodeDto>();
}

/// <summary>実行ビュー上の 1 ノード。</summary>
public sealed class ExecutionViewNodeDto
{
    /// <summary>ExecutionGraph が付与するノード識別子（State への到達ごと）。定義キャンバスのノードキーとは別。</summary>
    public string NodeId { get; init; } = string.Empty;

    /// <summary>ノード名。定義上の StateName と同値（<see cref="NodeId"/> とは別）。</summary>
    public string NodeName { get; init; } = string.Empty;

    /// <summary>ノード種別（例: Action, Wait）。</summary>
    public string NodeType { get; init; } = string.Empty;

    /// <summary>ノードの実行状態。</summary>
    public string Status { get; init; } = string.Empty;

    /// <summary>同じ実行の中で、同じ State に何回目に到達したか（1 始まり）。</summary>
    public int Occurrence { get; init; }

    /// <summary>ワーカー識別子（任意）。</summary>
    public string? WorkerId { get; init; }

    /// <summary>Wait 解除キー（任意。単一イベント時の互換）。</summary>
    public string? WaitKey { get; init; }

    /// <summary>Wait が受付可能なイベント名一覧（任意。複数イベント時）。</summary>
    public IReadOnlyList<string>? AllowedEvents { get; init; }

    /// <summary>実行キャンセルにより打ち切られたか。</summary>
    public bool CanceledByExecution { get; init; }

    /// <summary>ノード入力（デバッグ用途。機密の可能性あり）。</summary>
    public JsonElement? Input { get; init; }

    /// <summary>ノード出力（デバッグ用途。機密の可能性あり）。</summary>
    public JsonElement? Output { get; init; }

    /// <summary>条件遷移の評価情報（ExecutionGraph の conditionRouting をそのまま透過）。</summary>
    public JsonElement? ConditionRouting { get; init; }

    /// <summary>
    /// <c>FAILED</c> のノードの失敗理由（公開コードと許可引数）。理由の無いノードと、本項目より前のグラフでは null で、応答に出さない。
    /// </summary>
    /// <remarks>例外の本文・表示文・入力値は含めない。文は利用側がコードから辞書で引く。</remarks>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionViewNodeFailureDto? Failure { get; init; }
}

/// <summary>実行ビュー上のノードの失敗理由。</summary>
/// <remarks>
/// 実行グラフ JSON の <c>failure</c> と同じ内容である。公開コードは閉じた一覧で、HTTP の <c>error.code</c> とは別。
/// </remarks>
public sealed class ExecutionViewNodeFailureDto
{
    /// <summary>公開コード（例: <c>action.binding.unavailable</c>）。</summary>
    public string Code { get; init; } = string.Empty;

    /// <summary>許可した引数（スロット名や参照名などの識別子）。無ければ空。</summary>
    public IReadOnlyDictionary<string, string> Arguments { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
}

/// <summary>
/// 未完了 Wait の再開キー一覧。
/// </summary>
/// <remarks>
/// <para><c>GET /v1/executions/{id}/waits</c> の本文。正本は graph スナップショット射影。</para>
/// <para>機微 IO 方針: <c>input</c> / <c>output</c> は含めない。</para>
/// </remarks>
public sealed class ExecutionWaitsResponse
{
    /// <summary>未完了 Wait の列。0 件のときは空配列。</summary>
    public IReadOnlyList<ExecutionWaitItemDto> Waits { get; init; } = Array.Empty<ExecutionWaitItemDto>();
}

/// <summary>
/// 1 件の未完了 Wait。
/// </summary>
/// <remarks>
/// <c>exec resume --node</c> には <see cref="NodeId"/>、<c>--event</c> には <see cref="AllowedEvents"/> を使う。
/// </remarks>
public sealed class ExecutionWaitItemDto
{
    /// <summary>実行グラフの opaque ノード ID。</summary>
    public string NodeId { get; init; } = string.Empty;

    /// <summary>定義上の状態名。欠落時は空文字。</summary>
    public string NodeName { get; init; } = string.Empty;

    /// <summary>許可イベント名。null にはしない。0 件は空配列。</summary>
    public IReadOnlyList<string> AllowedEvents { get; init; } = Array.Empty<string>();
}

/// <summary>GET …/events のレスポンス（UI <c>ExecutionEventsResponse</c>）。</summary>
public sealed class ExecutionEventsResponseDto
{
    /// <summary>タイムラインイベントの列。</summary>
    public IReadOnlyList<TimelineEventDto> Events { get; init; } = Array.Empty<TimelineEventDto>();

    /// <summary>さらに後続イベントがあるか。</summary>
    public bool HasMore { get; init; }
}

/// <summary>タイムライン／SSE 用のイベント（UI の <c>ExecutionStreamEvent</c> + seq）。</summary>
public sealed class TimelineEventDto
{
    /// <summary>
    /// タイムライン上のシーケンス番号。
    /// 親 events GET（合成時）では合成通番。個別 execution の永続 seq とは限らない。
    /// </summary>
    public long Seq { get; init; }

    /// <summary>イベント種別。</summary>
    public string Type { get; init; } = string.Empty;

    /// <summary>実行（ワークフロー表示）ID。</summary>
    public string ExecutionId { get; init; } = string.Empty;

    /// <summary>遷移先ノード ID（任意）。</summary>
    public string? To { get; init; }

    /// <summary>遷移元ノード ID（任意）。</summary>
    public string? From { get; init; }

    /// <summary>グラフ差分パッチ（GraphUpdated 時）。</summary>
    public GraphUpdatedPatchDto? Patch { get; init; }

    /// <summary>イベント発生時刻の ISO 文字列（任意）。</summary>
    public string? At { get; init; }
}

/// <summary>GraphUpdated イベント内の patch 本体。</summary>
public sealed class GraphUpdatedPatchDto
{
    /// <summary>更新されたノードの列（任意）。</summary>
    public IReadOnlyList<GraphPatchNodeDto>? Nodes { get; init; }
}

/// <summary>グラフ差分の 1 ノード分。</summary>
public sealed class GraphPatchNodeDto
{
    /// <summary>実行ノード ID。</summary>
    public string NodeId { get; init; } = string.Empty;

    /// <summary>ノード名（任意）。定義上の StateName と同値。</summary>
    public string? NodeName { get; init; }

    /// <summary>ノード状態（任意）。</summary>
    public string? Status { get; init; }

    /// <summary>同じ実行の中で、同じ State に何回目に到達したか（任意。1 始まり）。</summary>
    public int? Occurrence { get; init; }

    /// <summary>ワーカー ID（任意）。</summary>
    public string? WorkerId { get; init; }

    /// <summary>Wait キー（任意）。</summary>
    public string? WaitKey { get; init; }

    /// <summary>Wait が受付可能なイベント名一覧（任意）。</summary>
    public IReadOnlyList<string>? AllowedEvents { get; init; }

    /// <summary>実行キャンセルフラグ（任意）。</summary>
    public bool? CanceledByExecution { get; init; }
}

/// <summary>POST …/nodes/…/resume のリクエスト本文。</summary>
public sealed class ResumeNodeRequest
{
    /// <summary>Wait を再開するイベント名（Engine.ResumeWaitNode に渡す）。</summary>
    [Required(ErrorMessage = "resumeKey is required")]
    [NotWhitespace(ErrorMessage = "resumeKey is required")]
    [MaxLength(IdentifierConstraints.EventNameMaxLength)]
    [RegularExpression(IdentifierConstraints.AllowedPattern, ErrorMessage = IdentifierConstraints.FormatErrorMessage)]
    public string ResumeKey { get; init; } = "";
}


/// <summary>契約 4.1 Graph Definition（UI 描画用の構造）。</summary>
public sealed class GraphDefinitionResponse
{
    /// <summary>グラフ ID（定義の display 等）。</summary>
    public string GraphId { get; init; } = string.Empty;

    /// <summary>ノード定義の列。</summary>
    public IReadOnlyList<GraphNodeDefinition> Nodes { get; init; } = Array.Empty<GraphNodeDefinition>();

    /// <summary>辺定義の列。</summary>
    public IReadOnlyList<GraphEdgeDefinition> Edges { get; init; } = Array.Empty<GraphEdgeDefinition>();
}

/// <summary>グラフ上の 1 ノード。</summary>
[System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]
public sealed class GraphNodeDefinition
{
    /// <summary>ノード名（キャンバス上のキー。定義 StateName と同値。JSON <c>nodeName</c>）。</summary>
    public string NodeName { get; init; } = string.Empty;

    /// <summary>ノード種別。</summary>
    public string NodeType { get; init; } = string.Empty;

    /// <summary>表示ラベル。</summary>
    public string Label { get; init; } = string.Empty;
}

/// <summary>グラフ上の 1 辺。</summary>
public sealed class GraphEdgeDefinition
{
    /// <summary>始点ノード名（定義 StateName）。</summary>
    public string From { get; init; } = string.Empty;

    /// <summary>終点ノード名（定義 StateName）。</summary>
    public string To { get; init; } = string.Empty;

    /// <summary>表示ラベル（Wait のイベント名など。未設定時は空）。</summary>
    public string Label { get; init; } = string.Empty;
}
