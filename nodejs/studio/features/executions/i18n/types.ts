/**
 * executions feature の i18n 切片型。
 * shared の UiText が合成時に取り込む。
 */
export type ExecutionsFeatureUiText = {
  /** 実行ダッシュボードの文言。 */
  executionDashboard: {
    /** 一覧とグラフを切り替えるセグメントの aria-label。 */
    viewModeLabel: string;
    /** イベント送信ダイアログ（届け先を選んで待機中の実行へイベントを届ける）。 */
    sendEvent: {
      open: string;
      title: string;
      descriptionNone: (executionId: string) => string;
      descriptionSingle: (executionId: string, nodeName: string) => string;
      descriptionMulti: (executionId: string, count: number) => string;
      targetLabel: string;
      nodeOptionLabel: (nodeName: string, eventName: string | null) => string;
      nodeOptionHint: (waitingSince: string | null) => string;
      nodeEventSelectLabel: (nodeName: string) => string;
      executionOptionLabel: string;
      executionOptionHint: string;
      eventNameLabel: string;
      eventNamePlaceholder: string;
      previewNode: (nodeName: string, remainingNodeNames: readonly string[]) => string;
      previewExecution: string;
      submit: string;
      cancel: string;
      sendToNode: string;
      sendThisEvent: string;
    };
    /** 見出しの下の待機のお知らせ。 */
    waitNotice: {
      singleTitle: (nodeName: string) => string;
      singleBody: (eventNames: string) => string;
      multiTitle: (count: number) => string;
      multiBody: string;
      waitingSince: (time: string) => string;
      listLabel: string;
    };
    validation: {
      eventNameTooLong: string;
      eventNameInvalidFormat: string;
    };
    graph: {
      fullscreenEnter: string;
      fullscreenExit: string;
      definitionMissingFallback: string;
    };
    errors: {
      executionNotFound: string;
    };
    toasts: {
      cancelAccepted: string;
      publishAccepted: string;
      resumeAccepted: string;
    };
    replayDisabledReason: string;

  },
  /** 実行のタイムラインの文言。 */
  executionTimeline: {
    title: string;
    backToCurrent: string;
    replayingPastStateMessage: string;
    empty: string;
    loadMore: string;
    errorUnknown: string;

  },
  /** 実行の比較の文言。 */
  executionComparison: {
    title: string;
    executionIdPlaceholder: string;
    executionABaselineLabel: (executionLabel: string) => string;
    executionBLabel: (executionLabel: string) => string;
    kind: {
      onlyLeft: string;
      onlyRight: string;
      diff: string;
    };
    state: {
      notLoaded: string;
    };
    summary: {
      title: string;
      failedOrCancelled: string;
      others: string;
      noDiff: string;
      loadBothToShow: string;
    };

  },
  /** ノードの詳細の文言。 */
  nodeDetail: {
    prompts: {
      loadExecution: (executionLabel: string) => string;
      selectNode: (nodeLabel: string) => string;
    };
    title: (nodeLabel: string) => string;
    meta: {
      type: (nodeType: string) => string;
      nodeName: (nodeName: string) => string;
      nodeId: (id: string) => string;
      occurrence: (occurrence: number) => string;
      waitKey: (waitKey: string) => string;
      /** 受付イベント一覧の表示（カンマ区切り文字列）。 */
      allowedEvents: (events: string) => string;
    };
    waiting: {
      title: string;
      reasonWaitByWaitKeyAndResumeWait: string;
      resumeEventName: (eventName: string) => string;
      /** この実行だけの副操作であることの説明。 */
      subscribeOnlyHint: string;
    };
    cancel: {
      detailTitle: (cancelLabel: string) => string;
      /** キャンセルの理由（API の `cancelReason`）の表示。 */
      reason: (cancelReason: string) => string;
      convergedByExecutionCancel: string;
    };
    failure: {
      title: string;
      noMessage: string;
      /** 公開コードの併記。 */
      code: (code: string) => string;
      /** 一覧に無い公開コード。 */
      unknown: string;
      /** `action.failed`。 */
      actionFailed: string;
      /** `action.binding.rejected`。 */
      bindingRejected: string;
      /** `action.binding.unavailable`。スロット名と参照名は分かるときだけ渡す。 */
      bindingUnavailable: (slot: string | null, bindingName: string | null) => string;
      /** `action.host.not_configured`。 */
      hostNotConfigured: string;
      /** `action.host.busy`。 */
      hostBusy: string;
      /** `action.host.unavailable`。 */
      hostUnavailable: string;
      /** `action.timeout`。 */
      timeout: string;
      /** `action.not_found`。 */
      notFound: string;
      /** `action.sandbox.not_configured`。 */
      sandboxNotConfigured: string;
      /** `action.outcome_unknown`。結果不明。二度届けない宣言の Action の結果を保存する前に、プロセスが止まった。 */
      outcomeUnknown: string;
      /** `execution.restore_failed`。保存済みの実行の記録を読み戻せず、続きを動かせなかった。 */
      executionRestoreFailed: string;
      /** `execution.restore_limit_exceeded`。続きを動かし直しても進まず、上限に達した。 */
      executionRestoreLimitExceeded: string;
      /** `execution.value.too_deep`。input / output / vars の値が深すぎて、実行の記録に残せなかった。 */
      executionValueTooDeep: string;
    };
    trace: {
      startedAt: (formattedInstant: string) => string;
      completedAt: (formattedInstant: string) => string;
      duration: (durationText: string) => string;
      durationUnavailable: string;
      outputHeading: string;
      outputEmpty: string;
      inputHeading: string;
      inputEmpty: string;
      conditionRoutingHeading: string;
      conditionRoutingEmpty: string;
    };
    /** 同一状態を何度も訪れたときの詳細ナビ。 */
    visitNavigation: {
      jumpToLatest: string;
      stepNewer: string;
      stepOlder: string;
      jumpToFirst: string;
    };

  },
  /** グラフの凡例の文言。 */
  graphLegend: {
    heading: {
      nodeStatus: string;
      edgeType: string;
    };
    aria: {
      root: string;
      nodeStatus: string;
      edgeType: string;
    };
    edgeKind: {
      nextTraversed: string;
      nextNotTraversed: string;
    };

  },
  /** 実行のヘッダーの文言。 */
  executionHeader: {
    startedAt: (time: string) => string;
    cancelRequested: string;
    compareLabel: string;
    realtimeSseLabel: string;

  },
  /** 実行一覧画面の文言。 */
  executionsPage: {
    pagination: {
      ariaLabel: string;
      currentPage: (page: number) => string;
      prev: string;
      next: string;
    };
    /** 一覧の見出しの下の説明。 */
    description: string;
    filter: {
      all: string;
      definitionInputHint: string;
      definitionLabelWithHint: (definitionLabel: string) => string;
      definitionPlaceholder: string;
      nameInputHint: string;
      search: string;
      /** 並び順の選択欄のラベル。選択肢は項目と順序を組み合わせて作る。 */
      sortLabel: string;
      /** 実行 ID の検索語のチップ。 */
      nameChip: (keyword: string) => string;
      /** 定義 ID のチップ。 */
      definitionChip: (definitionId: string) => string;
      sortByUpdatedAt: string;
      sortByDisplayId: string;
      sortByStartedAt: string;
      needsAttention: string;
      sortOrderDesc: string;
      sortOrderAsc: string;
      invalidName: string;
      invalidDefinitionId: string;
    };
    loading: string;
    listSummary: (totalCount: number, page: number) => string;
    /** 一覧の列の見出し。 */
    columns: {
      status: string;
      execution: string;
      startedAt: string;
      updatedAt: string;
    };
    ingress: {
      open: string;
      title: string;
      topicLabel: string;
      keyLabel: string;
      emptyKey: string;
      fanOutHint: string;
      submit: string;
      cancel: string;
      candidatesUnavailable: string;
      accepted: string;
      invalidTopic: string;
      invalidKey: string;
    };
    empty: string;
    error: string;

  },
  /** 実行の詳細画面の文言。 */
  executionDetailPage: {
    title: string;
    missingExecutionId: string;

  },
  /** 実行のステータスの帯の文言。 */
  executionStatusBanner: {
    cancelRequestedNotice: (cancelLabel: string, resumeLabel: string) => string;
    terminalNotice: (executionLabel: string) => string;

  },
  /** ノード一覧の文言。 */
  nodeList: {
    title: string;
    /** 状態数と、まとめ前の訪問数。同数なら件数だけを出す。 */
    summary: (stateCount: number, visitCount: number) => string;
    /** 同じ状態への訪問数。 */
    visitCount: (count: number) => string;
    /** 展開行の表示名。例: cycle.work.a (1) */
    visitLabel: (nodeName: string, occurrence: number) => string;
    expandVisits: (nodeName: string) => string;
    collapseVisits: (nodeName: string) => string;
    columns: {
      status: string;
      type: string;
      nodeName: string;
      nodeId: string;
      duration: string;
      /** 訪問の開閉列。画面では読み上げ用にだけ出す。 */
      expand: string;
    };
    pagination: {
      ariaLabel: string;
      currentPage: (page: number, pageCount: number) => string;
    };

  },
  /** ノードのグラフの文言。 */
  nodeGraph: {
    meta: {
      type: (nodeType: string) => string;
      occurrence: (occurrence: number) => string;
      waitKey: (waitKey: string) => string;
    };
    aria: {
      /** グラフノードを選択（ドラッグ可能なブロック用。内側に実 button があるため外側は div） */
      selectNode: (displayLabel: string) => string;
    };

  },
  /** ノードの操作の文言。 */
  nodeCommands: {
    resumeDisabledReason: {
      executionNotLoaded: string;
      nodeNotSelected: string;
      executionTerminal: string;
      cancelRequested: string;
      waitingOnly: string;
      /** 受付イベントが無いため Resume できない。 */
      noResumeEvent: string;
    };

  };
};
