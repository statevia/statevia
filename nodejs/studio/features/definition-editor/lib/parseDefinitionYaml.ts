import { isCollection, LineCounter, parseDocument, visit } from "yaml";
import type { Document, Node } from "yaml";
import { DEFINITION_YAML_MAX_NESTING_DEPTH } from "@/shared/lib/validation/formRules";
import { NODE_TYPES } from "./types";
import type {
  DefinitionGraphActionRetry,
  DefinitionGraphDocument,
  DefinitionGraphEdge,
  DefinitionGraphMeta,
  DefinitionGraphNode,
  DefinitionGraphWaitSubscribeEntry,
  EdgeCondition,
  NodeType,
  ParseDefinitionYamlResult
} from "./types";
import type { DefinitionEditorFeatureUiText } from "../i18n/types";

/** 定義エディタのグラフの文言の型。メッセージのオプションはここから必要な関数だけを取る。 */
type DefinitionEditorGraphUiText = DefinitionEditorFeatureUiText["definitionEditor"]["graph"];

/** YAML パースエラーメッセージのオプション。 */
export type ParseDefinitionYamlMessageOptions = Pick<
  DefinitionEditorGraphUiText,
  | "rootObjectRequired"
  | "nodesArrayRequired"
  | "aliasNotSupported"
  | "nestedTooDeeply"
>;

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

function isNodeType(value: string): value is NodeType {
  return NODE_TYPES.includes(value as (typeof NODE_TYPES)[number]);
}

function parseNodeType(value: unknown): NodeType | null {
  if (typeof value !== "string") {
    return null;
  }
  const normalized = value.trim();
  return isNodeType(normalized) ? normalized : null;
}

function parseCondition(value: unknown): EdgeCondition | undefined {
  if (!isRecord(value)) {
    return undefined;
  }
  const path = typeof value.path === "string" ? value.path : "";
  const op = typeof value.op === "string" ? value.op : "";
  return {
    path,
    op,
    value: value.value
  };
}

/** `to` が文字列または `{ name }` のとき遷移先ノード名を返す（ローダー ResolveEdgeTargetId と整合）。 */
function resolveEdgeToName(raw: unknown): string {
  if (typeof raw === "string") {
    return raw;
  }
  if (isRecord(raw) && typeof raw.name === "string") {
    return raw.name;
  }
  return "";
}

function parseEdge(value: unknown): DefinitionGraphEdge | null {
  if (!isRecord(value)) {
    return null;
  }
  const to = resolveEdgeToName(value.to);
  const order = typeof value.order === "number" ? value.order : undefined;
  const isDefault = value.default === true;
  return {
    to,
    when: parseCondition(value.when),
    order,
    default: isDefault || undefined
  };
}

function parseVersion(value: unknown): number {
  if (typeof value === "number" && Number.isFinite(value)) {
    return value;
  }
  if (typeof value === "string") {
    const trimmed = value.trim();
    if (!trimmed) {
      return 1;
    }
    const parsed = Number.parseInt(trimmed, 10);
    return Number.isFinite(parsed) ? parsed : 1;
  }
  return 1;
}

/** action ノードの error 遷移先を設定する。 */
function applyActionErrorField(node: DefinitionGraphNode, value: Record<string, unknown>): void {
  if (node.type !== "action") {
    return;
  }
  const errorTarget = resolveEdgeToName(value.error);
  if (errorTarget.trim().length > 0) {
    node.error = errorTarget;
  }
}

/** wait.events マップを文字列値のみ残して設定する。 */
function applyWaitEventsField(node: DefinitionGraphNode, value: Record<string, unknown>): void {
  if (!isRecord(value.events)) {
    return;
  }
  const events: Record<string, string> = {};
  for (const [eventName, rawTarget] of Object.entries(value.events)) {
    if (typeof rawTarget === "string") {
      events[eventName] = rawTarget;
    }
  }
  node.events = events;
}

