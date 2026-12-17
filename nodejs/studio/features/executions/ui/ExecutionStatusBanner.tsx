"use client";

import { useUiText } from "@/shared/i18n/uiTextContext";
import { Notice } from "@/shared/ui/Notice";

type ExecutionStatusBannerProps = {
  cancelRequested?: boolean;
  terminal?: boolean;
};

/**
 * 実行状態を要約表示するお知らせ。終了済みは情報、キャンセル要求済みはエラーの色で出す。
 * キャンセルの要求は終了後も残るので、終了済みを優先する（要求と完了が行き違った実行にエラーを出さないため）。
 */
export function ExecutionStatusBanner({ cancelRequested, terminal }: Readonly<ExecutionStatusBannerProps>) {
  const uiText = useUiText();
  if (terminal) {
    return <Notice tone="info" title={uiText.executionStatusBanner.terminalNotice(uiText.entities.execution)} />;
  }
  if (cancelRequested) {
    return (
      <Notice tone="error" title={uiText.executionStatusBanner.cancelRequestedNotice(uiText.actions.cancel, uiText.actions.resume)} />
    );
  }
  return null;
}
