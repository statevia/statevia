import type { DefinitionEditorFeatureUiText } from "./types";
import { definitionEditorUiTextJa } from "./ja";

/**
 * definition-editor feature の英語辞書切片（未翻訳は ja を継承）。
 */
export const definitionEditorUiTextEn: DefinitionEditorFeatureUiText = {
  ...definitionEditorUiTextJa,
  definitionEditor: {
    ...definitionEditorUiTextJa.definitionEditor,
    descriptionCreating: "Create a new definition.",
    descriptionEditingTarget: (definitionId: string) => `Editing target: ${definitionId}`,
    loadingMeta: "Loading definition metadata...",
    notMember: "You cannot open the editor because you are not a member of this definition's project.",
    roleDenied: "Publisher role or higher is required to create or edit a definition.",
    permissionDenied: "Creating or editing a definition requires the \"Write definitions\" permission on one of your groups. Ask a tenant administrator.",
    validation: {
      nameRequired: "Please enter a definition name.",
      yamlRequired: "Please enter YAML.",
      yamlLintInvalid: "Please fix the YAML errors.",
      nameInvalidFormat: "Definition name must start with an ASCII letter and use only ASCII alphanumerics plus . - _ within 100 characters.",
      yamlTooLarge: "YAML must be within 256KB (262144 bytes).",
      projectRequired: "Select a project before creating a definition.",
    },
    labels: {
      name: "Definition name (name)",
      yaml: "YAML",
      yamlEditor: "YAML editor",
    },
    actions: {
      saving: "Saving...",
      saveWithApiHint: "Save",
      resetTemplate: "Reset to initial",
      switchToYaml: "YAML",
      switchToGraph: "Graph",
      uploadYaml: "Upload",
      downloadYaml: "Download",
      confirmOverwrite: "Overwrite",
      cancelOverwrite: "Cancel",
      overwriteConfirmTitle: "Overwrite your current edits?",
      overwriteConfirmMessage: "Unsaved changes are replaced with the loaded YAML. The definition name does not change.",
      editorModeLabel: "Editor view",
      unsavedChanges: "You have unsaved changes",
    },
    graph: {
      fieldName: "name",
      fieldAction: "action",
      fieldBranches: "branches (comma separated)",
      fieldTo: "to",
      fieldDefault: "default",
      fieldWhenPath: "when.path",
      fieldWhenOp: "when.op",
      fieldWhenValue: "when.value",
      title: "Graph editor",
      empty: "Graph cannot be shown because YAML parsing failed. Please fix YAML first.",
      addNode: "Add node",
      addNodeDialogTitle: "Add node",
      addNodeDisabledReasonStart: "Only one START node is allowed.",
      addNodeDisabledReasonEnd: "Only one END node is allowed.",
      nodeInspectorTitle: "Node inspector",
      edgeInspectorTitle: "Edit transition",
      deleteNode: "Delete node",
      deleteEdge: "Delete transition",
      apply: "Apply",
      closeDialog: "Close",
      rootObjectRequired: () => "YAML root must be an object.",
      nodesArrayRequired: () => "nodes must be an array.",
      aliasNotSupported: (line: number) =>
        `Line ${line}: YAML aliases (*name) are not supported. Write the value directly.`,
      nestedTooDeeply: (line: number, maxDepth: number) =>
        `Line ${line}: The YAML is nested too deeply. Keep it within ${maxDepth} levels.`,
      nodesRequired: () => "nodes requires at least one item.",
      nodeNameRequired: () => "node.name is required.",
      duplicateNodeName: (nodeName: string) => `Duplicate node.name: '${nodeName}'`,
      startCountInvalid: (count: number) => `Exactly one start node is required (current: ${count}).`,
      endCountInvalid: (count: number) => `Exactly one end node is required (current: ${count}).`,
      startRequiresTransition: (nodeName: string) => `Node '${nodeName}': start requires next or edges.`,
      actionRequired: (nodeName: string) => `Node '${nodeName}': action node requires action.`,
      actionRequiresTransition: (nodeName: string) => `Node '${nodeName}': action requires next or edges.`,
      waitEventRequired: (nodeName: string) =>
        `Node '${nodeName}': wait node requires events or event.`,
      waitRequiresTransition: (nodeName: string) =>
        `Node '${nodeName}': legacy wait (event) requires next or edges.`,
      waitEventsAndEventTogether: (nodeName: string) =>
        `Node '${nodeName}': wait cannot use both events and event.`,
      waitEventsCannotHaveEdges: (nodeName: string) =>
        `Node '${nodeName}': wait cannot use edges with events; put targets in events.`,
      waitEventTargetRequired: (nodeName: string, eventName: string) =>
        `Node '${nodeName}': events['${eventName}'] requires a next node name.`,
      waitEventsAndSubscribeTogether: (nodeName: string) =>
        `Node '${nodeName}': wait cannot use both events and subscribe.`,
      waitSubscribeAndEventTogether: (nodeName: string) =>
        `Node '${nodeName}': wait cannot use both subscribe and event.`,
      waitSubscribeCannotHaveEdges: (nodeName: string) =>
        `Node '${nodeName}': wait cannot use edges with subscribe; put targets in subscribe[].next.`,
      waitSubscribeRequired: (nodeName: string) =>
        `Node '${nodeName}': wait.subscribe requires at least one entry.`,
      waitSubscribeTopicRequired: (nodeName: string, index: number) =>
        `Node '${nodeName}': subscribe[${index}].topic is required.`,
      waitSubscribeNextRequired: (nodeName: string, index: number) =>
        `Node '${nodeName}': subscribe[${index}].next is required.`,
      forkBranchesRequired: (nodeName: string) => `Node '${nodeName}': fork requires at least two branches.`,
      forkTooManyBranches: (nodeName: string, branchCount: number, maxBranches: number) =>
        `Node '${nodeName}': fork has ${branchCount} branches. The maximum is ${maxBranches}.`,
      joinRequiresTransition: (nodeName: string) => `Node '${nodeName}': join requires next or edges.`,
      joinModeInvalid: (nodeName: string) => `Node '${nodeName}': join.mode must be 'all'.`,
      endCannotHaveTransition: (nodeName: string) => `Node '${nodeName}': end cannot have next/edges.`,
      edgeToRequired: (nodeName: string) => `Node '${nodeName}': edge.to is required.`,
      edgeWhenPathRequired: (nodeName: string) => `Node '${nodeName}': edge.when.path is required.`,
      edgeWhenOpRequired: (nodeName: string) => `Node '${nodeName}': edge.when.op is required.`,
      edgeWhenValueRequired: (nodeName: string) =>
        `Node '${nodeName}': edge.when.value is required for this operator (not EXISTS).`,
      edgeWhenValueInInvalid: (nodeName: string) =>
        `Node '${nodeName}': IN requires a non-empty array (or JSON array string) for edge.when.value.`,
      edgeWhenValueBetweenInvalid: (nodeName: string) =>
        `Node '${nodeName}': BETWEEN requires an array of at least two values (or JSON array string) for edge.when.value.`,
      edgeDefaultMultiple: (nodeName: string) =>
        `Node '${nodeName}': only one edge can have default=true.`,
      selfReferenceEdge: (nodeName: string) => `Node '${nodeName}': a transition to itself is not allowed.`,
      missingTargetNode: (nodeName: string, targetName: string) => `Node '${nodeName}': target '${targetName}' does not exist.`,
      forkRegionIngressFromOutside: (fromName: string, toName: string) =>
        `Node '${fromName}': cannot enter branch '${toName}' from outside the parallel region.`,
      forkRegionEgressWithoutJoin: (fromName: string, toName: string, joinName: string) =>
        `Node '${fromName}': cannot leave to '${toName}' without join '${joinName}'.`,
      forkRegionWaitTargetOutside: (nodeName: string, toName: string) =>
        `Node '${nodeName}': wait target '${toName}' is outside the parallel region.`,
      selfReferenceRejected: "A transition to itself is not allowed.",
      whenOpPlaceholder: "Select operator",
      whenPathPlaceholder: "$.states.Fetch.output.amount",
      whenPathHint:
        "Paths start from the execution data (same as input). e.g. $.states.A.output.y / $.states['a.b'].output.z / $.vars.flag / $.sys.today",
      whenValuePlaceholder: "e.g. 100 / true / \"100\"",
      whenValueDisabledForExists: "Value is not required for EXISTS.",
      whenValueHintIn: "For IN, enter a JSON array. Example: [\"A\", \"B\"]",
      whenValueHintBetween: "For BETWEEN, enter [min, max] as a JSON array. Example: [1, 10]",
      fullscreenEnter: "Fullscreen",
      fullscreenExit: "Exit fullscreen",
      parseFailed: "YAML parsing failed. Keeping the previous valid graph.",
      actionErrorLabel: "Error transition (optional)",
      actionInputLabel: "input (optional)",
      actionInputPlaceholder:
        'e.g. $.input.orderId / $.states.A.output.x / {"id":"$.states[\'a.b\'].output.id"}',
      actionInputHint:
        "Paths start from the execution data ($.input / $.states / $.vars / $.sys). Node names with dots use $.states['id'].output. Write objects as JSON.",
      actionInputInvalidJson: "Invalid JSON.",
      actionIdCandidatesLoading: "Loading actions…",
      actionIdNoResults: "No matching actions",
      schemaPathPlaceholder: "$.input.x or $.states.A.output.y",
      schemaLiteralOrPathPlaceholder: "literal or $.input.x",
      waitEventsSectionTitle: "events (event → target)",
      waitEventNameLabel: "Event name",
      waitEventTargetLabel: "Target node name",
      waitEventsAdd: "Add event row",
      waitEventsRemove: "Remove row",
      waitLegacyEventLabel: "event (legacy)",
      waitConvertToEvents: "Convert to events",
      waitEventsConflictHint:
        "Cannot edit while both events and event are set. Fix YAML or convert to events.",
      waitSubscribeSectionTitle: "subscribe (topic → target)",
      waitSubscribeTopicLabel: "topic",
      waitSubscribeKeyLabel: "key (optional)",
      waitSubscribeNextLabel: "Target node name",
      waitSubscribeAdd: "Add subscribe row",
      waitSubscribeRemove: "Remove row",
      waitSwitchToSubscribe: "Switch to subscribing to a topic (discards events)",
      waitSwitchToEvents: "Switch to resuming by execution (discards subscribe)",
      waitResolveToSubscribe: "Keep subscribe",
      waitSubscribeConflictHint:
        "Cannot edit while both events and subscribe are set. Resolve to one mode.",
      waitSubscribeUntitledTopic: "(topic)",
    },
    saved: {
      completePrefix: "Saved:",
      complete: (displayId: string) => `Saved: ${displayId}`,
      openNewDetail: "Open new definition detail",
      runWithThisDefinition: "Run with this definition",
    },
    toasts: {
      savedWithDisplayId: (displayIdLabel: string, displayId: string) =>
        `Definition saved (${displayIdLabel}: ${displayId})`,
      yamlLoaded: "YAML loaded. It is not registered until you save.",
      yamlExtensionRejected: "Only .yaml or .yml files can be loaded.",
      yamlReadFailed: "The file could not be read.",
    },
    hints: {
      title: "Fix hints",
    },
  },
};
