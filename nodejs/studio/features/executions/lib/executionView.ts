import type {
  ExecutionDTO,
  ExecutionGraphDTO,
  ExecutionNodeDTO,
  ExecutionView,
  NodeFailureDTO,
  RuntimeGraphEdgeDTO
} from "../types";

/** C# ExecutionGraphResponse のノードを ExecutionNodeDTO に変換（v2）。GET /graph のノード ID は JSON の `nodeId` のみ（Service API 永続スナップショットと一致）。 */
function graphNodeToExecutionNode(n: ExecutionGraphDTO["nodes"][0]): ExecutionNodeDTO {
  const nodeId =
    typeof n.nodeId === "string" && n.nodeId.length > 0 ? n.nodeId : "";
  const nodeName = typeof n.nodeName === "string" ? n.nodeName : "";
  const nodeType = typeof n.nodeType === "string" ? n.nodeType : "";
  const fact = n.fact;
  const startedAt = typeof n.startedAt === "string" ? n.startedAt : undefined;
  const completedAt = typeof n.completedAt === "string" ? n.completedAt : null;
  const input = "input" in n ? n.input : undefined;
  const output = "output" in n ? n.output : undefined;
  const occurrence = parseOccurrence(n);
  const workerId = parseNullableString(n.workerId);
  const waitKey = parseNullableString(n.waitKey);
  const allowedEvents = parseAllowedEvents(n.allowedEvents);
  const factText = toFactText(fact);
  const canceledByExecution = parseCanceledByExecution(n.canceledByExecution, factText);
  const conditionRouting = n.conditionRouting;
  const failure = parseNodeFailure(n.failure);

  const status = resolveNodeStatus(completedAt, factText, nodeType);

  return {
    nodeId,
    nodeName,
    nodeType,
    status,
    occurrence,
    workerId,
    waitKey,
    allowedEvents,
    canceledByExecution,
    startedAt,
    completedAt,
    input,
    output,
    conditionRouting,
    ...(failure === undefined ? {} : { failure })
  };
}

/**
 * グラフの `failure` を読む。コードが空でない文字列のときだけ返し、引数は文字列の値だけを残す。
 * 形の崩れた値は無いものとして扱う（ノード一覧は壊さない）。
 */
function parseNodeFailure(value: unknown): NodeFailureDTO | undefined {
  if (!isRecord(value) || typeof value.code !== "string" || value.code.trim() === "") {
    return undefined;
  }
  const rawArguments = isRecord(value.arguments) ? value.arguments : {};
  const argumentEntries = Object.entries(rawArguments).filter(
    (entry): entry is [string, string] => typeof entry[1] === "string"
  );
  return { code: value.code, arguments: Object.fromEntries(argumentEntries) };
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

function parseOccurrence(node: ExecutionGraphDTO["nodes"][0]): number {
  return typeof node.occurrence === "number" ? node.occurrence : 1;
}

function parseNullableString(value: unknown): string | null {
  return typeof value === "string" ? value : null;
}

/** API の allowedEvents 配列を UI 向けに正規化する（非文字列・空白は除外）。 */
function parseAllowedEvents(value: unknown): string[] | null {
  if (!Array.isArray(value)) return null;
  const events = value
    .filter((entry): entry is string => typeof entry === "string")
    .map((entry) => entry.trim())
    .filter((entry) => entry.length > 0);
  return events.length > 0 ? events : null;
}

function toFactText(fact: unknown): string {
  return typeof fact === "string" ? fact.toLowerCase() : "";
}

function parseCanceledByExecution(value: unknown, factText: string): boolean {
  return typeof value === "boolean" ? value : factText.includes("cancel");
}

/**
 * ノードの表示ステータスを解決する。
 * 未完了の Wait は仕様どおり WAITING（Resume 可否判定と一致させる）。
 */
function resolveNodeStatus(
  completedAt: string | null,
  factText: string,
  nodeType: string
): ExecutionNodeDTO["status"] {
  if (completedAt == null) {
    return nodeType.toLowerCase() === "wait" ? "WAITING" : "RUNNING";
  }
  if (factText.includes("fail")) return "FAILED";
  if (factText.includes("cancel")) return "CANCELED";
  return "SUCCEEDED";
}

function graphEdgeToRuntimeEdge(edge: ExecutionGraphDTO["edges"][0]): RuntimeGraphEdgeDTO | null {
  const from = typeof edge.from === "string" ? edge.from : null;
  const to = typeof edge.to === "string" ? edge.to : null;
  if (!from || !to) return null;
  let type: number | undefined;
  if (typeof edge.type === "number") {
    type = edge.type;
  }
  return { from, to, type };
}

/** ExecutionDTO と graph から ExecutionView を組み立てる（v2）。 */
export function buildExecutionView(
  execution: ExecutionDTO,
  graph: ExecutionGraphDTO | null
): ExecutionView {
  const nodes: ExecutionNodeDTO[] = graph?.nodes?.map(graphNodeToExecutionNode) ?? [];
  const runtimeEdges: RuntimeGraphEdgeDTO[] = (graph?.edges ?? [])
    .map(graphEdgeToRuntimeEdge)
    .filter((edge): edge is RuntimeGraphEdgeDTO => edge != null);
  return {
    ...execution,
    graphId: execution.graphId,
    nodes,
    runtimeEdges
  };
}