/**
 * nodes YAML の `subscribe` 配列をドキュメントへ載せる。
 * 非オブジェクト要素は空 topic / next の行として残し、ファイル全体は失敗させない。
 */
function applyWaitSubscribeField(node: DefinitionGraphNode, value: Record<string, unknown>): void {
  if (!Array.isArray(value.subscribe)) {
    return;
  }
  node.subscribe = value.subscribe.map((entry) => parseWaitSubscribeEntry(entry));
}

/**
 * Subscribe 配列要素を文字列フィールドとして保持する。
 *
 * @param entry YAML の 1 要素
 * @returns topic / key / next。非オブジェクトは空行
 */
function parseWaitSubscribeEntry(entry: unknown): DefinitionGraphWaitSubscribeEntry {
  if (!isRecord(entry)) {
    return { topic: "", next: "" };
  }
  const topic = typeof entry.topic === "string" ? entry.topic : "";
  const next = typeof entry.next === "string" ? entry.next : "";
  const key = typeof entry.key === "string" ? entry.key : undefined;
  if (key === undefined || key.trim().length === 0) {
    return { topic, next };
  }
  return { topic, key, next };
}

/** join.mode が all のときのみ設定する。 */
function applyJoinModeField(node: DefinitionGraphNode, value: Record<string, unknown>): void {
  if (node.type !== "join") {
    return;
  }
  const modeRaw = value.mode;
  if (typeof modeRaw === "string" && modeRaw.trim().toLowerCase() === "all") {
    node.mode = "all";
  }
}

function applyOptionalNodeFields(node: DefinitionGraphNode, value: Record<string, unknown>): void {
  if (typeof value.action === "string") {
    node.action = value.action;
  }
  applyActionErrorField(node, value);
  if (typeof value.event === "string") {
    node.event = value.event;
  }
  applyWaitEventsField(node, value);
  applyWaitSubscribeField(node, value);
  if (typeof value.next === "string") {
    node.next = value.next;
  }
  if (Array.isArray(value.branches)) {
    node.branches = value.branches.filter((entry): entry is string => typeof entry === "string");
  }
  if (Array.isArray(value.edges)) {
    node.edges = value.edges
      .map((edge) => parseEdge(edge))
      .filter((edge): edge is DefinitionGraphEdge => edge !== null);
  }
  if (typeof value.input === "string" || isRecord(value.input)) {
    node.input = value.input;
  }
  const bindings = parseNodeBindings(value.bindings);
  if (bindings !== undefined) {
    node.bindings = bindings;
  }
  applyActionRetryAndOutputFields(node, value);
  applyJoinModeField(node, value);
}

/**
 * action ノードの `retry` と `output` をドキュメントへ載せる。編集フォームは作らない。
 * action 以外のノードと、空の値は載せない。
 * @param node 組み立て中のノード。
 * @param value YAML のノード。
 */
function applyActionRetryAndOutputFields(node: DefinitionGraphNode, value: Record<string, unknown>): void {
  if (node.type !== "action") {
    return;
  }
  const retry = parseActionRetry(value.retry);
  if (retry !== undefined) {
    node.retry = retry;
  }
  if (typeof value.output === "string" && value.output.trim().length > 0) {
    node.output = value.output;
  }
}

/**
 * `retry` の `limit` / `backoff` / `errors` を読む。ローダーの `ParseRetryDefinition` と同じ 3 項目に限る。
 * `limit` は整数か整数の文字列（ローダーと同じく数として読む）。`errors` はスカラーの要素を文字列にする。
 * @param value YAML の retry。
 * @returns 1 項目以上あるときだけ返す。
 */
function parseActionRetry(value: unknown): DefinitionGraphActionRetry | undefined {
  if (!isRecord(value)) {
    return undefined;
  }
  const limit = parseRetryLimit(value.limit);
  const backoff = typeof value.backoff === "string" && value.backoff.trim().length > 0 ? value.backoff : undefined;
  const errors = Array.isArray(value.errors)
    ? value.errors
        .filter((entry): entry is string | number | boolean =>
          ["string", "number", "boolean"].includes(typeof entry)
        )
        .map(String)
    : undefined;
  if (limit === undefined && backoff === undefined && errors === undefined) {
    return undefined;
  }
  return {
    ...(limit === undefined ? {} : { limit }),
    ...(backoff === undefined ? {} : { backoff }),
    ...(errors === undefined ? {} : { errors })
  };
}

