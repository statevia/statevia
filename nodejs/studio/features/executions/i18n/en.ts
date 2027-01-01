import type { ExecutionsFeatureUiText } from "./types";
import { executionsUiTextJa } from "./ja";

/**
 * executions feature の英語辞書切片（未翻訳は ja を継承）。
 */
export const executionsUiTextEn: ExecutionsFeatureUiText = {
  ...executionsUiTextJa,
  executionDashboard: {
    ...executionsUiTextJa.executionDashboard,
    viewModeLabel: "Node view",
    sendEvent: {
      open: "Send event",
      title: "Send event",
      descriptionNone: (executionId: string) => `Send an event to ${executionId}.`,
      descriptionSingle: (executionId: string, nodeName: string) =>
        `${executionId} is waiting for an event at ${nodeName}.`,
      descriptionMulti: (executionId: string, count: number) =>
        `${executionId} is waiting for events at ${count} nodes. Choose where to deliver.`,
      targetLabel: "Deliver to",
      nodeOptionLabel: (nodeName: string, eventName: string | null) =>
        eventName ? `Deliver ${eventName} to ${nodeName}` : `Deliver an event to ${nodeName}`,
      nodeOptionHint: (waitingSince: string | null) =>
        waitingSince ? `Only this node moves on. Waiting since ${waitingSince}.` : "Only this node moves on.",
      nodeEventSelectLabel: (nodeName: string) => `Event to deliver to ${nodeName}`,
      executionOptionLabel: "Send to the execution by event name",
      executionOptionHint: "Sends the event to the execution.",
      eventNameLabel: "Event name",
      eventNamePlaceholder: "event-name",
      previewNode: (nodeName: string, remainingNodeNames: readonly string[]) =>
        remainingNodeNames.length > 0
          ? `Sending moves ${nodeName} on. ${remainingNodeNames.join(", ")} will keep waiting.`
          : `Sending moves ${nodeName} on.`,
      previewExecution:
        "If exactly one wait is waiting for this event, that wait moves on. It is rejected when no wait or more than one wait matches.",
      submit: "Send",
      cancel: "Cancel",
      sendToNode: "Send to this node",
      sendThisEvent: "Send this event",
    },
    waitNotice: {
      singleTitle: (nodeName: string) => `Waiting for an event at ${nodeName}`,
      singleBody: (eventNames: string) => `Moves on when the event ${eventNames} arrives.`,
      multiTitle: (count: number) => `${count} nodes are waiting for events`,
      multiBody: "Each parallel branch is waiting for an event.",
      waitingSince: (time: string) => `since ${time}`,
      listLabel: "Waits",
    },
    validation: {
      eventNameTooLong: "Event name must be within 64 characters.",
      eventNameInvalidFormat: "Event name must start with an ASCII letter and use only ASCII alphanumerics plus . - _.",
    },
    graph: {
      fullscreenEnter: "Fullscreen",
      fullscreenExit: "Exit fullscreen (Esc)",
      definitionMissingFallback: "The definition for this execution was not found, so transitions are drawn as temporary lines.",
    },
    errors: {
      executionNotFound: "The specified execution was not found. Please check the ID.",
    },
    toasts: {
      cancelAccepted: "Cancellation requested.",
      publishAccepted: "Event accepted. It may take a moment to apply.",
      resumeAccepted: "Resume accepted. It may take a moment to apply.",
    },
    replayDisabledReason: "Actions are disabled while replaying.",

  },
  executionTimeline: {
    ...executionsUiTextJa.executionTimeline,
    title: "Event timeline",
    backToCurrent: "Back to current",
    replayingPastStateMessage: 'Showing a past state. Click "Back to current" to return to the latest state.',
    empty: "No events",
    loadMore: "Load more",
    errorUnknown: "An unknown error occurred.",

  },
  executionComparison: {
    ...executionsUiTextJa.executionComparison,
    title: "Compare two executions",
    executionIdPlaceholder: "e.g. a1B2c3D4e5",
    executionABaselineLabel: (executionLabel: string) => `${executionLabel} A (baseline)`,
    executionBLabel: (executionLabel: string) => `${executionLabel} B`,
    kind: {
      onlyLeft: "A only",
      onlyRight: "B only",
      diff: "Diff",
    },
    state: {
      notLoaded: "Not loaded",
    },
    summary: {
      title: "Diff summary",
      failedOrCancelled: "Failed / Cancelled",
      others: "Others",
      noDiff: "No node differences",
      loadBothToShow: "Load A and B to show differences.",
    },

  },
  nodeDetail: {
    ...executionsUiTextJa.nodeDetail,
    prompts: {
      loadExecution: (executionLabel: string) => `Please load ${executionLabel}.`,
      selectNode: (nodeLabel: string) => `Please select ${nodeLabel}.`,
    },
    title: (nodeLabel: string) => `${nodeLabel} detail`,
    meta: {
      type: (nodeType: string) => `Type: ${nodeType}`,
      nodeName: (nodeName: string) => `Node name: ${nodeName}`,
      nodeId: (id: string) => `Node ID: ${id}`,
      occurrence: (occurrence: number) => `Pass: ${occurrence}`,
      waitKey: (waitKey: string) => `Wait key: ${waitKey}`,
      allowedEvents: (events: string) => `Allowed events: ${events}`,
    },
    waiting: {
      title: "Wait details",
      reasonWaitByWaitKeyAndResumeWait: "Reason: waiting for a resume event on the wait key.",
      resumeEventName: (eventName: string) => `Resume event name: ${eventName}`,
      subscribeOnlyHint: "This resumes only this execution, using an event name.\nIt is not delivered to every execution waiting on the same topic / key.",
    },
    cancel: {
      detailTitle: (cancelLabel: string) => `${cancelLabel} details`,
      reason: (cancelReason: string) => `Reason: ${cancelReason}`,
      convergedByExecutionCancel: "Stopped because the execution was canceled.",
    },
    failure: {
      title: "Failure",
      noMessage: "(No message)",
      code: (code: string) => `Code: ${code}`,
      unknown: "The node failed.",
      actionFailed: "The action failed.",
      bindingRejected: "This action runs in the same process, so action bindings cannot be passed to it.",
      bindingUnavailable: (slot: string | null, bindingName: string | null) => {
        if (slot != null && bindingName != null) {
          return `Action binding "${bindingName}" (slot ${slot}) could not be used. Check that it exists and is allowed for this action.`;
        }
        if (slot != null) {
          return `The action binding for slot ${slot} could not be used. Check that it exists and is allowed for this action.`;
        }
        return "An action binding could not be used. Check that it exists and is allowed for this action.";
      },
      hostNotConfigured: "No host is configured to run the action.",
      hostBusy: "The action host had no free capacity in time.",
      hostUnavailable: "Could not connect to the action host.",
      timeout: "The action timed out.",
      notFound: "The action was not found or is not available to this tenant.",
      sandboxNotConfigured: "No sandbox is configured to run the action in isolation.",
      outcomeUnknown:
        "Outcome unknown. The process stopped after calling the action and before saving its result. The action is declared not to run twice, so it was not called again. Check in the external system whether it succeeded. If it did not, start a new execution. If it did, do not simply start a new execution, because it may repeat the same operation. Complete the remaining steps another way, for example manually.",
      executionRestoreFailed:
        "The saved record of this execution could not be read back, so it could not continue. If the action leaves side effects outside Statevia, check their results before starting a new execution.",
      executionRestoreLimitExceeded:
        "This execution was marked as failed because repeated attempts to continue it made no progress. This node is not necessarily the cause: an action may be stopping the process that runs it, a required module may not be loaded, or an infrastructure failure may have persisted. Actions may have been called more than once, so check the results of any external side effects. Fix the cause before starting a new execution. If the cause is unclear, ask an administrator to check the logs.",
      executionValueTooDeep:
        "A value was nested too deeply to be recorded. The limit is 58 levels, including the level a join adds for each branch name and the segments of the $.vars path that output is assigned to. Fix the input or output in the definition, or the value the action returns, before starting a new execution. If the action had already run, also check the results of its side effects.",
    },
    trace: {
      startedAt: (formattedInstant: string) => `Started: ${formattedInstant}`,
      completedAt: (formattedInstant: string) => `Completed: ${formattedInstant}`,
      duration: (durationText: string) => `Duration: ${durationText}`,
      durationUnavailable: "Duration: —",
      outputHeading: "Output",
      outputEmpty: "(None)",
      inputHeading: "Input",
      inputEmpty: "(None)",
      conditionRoutingHeading: "Condition result",
      conditionRoutingEmpty: "(None)",
    },
    visitNavigation: {
      jumpToLatest: "Go to the latest pass",
      stepNewer: "Go one pass newer",
      stepOlder: "Go one pass older",
      jumpToFirst: "Go to the first pass",
    },

  },
  graphLegend: {
    ...executionsUiTextJa.graphLegend,
    heading: {
      nodeStatus: "Node status",
      edgeType: "Transition type",
    },
    aria: {
      root: "Graph legend",
      nodeStatus: "Node status legend",
      edgeType: "Transition type legend",
    },
    edgeKind: {
      nextTraversed: "Taken",
      nextNotTraversed: "Not taken",
    },

  },
  executionHeader: {
    ...executionsUiTextJa.executionHeader,
    startedAt: (time: string) => `Started ${time}`,
    cancelRequested: "Cancel requested",
    compareLabel: "Compare",
    realtimeSseLabel: "Realtime updates",

  },
  executionsPage: {
    ...executionsUiTextJa.executionsPage,
    loading: "Loading executions.",
    listSummary: (totalCount: number, page: number) => `Total ${totalCount} (page ${page})`,
    description: "Check the status of executions started from definitions. Advance waiting executions from the detail page.",
    columns: {
      status: "Status",
      execution: "Execution ID",
      startedAt: "Started",
      updatedAt: "Updated",
    },
    empty: "No executions found.",
    error: "Failed to load executions. Please try again later.",
    pagination: {
      ...executionsUiTextJa.executionsPage.pagination,
      ariaLabel: "Executions pagination",
      currentPage: (page: number) => `Page ${page}`,
      prev: "Prev",
      next: "Next",
    },
    filter: {
      ...executionsUiTextJa.executionsPage.filter,
      all: "All",
      definitionInputHint: "Definition ID or UUID",
      definitionLabelWithHint: (definitionLabel: string) => `${definitionLabel} (ID or UUID)`,
      definitionPlaceholder: "e.g. a1B2c3D4e5",
      nameInputHint: "Execution ID (partial match) or UUID (exact match)",
      search: "Search",
      sortLabel: "Sort",
      nameChip: (keyword: string) => `Execution ID: ${keyword}`,
      definitionChip: (definitionId: string) => `Definition: ${definitionId}`,
      sortByUpdatedAt: "Updated at",
      sortByDisplayId: "ID",
      sortByStartedAt: "Started at",
      needsAttention: "Needs attention (waiting / FAILED)",
      sortOrderDesc: "Descending",
      sortOrderAsc: "Ascending",
      invalidName: "Execution ID allows only ASCII alphanumerics plus . - _ within 100 characters.",
      invalidDefinitionId: "Definition ID allows only ASCII alphanumerics plus - _ within 80 characters.",
    },
    ingress: {
      open: "Event submission",
      title: "Event submission",
      topicLabel: "Topic",
      keyLabel: "Key",
      emptyKey: "No key",
      fanOutHint: "Every execution waiting on the same topic / key may resume.\nThis is not limited to one row in the list.",
      submit: "Send",
      cancel: "Close",
      candidatesUnavailable: "Candidates could not be loaded. You can still type a topic / key.",
      accepted: "Accepted. This succeeds even when no subscription matches.",
      invalidTopic: "Topic must start with a letter and use only ASCII letters, digits, and . _ - within 256 characters.",
      invalidKey: "A non-empty key must start with a letter and use only ASCII letters, digits, and . _ - within 256 characters.",
    },

  },
  executionDetailPage: {
    ...executionsUiTextJa.executionDetailPage,
    title: "Execution detail",
    missingExecutionId: "Execution ID is missing.",

  },
  executionStatusBanner: {
    cancelRequestedNotice: (cancelLabel: string, resumeLabel: string) =>
      `${cancelLabel} has been requested, so actions such as ${resumeLabel} are unavailable.`,
    terminalNotice: (executionLabel: string) => `${executionLabel} is already finished.`,

  },
  nodeList: {
    ...executionsUiTextJa.nodeList,
    title: "Node list",
    summary: (stateCount: number, visitCount: number) =>
      stateCount === visitCount ? `${stateCount} items` : `${stateCount} nodes / ${visitCount} passes`,
    visitCount: (count: number) => `${count} passes`,
    visitLabel: (nodeName: string, occurrence: number) => `${nodeName} (pass ${occurrence})`,
    expandVisits: (nodeName: string) => `Expand passes of ${nodeName}`,
    collapseVisits: (nodeName: string) => `Collapse passes of ${nodeName}`,
    columns: {
      status: "Status",
      type: "Type",
      nodeName: "Node name",
      nodeId: "Node ID",
      duration: "Duration",
      expand: "Expand",
    },
    pagination: {
      ariaLabel: "Node list pages",
      currentPage: (page: number, pageCount: number) => `${page} / ${pageCount}`,
    },

  },
  nodeGraph: {
    meta: {
      type: (nodeType: string) => `Type: ${nodeType}`,
      occurrence: (occurrence: number) => `Pass: ${occurrence}`,
      waitKey: (waitKey: string) => `Wait key: ${waitKey}`,
    },
    aria: {
      selectNode: (displayLabel: string) => `Select node: ${displayLabel}`,
    },

  },
  nodeCommands: {
    resumeDisabledReason: {
      executionNotLoaded: "The execution is not loaded.",
      nodeNotSelected: "Please select a node.",
      executionTerminal: "The execution has already finished.",
      cancelRequested: "Cancellation was requested, so actions such as resuming are unavailable.",
      waitingOnly: "Only waiting nodes can be resumed.",
      noResumeEvent: "Resume is unavailable because the node accepts no events.",
    },

  },
};
