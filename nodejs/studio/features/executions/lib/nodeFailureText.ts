import type { ExecutionsFeatureUiText } from "../i18n/types";
import type { NodeFailureDTO } from "../types";

type NodeFailureUiText = ExecutionsFeatureUiText["nodeDetail"]["failure"];

/**
 * ノードの失敗理由（公開コード）を、辞書の文にする。
 *
 * 引数は `action.binding.unavailable` の `slot` と `bindingName` だけを文に埋め込む。
 * 一覧に無いコードは汎用の文にする（コード自体は別に併記する）。
 * @param failure グラフのノードに残った失敗理由。
 * @param text ノード詳細の失敗情報の辞書。
 * @returns 表示する文。
 */
export function describeNodeFailure(failure: NodeFailureDTO, text: NodeFailureUiText): string {
  switch (failure.code) {
    case "action.failed":
      return text.actionFailed;
    case "action.binding.rejected":
      return text.bindingRejected;
    case "action.binding.unavailable":
      return text.bindingUnavailable(failure.arguments.slot ?? null, failure.arguments.bindingName ?? null);
    case "action.host.not_configured":
      return text.hostNotConfigured;
    case "action.host.busy":
      return text.hostBusy;
    case "action.host.unavailable":
      return text.hostUnavailable;
    case "action.timeout":
      return text.timeout;
    case "action.not_found":
      return text.notFound;
    case "action.sandbox.not_configured":
      return text.sandboxNotConfigured;
    case "action.outcome_unknown":
      return text.outcomeUnknown;
    case "execution.restore_failed":
      return text.executionRestoreFailed;
    case "execution.restore_limit_exceeded":
      return text.executionRestoreLimitExceeded;
    case "execution.value.too_deep":
      return text.executionValueTooDeep;
    default:
      return text.unknown;
  }
}