/**
 * `retry.limit` を整数として読む。
 * @param value YAML の limit。
 * @returns 整数または整数の文字列なら数。それ以外は undefined。
 */
function parseRetryLimit(value: unknown): number | undefined {
  if (typeof value === "number") {
    return Number.isInteger(value) ? value : undefined;
  }
  if (typeof value === "string" && /^[+-]?\d+$/.test(value.trim())) {
    return Number.parseInt(value.trim(), 10);
  }
  return undefined;
}

/**
 * `workflow.modules` の文字列の値だけを読む。import 値は分解せず、版レンジ（`@` 以降）も文字列のまま残す。
 * @param value YAML の workflow.modules。
 * @returns 1 件以上あるときだけ返す。
 */
function parseWorkflowModules(value: unknown): Record<string, string> | undefined {
  return parseBindingNameMap(value);
}

/**
 * bindings の文字列マップだけを残す。編集フォームは作らない。
 * @param value YAML の bindings。
 * @returns secrets / variables。どちらも無ければ undefined。
 */
function parseNodeBindings(value: unknown): DefinitionGraphNode["bindings"] | undefined {
  if (!isRecord(value)) {
    return undefined;
  }
  const secrets = parseBindingNameMap(value.secrets);
  const variables = parseBindingNameMap(value.variables);
  if (secrets === undefined && variables === undefined) {
    return undefined;
  }
  return {
    ...(secrets === undefined ? {} : { secrets }),
    ...(variables === undefined ? {} : { variables })
  };
}

/**
 * スロット名から参照名への文字列マップを読む。
 * @param value secrets または variables。
 * @returns 1 件以上あるときだけ返す。
 */
function parseBindingNameMap(value: unknown): Record<string, string> | undefined {
  if (!isRecord(value)) {
    return undefined;
  }
  const names = Object.entries(value).filter(
    (entry): entry is [string, string] => typeof entry[1] === "string"
  );
  if (names.length === 0) {
    return undefined;
  }
  return Object.fromEntries(names);
}

function parseNode(value: unknown): DefinitionGraphNode | null {
  if (!isRecord(value)) {
    return null;
  }
  const name = typeof value.name === "string" ? value.name : "";
  const type = parseNodeType(value.type);
  if (!name || type == null) {
    return null;
  }
  const node: DefinitionGraphNode = { name, type };
  applyOptionalNodeFields(node, value);
  return node;
}

function parseLayoutRecord(raw: unknown): Record<string, { x: number; y: number }> | null {
  if (!isRecord(raw)) {
    return null;
  }
  const graphPositions: Record<string, { x: number; y: number }> = {};
  for (const [nodeName, val] of Object.entries(raw)) {
    if (!nodeName.trim() || !isRecord(val)) {
      continue;
    }
    const x = typeof val.x === "number" && Number.isFinite(val.x) ? val.x : null;
    const y = typeof val.y === "number" && Number.isFinite(val.y) ? val.y : null;
    if (x != null && y != null) {
      graphPositions[nodeName] = { x, y };
    }
  }
  return Object.keys(graphPositions).length > 0 ? graphPositions : null;
}

function buildDocumentMeta(root: Record<string, unknown>): DefinitionGraphMeta | undefined {
  const metaLayout = isRecord(root.meta) ? parseLayoutRecord((root.meta as DefinitionGraphMeta).layout) : null;
  const legacyGraphPositions = parseLayoutRecord(root.graphPositions);
  const mergedLayout: Record<string, { x: number; y: number }> = {};
  if (legacyGraphPositions) {
    Object.assign(mergedLayout, legacyGraphPositions);
  }
  if (metaLayout) {
    Object.assign(mergedLayout, metaLayout);
  }
  return Object.keys(mergedLayout).length > 0 ? { layout: mergedLayout } : undefined;
}

