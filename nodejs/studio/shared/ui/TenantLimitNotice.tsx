"use client";

import { useEffect, useRef } from "react";
import type { TenantLimitExceeded } from "@/shared/api/tenantLimitError";
import { useUiText } from "@/shared/i18n/uiTextContext";
import { Notice } from "./Notice";

type TenantLimitNoticeProps = Readonly<{
  /** 達した上限。null のときは何も出さない。 */
  exceeded: TenantLimitExceeded | null;
  /** 外枠に足すクラス。 */
  className?: string;
}>;

/**
 * テナント上限（ソフトリミット）に達して作成を拒否されたときの案内。
 * 入力の誤りではないので、入力欄のエラーではなくフォーム全体の注意として出す。
 * 上限の件数と、もう一度試しても通らないこと、上限を上げられるのは運用者だけであることを伝える。
 * 削除を勧める文には、削除が取り消せるか（定義は枠が空くまで復元できない、定期実行は戻せない）も書く。
 * 文はキーごとに選び、知らないキーには共通の文を出す。
 * 案内はフォームや一覧の上部に出る。送信のボタンや一覧の下のほうから操作したときも見えるよう、出たときに案内までスクロールする。
 * @param props 達した上限。
 * @returns 案内。達していなければ null。
 */
export function TenantLimitNotice({ exceeded, className }: TenantLimitNoticeProps) {
  const text = useUiText().tenantLimit;
  const boxRef = useRef<HTMLDivElement>(null);

  useEffect(() => {
    if (exceeded !== null) boxRef.current?.scrollIntoView?.({ block: "nearest" });
  }, [exceeded]);

  if (exceeded === null) return null;

  return (
    <div ref={boxRef} className={className}>
      <Notice tone="warning" title={text.title}>
        <p>{limitMessage(exceeded, text)}</p>
        <p>{text.askOperator}</p>
      </Notice>
    </div>
  );
}

/**
 * 達した上限のキーから本文を選ぶ。
 * @param exceeded 達した上限。
 * @param text 辞書。
 * @returns 本文。
 */
function limitMessage(exceeded: TenantLimitExceeded, text: ReturnType<typeof useUiText>["tenantLimit"]): string {
  if (exceeded.limit === null) return text.unknown;
  switch (exceeded.limitKey) {
    case "tenant.projects":
      return text.projects(exceeded.limit);
    case "tenant.definitions":
      return text.definitions(exceeded.limit);
    case "tenant.schedules":
      return text.schedules(exceeded.limit);
    default:
      return text.unknownWithLimit(exceeded.limit);
  }
}
