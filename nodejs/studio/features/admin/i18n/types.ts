/**
 * admin feature の i18n 切片型。
 * shared の UiText が合成時に取り込む。
 */
export type AdminFeatureUiText = {
  /** テナント管理画面の文言。 */
  admin: {
    users: {
      title: string;
      description: string;
      createTitle: string;
      usernameLabel: string;
      emailLabel: string;
      passwordLabel: string;
      passwordPolicyHint: string;
      displayNameLabel: string;
      displayNameInvalidFormat: string;
      isTenantAdminLabel: string;
      createSubmit: string;
      creating: string;
      active: string;
      inactive: string;
      disable: string;
      enable: string;
      adminBadge: string;
      groupCount: (count: number) => string;
      forbidden: string;
      updatePassword: string;
      updatePasswordTitle: string;
      newPasswordLabel: string;
      confirmPasswordLabel: string;
      passwordMismatch: string;
      updatePasswordSubmit: string;
      updatingPassword: string;
      cancel: string;
      /** ユーザー行から実行リソース許可へ進むリンク。 */
      resourceGrants: string;
      /** 無効化の確認の見出し。 */
      disableConfirmTitle: (username: string) => string;
      /** 無効化の確認の説明。 */
      disableConfirmMessage: string;
      /** 無効化の確認の決定ボタン。 */
      disableConfirmSubmit: string;
    };
    groupManagement: {
      title: string;
      description: string;
      createTitle: string;
      nameLabel: string;
      nameInvalidFormat: string;
      createSubmit: string;
      creating: string;
      membersTitle: string;
      permissionsTitle: string;
      saveMembers: string;
      savePermissions: string;
      /** 選択を保存済みの状態へ戻すボタン。 */
      resetSelection: string;
      /** 保存前の差分の要約。 */
      diffSummary: (added: number, removed: number) => string;
      /** 確認ダイアログの追加の見出し。 */
      diffAddedTitle: (count: number) => string;
      /** 確認ダイアログの解除の見出し。 */
      diffRemovedTitle: (count: number) => string;
      /** メンバーの確認ダイアログの見出し。 */
      confirmMembersTitle: string;
      /** 権限の確認ダイアログの見出し。 */
      confirmPermissionsTitle: string;
      /** 確認ダイアログの決定。 */
      confirmSave: string;
      saving: string;
      systemBadge: string;
      memberCount: (count: number) => string;
      permissionCount: (count: number) => string;
      openDetail: string;
      backToList: string;
      forbidden: string;
    };
    permissions: {
      /**
       * 権限カタログの `displayKey`（例: `permissions.definitionsRead`）から引く権限名。
       * 辞書に無いキーは `resolvePermissionLabel` が API の `displayLabel` で補う。
       */
      names: Readonly<Record<string, string>>;
    };
    apiKeys: {
      title: string;
      description: string;
      createTitle: string;
      nameLabel: string;
      nameInvalidFormat: string;
      /** 一覧で許可スコープを並べるときの区切り。 */
      scopeSeparator: string;
      scopesTitle: string;
      expiresAtLabel: string;
      expiresAtHint: string;
      createSubmit: string;
      creating: string;
      active: string;
      inactive: string;
      revoke: string;
      /** 失効の確認の見出し。 */
      revokeConfirmTitle: (name: string) => string;
      /** 失効の確認の説明。 */
      revokeConfirmMessage: string;
      /** 失効の確認の決定ボタン。 */
      revokeConfirmSubmit: string;
      revoking: string;
      prefixLabel: (prefix: string) => string;
      lastUsedLabel: (value: string) => string;
      neverUsed: string;
      createdLabel: (value: string) => string;
      expiresLabel: (value: string) => string;
      noExpiry: string;
      issuedTitle: string;
      issuedWarning: string;
      plainKeyLabel: string;
      copyKey: string;
      copiedKey: string;
      dismissIssued: string;
      forbidden: string;
    };
    actionBindings: {
      title: string;
      description: string;
      createTitle: string;
      nameLabel: string;
      kindLabel: string;
      kindVariable: string;
      kindSecret: string;
      valueLabel: string;
      secretValueHint: string;
      allowedActionIdsLabel: string;
      allowedActionIdsHint: string;
      createSubmit: string;
      creating: string;
      save: string;
      saving: string;
      delete: string;
      deleting: string;
      empty: string;
      forbidden: string;
      valueConfigured: string;
      updatedAt: (value: string) => string;
      /** 削除の確認の見出し。 */
      deleteConfirmTitle: (name: string) => string;
      /** 削除の確認の説明。 */
      deleteConfirmMessage: string;
      /** 削除の確認の決定ボタン。 */
      deleteConfirmSubmit: string;
    };
    /** Module のロード結果の一覧（`/admin/modules`）。読み取りだけで、再ロードは置かない。 */
    modules: {
      title: string;
      description: string;
      /** 一覧の `aria-label`。 */
      listLabel: string;
      moduleColumn: string;
      versionColumn: string;
      statusColumn: string;
      sourceColumn: string;
      loadedAtColumn: string;
      messageLabel: string;
      sha256Label: string;
      /** 「一覧を読み直す」が Module を読み込み直さないことの案内。 */
      reloadNote: string;
      empty: string;
      loadFailed: string;
      retry: string;
      refresh: string;
    };
    notificationSmtp: {
      title: string;
      description: string;
      notConfigured: string;
      configured: string;
      hostLabel: string;
      portLabel: string;
      userLabel: string;
      passwordLabel: string;
      defaultFromLabel: string;
      passwordConfigured: string;
      replaceHint: string;
      save: string;
      saving: string;
      delete: string;
      deleting: string;
      deleteConfirmTitle: string;
      deleteConfirmBody: string;
      deleteConfirm: string;
      cancel: string;
      hostInvalid: string;
      portInvalid: string;
      userInvalid: string;
      passwordPairInvalid: string;
      passwordBytesInvalid: string;
      defaultFromInvalid: string;
      loadFailed: string;
      saveFailed: string;
      deleteFailed: string;
      retry: string;
    };
    /** 監査記録の画面。 */
    auditRecords: {
      /** 画面の見出し。 */
      title: string;
      /** 画面の説明。 */
      description: string;
      /** 絞り込みの見出し。 */
      filterTitle: string;
      /** 操作の選択欄。 */
      operationLabel: string;
      /** 操作で絞らない選択肢。 */
      allOperations: string;
      /** Project の選択欄。 */
      projectLabel: string;
      /** Project で絞らない選択肢。 */
      allProjects: string;
      /** 期間の開始日。 */
      occurredFromLabel: string;
      /** 期間の終了日（その日を含む）。 */
      occurredToLabel: string;
      /** 操作者の選択欄。 */
      actorLabel: string;
      /** 操作者で絞らない選択肢。 */
      allActors: string;
      /** 候補に無い操作者の ID（行から絞った定期実行など）の選択肢。 */
      actorIdOption: (actorId: string) => string;
      /** 行の操作者で絞るボタン。 */
      filterByActor: string;
      /** 行の対象で絞るボタン。 */
      filterByTarget: string;
      /** 対象の種類の選択欄。 */
      targetKindLabel: string;
      /** 対象の種類で絞らない選択肢。 */
      allTargetKinds: string;
      /** 対象の ID の欄。 */
      targetIdLabel: string;
      /** 相関 ID の欄。 */
      correlationIdLabel: string;
      /** 絞り込みを当てるボタン。 */
      applyFilters: string;
      /** 開始日が終了日より後のときの誤り。 */
      invalidDateRange: string;
      /** 一覧の列: 発生日時。 */
      occurredAtColumn: string;
      /** 一覧の列: 操作者。 */
      actorColumn: string;
      /** 一覧の列: 操作。 */
      operationColumn: string;
      /** 一覧の列: 対象。 */
      targetColumn: string;
      /** 詳細を開くボタン。 */
      showDetail: string;
      /** 詳細を閉じるボタン。 */
      hideDetail: string;
      /** 詳細: 相関 ID。 */
      correlationIdDetail: string;
      /** 詳細: Project ID。 */
      projectIdDetail: string;
      /** 詳細: 操作者の ID。 */
      actorIdDetail: string;
      /** 詳細: 前後の値の見出し。 */
      changesTitle: string;
      /** 前後の表の列: 項目。 */
      fieldColumn: string;
      /** 前後の表の列: 変更前。 */
      beforeColumn: string;
      /** 前後の表の列: 変更後。 */
      afterColumn: string;
      /** 詳細: 値を残さない項目の見出し。 */
      changedFieldsTitle: string;
      /** 詳細: 値を残さない項目の説明。 */
      changedFieldsHint: string;
      /** 詳細: その他の内容の見出し。 */
      otherPayloadTitle: string;
      /** 詳細: payload が無いとき。 */
      noPayload: string;
      /** 一覧が空のとき。 */
      empty: string;
      /** 読み込みに失敗したとき。 */
      loadFailed: string;
      /** 再試行のボタン。 */
      retry: string;
      /** ページの位置。 */
      pageLabel: (page: number, totalCount: number) => string;
      /** ページ送りの aria-label。 */
      paginationLabel: string;
      /** 操作名の表示。辞書に無い操作名は値のまま出す。 */
      operations: Readonly<Record<string, string>>;
      /** Actor の種類の表示。 */
      actorKinds: Readonly<Record<string, string>>;
      /** 対象の種類の表示。 */
      targetKinds: Readonly<Record<string, string>>;
    };
    serviceAccounts: {
      title: string;
      description: string;
      empty: string;
      active: string;
      inactive: string;
      hasApiKey: string;
      noApiKey: string;
      groupCount: (count: number) => string;
      createdLabel: (value: string) => string;
      openDetail: string;
      loadFailed: string;
      retry: string;
      createTitle: string;
      createDescription: string;
      nameLabel: string;
      nameHint: string;
      groupsLabel: string;
      noGroups: string;
      groupsLoadFailed: string;
      createSubmit: string;
      creating: string;
      created: (name: string) => string;
      nameRequired: string;
      nameTooLong: (maxLength: number) => string;
      nameInvalidFormat: string;
      groupsRequired: string;
      backToList: string;
      notFound: string;
      detailLoadFailed: string;
      principalIdLabel: string;
      editTitle: string;
      activeLabel: string;
      deactivationNote: string;
      apiKeyNote: string;
      saveSubmit: string;
      saving: string;
      saved: string;
      unchanged: string;
      /** 詳細から実行リソース許可へ進むリンク。 */
      resourceGrants: string;
    };
    resourceGrants: {
      title: string;
      backToUsers: string;
      backToServiceAccount: string;
      description: string;
      loadFailed: string;
      notFound: string;
      retry: string;
      candidatesLoadFailed: string;
      limitReason: string;
      projectsTitle: string;
      projectCount: (count: number, max: number) => string;
      projectsTooMany: (max: number) => string;
      projectsEmpty: string;
      projectsMembershipNote: string;
      projectAddLabel: string;
      projectAddPlaceholder: string;
      projectAddSubmit: string;
      noMoreProjects: string;
      remove: string;
      removeNamed: (name: string) => string;
      unknownProject: string;
      definitionsTitle: string;
      definitionCount: (count: number, max: number) => string;
      definitionsTooMany: (max: number) => string;
      definitionsEmpty: string;
      definitionsScopeNote: string;
      definitionsTruncated: string;
      definitionsUnassigned: string;
      noDefinitionCandidates: string;
      unknownDefinitionsTitle: string;
      outsideProjectsWarning: string;
      saveSubmit: string;
      saving: string;
      saved: string;
      clearConfirmTitle: string;
      clearConfirmBody: (fieldLabels: readonly string[]) => string;
      clearConfirm: string;
      cancel: string;
    };

  };
};