/**
 * サーバーが拒否する構造（エイリアスと深すぎるネスト）のうち、最初のものの診断を返す。無ければ null。
 * 自分自身を指すエイリアスは循環したオブジェクトになり、深いネストは後段の再帰でスタックを使い切るため、`toJS()` の前に調べる。
 */
function diagnoseUnsupportedStructure(
  parsed: Document.Parsed,
  lineCounter: LineCounter,
  options: ParseDefinitionYamlMessageOptions
): string | null {
  let diagnostic: string | null = null;
  const report = (node: Node, toMessage: (line: number) => string) => {
    diagnostic = toMessage(lineCounter.linePos(node.range?.[0] ?? 0).line);
    return visit.BREAK;
  };
  visit(parsed, {
    Alias: (_key, node) => report(node, options.aliasNotSupported),
    Collection: (_key, node, path) =>
      path.filter(isCollection).length >= DEFINITION_YAML_MAX_NESTING_DEPTH
        ? report(node, (line) => options.nestedTooDeeply(line, DEFINITION_YAML_MAX_NESTING_DEPTH))
        : undefined
  });
  return diagnostic;
}

/**
 * YAML テキストを DefinitionGraphDocument へ変換する。
 * ここでは構文・基本形のみを扱い、ドメイン整合性検証は呼び出し側で行う。
 * エイリアスを含む YAML と、ネストが深すぎる YAML は、サーバーと同じく受け付けない。
 */
export function parseDefinitionYaml(
  yamlText: string,
  options: ParseDefinitionYamlMessageOptions
): ParseDefinitionYamlResult {
  const lineCounter = new LineCounter();
  const parsed = parseDocument(yamlText, { prettyErrors: false, lineCounter });
  if (parsed.errors.length > 0) {
    return {
      document: null,
      diagnostics: parsed.errors.map((error) => error.message)
    };
  }
  const unsupportedDiagnostic = diagnoseUnsupportedStructure(parsed, lineCounter, options);
  if (unsupportedDiagnostic !== null) {
    return {
      document: null,
      diagnostics: [unsupportedDiagnostic]
    };
  }
  const root = parsed.toJS() as unknown;
  if (!isRecord(root)) {
    return {
      document: null,
      diagnostics: [options.rootObjectRequired()]
    };
  }

  const workflow = isRecord(root.workflow) ? root.workflow : {};
  const nameTrim =
    typeof workflow.name === "string" && workflow.name.trim().length > 0 ? workflow.name.trim() : undefined;
  const idTrim =
    typeof workflow.id === "string" && workflow.id.trim().length > 0 ? workflow.id.trim() : undefined;
  const workflowName = nameTrim ?? idTrim ?? "Unnamed";

  if (!Array.isArray(root.nodes)) {
    return {
      document: null,
      diagnostics: [options.nodesArrayRequired()]
    };
  }

  const nodes = root.nodes
    .map((entry) => parseNode(entry))
    .filter((entry): entry is DefinitionGraphNode => entry !== null);

  const version = parseVersion(root.version);
  const meta = buildDocumentMeta(root);

  const workflowDoc: DefinitionGraphDocument["workflow"] = { name: workflowName };
  if (idTrim !== undefined) {
    workflowDoc.id = idTrim;
  }
  if (typeof workflow.description === "string" && workflow.description.trim().length > 0) {
    workflowDoc.description = workflow.description.trim();
  }
  const modules = parseWorkflowModules(workflow.modules);
  if (modules !== undefined) {
    workflowDoc.modules = modules;
  }

  const document: DefinitionGraphDocument = {
    version,
    workflow: workflowDoc,
    nodes,
    ...(meta ? { meta } : {})
  };

  return {
    document,
    diagnostics: []
  };
}
