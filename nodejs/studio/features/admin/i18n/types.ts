/**
 * admin feature の i18n 切片型。
 * shared の UiText が合成時に取り込む。
 */
export type AdminFeatureUiText = {
  /** テナント管理画面の文言。 */
  admin: {
    /** ユーザー管理の画面（`/admin/users`）。 */
    users: {
      /** 画面の見出し。 */
      title: string;
      /** 画面の説明。 */
      description: string;
      /** 作成フォームの見出し。 */
      createTitle: string;
      /** ユーザー名の欄。 */
      usernameLabel: string;
      /** メールアドレスの欄（任意）。 */
      emailLabel: string;
      /** 初期パスワードの欄。 */
      passwordLabel: string;
      /** パスワードの条件の案内。 */
      passwordPolicyHint: string;
      /** 表示名の欄（任意）。 */
      displayNameLabel: string;
      /** 表示名の形が不正なときの誤り。 */
      displayNameInvalidFormat: string;
      /** テナント管理者にするかの選択。 */
      isTenantAdminLabel: string;
      /** 作成のボタン。 */
      createSubmit: string;
      /** 作成中のボタンの文言。 */
      creating: string;
      /** 有効の状態。 */
      active: string;
      /** 無効の状態。 */
      inactive: string;
      /** 無効化のボタン。 */
      disable: string;
      /** 有効化のボタン。 */
      enable: string;
      /** テナント管理者のバッジ。 */
      adminBadge: string;
      /** 所属グループの件数。 */
      groupCount: (count: number) => string;
      /** テナント管理者でないときの案内。 */
      forbidden: string;
      /** パスワード更新を開くボタン。 */
      updatePassword: string;
      /** パスワード更新のダイアログの見出し。 */
      updatePasswordTitle: string;
      /** 新しいパスワードの欄。 */
      newPasswordLabel: string;
      /** 新しいパスワードの確認の欄。 */
      confirmPasswordLabel: string;
      /** 新しいパスワードと確認が一致しないときの誤り。 */
      passwordMismatch: string;
      /** パスワード更新の決定ボタン。 */
      updatePasswordSubmit: string;
      /** パスワード更新中のボタンの文言。 */
      updatingPassword: string;
      /** ダイアログを閉じるボタン。 */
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
    /** グループ管理の画面（`/admin/groups` と詳細）。 */
    groupManagement: {
      /** 画面の見出し。 */
      title: string;
      /** 画面の説明。 */
      description: string;
      /** 作成フォームの見出し。 */
      createTitle: string;
      /** グループ名の欄。 */
      nameLabel: string;
      /** グループ名の形が不正なときの誤り。 */
      nameInvalidFormat: string;
      /** 作成のボタン。 */
      createSubmit: string;
      /** 作成中のボタンの文言。 */
      creating: string;
      /** メンバーの節の見出し。 */
      membersTitle: string;
      /** 権限の節の見出し。 */
      permissionsTitle: string;
      /** メンバーを保存するボタン。 */
      saveMembers: string;
      /** 権限を保存するボタン。 */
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
      /** 保存中のボタンの文言。 */
      saving: string;
      /** システムのグループのバッジ。 */
      systemBadge: string;
      /** メンバーの件数。 */
      memberCount: (count: number) => string;
      /** 権限の件数。 */
      permissionCount: (count: number) => string;
      /** グループの詳細（編集）を開くリンク。 */
      openDetail: string;
      /** グループ一覧へ戻るリンク。 */
      backToList: string;
      /** テナント管理者でないときの案内。 */
      forbidden: string;
    };
    /** 権限の表示名。 */
    permissions: {
      /**
       * 権限カタログの `displayKey`（例: `permissions.definitionsRead`）から引く権限名。
       * 辞書に無いキーは `resolvePermissionLabel` が API の `displayLabel` で補う。
       */
      names: Readonly<Record<string, string>>;
    };
    /** API キーの画面（`/admin/api-keys`）。 */
    apiKeys: {
      /** 画面の見出し。 */
      title: string;
      /** 画面の説明。 */
      description: string;
      /** 発行フォームの見出し。 */
      createTitle: string;
      /** 表示名の欄。 */
      nameLabel: string;
      /** 表示名の形が不正なときの誤り。 */
      nameInvalidFormat: string;
      /** 一覧で許可スコープを並べるときの区切り。 */
      scopeSeparator: string;
      /** 許可する権限の選択の見出し。 */
      scopesTitle: string;
      /** 有効期限の欄（任意）。 */
      expiresAtLabel: string;
      /** 有効期限を省いたときの案内。 */
      expiresAtHint: string;
      /** 発行のボタン。 */
      createSubmit: string;
      /** 発行中のボタンの文言。 */
      creating: string;
      /** 有効の状態。 */
      active: string;
      /** 失効済みの状態。 */
      inactive: string;
      /** 失効のボタン。 */
      revoke: string;
      /** 失効の確認の見出し。 */
      revokeConfirmTitle: (name: string) => string;
      /** 失効の確認の説明。 */
      revokeConfirmMessage: string;
      /** 失効の確認の決定ボタン。 */
      revokeConfirmSubmit: string;
      /** 失効中のボタンの文言。 */
      revoking: string;
      /** キーの先頭の表示。 */
      prefixLabel: (prefix: string) => string;
      /** 最終利用日時の表示。 */
      lastUsedLabel: (value: string) => string;
      /** 一度も使っていないときの表示。 */
      neverUsed: string;
      /** 作成日時の表示。 */
      createdLabel: (value: string) => string;
      /** 有効期限の表示。 */
      expiresLabel: (value: string) => string;
      /** 無期限の表示。 */
      noExpiry: string;
      /** 発行したキーを見せる案内の見出し。 */
      issuedTitle: string;
      /** キーの値は再表示できないことの注意。 */
      issuedWarning: string;
      /** 発行したキーの値の欄。 */
      plainKeyLabel: string;
      /** キーの値をコピーするボタン。 */
      copyKey: string;
      /** コピーした後の文言。 */
      copiedKey: string;
      /** 発行したキーの案内を閉じるボタン。 */
      dismissIssued: string;
      /** テナント管理者でないときの案内。 */
      forbidden: string;
    };
    /** アクションバインディングの画面（`/admin/action-bindings`）。 */
    actionBindings: {
      /** 画面の見出し。 */
      title: string;
      /** 画面の説明。 */
      description: string;
      /** 作成フォームの見出し。 */
      createTitle: string;
      /** 名前の欄。 */
      nameLabel: string;
      /** 種別の選択。 */
      kindLabel: string;
      /** 種別: 変数。 */
      kindVariable: string;
      /** 種別: シークレット。 */
      kindSecret: string;
      /** 値の欄。 */
      valueLabel: string;
      /** シークレットの値を再表示しないことと、空で更新すると今の値を保つことの案内。 */
      secretValueHint: string;
      /** 許可するアクションの欄。 */
      allowedActionIdsLabel: string;
      /** 許可するアクションの書き方の案内。 */
      allowedActionIdsHint: string;
      /** 作成のボタン。 */
      createSubmit: string;
      /** 作成中のボタンの文言。 */
      creating: string;
      /** 保存のボタン。 */
      save: string;
      /** 保存中のボタンの文言。 */
      saving: string;
      /** 削除のボタン。 */
      delete: string;
      /** 削除中のボタンの文言。 */
      deleting: string;
      /** バインディングが無いときの表示。 */
      empty: string;
      /** テナント管理者でないときの案内。 */
      forbidden: string;
      /** シークレットの値が設定済みであることの表示。 */
      valueConfigured: string;
      /** 更新日時の表示。 */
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
      /** 画面の見出し。 */
      title: string;
      /** 画面の説明。 */
      description: string;
      /** 一覧の `aria-label`。 */
      listLabel: string;
      /** 一覧の列: モジュール。 */
      moduleColumn: string;
      /** 一覧の列: バージョン。 */
      versionColumn: string;
      /** 一覧の列: 読み込みの結果。 */
      statusColumn: string;
      /** 一覧の列: 取得元。 */
      sourceColumn: string;
      /** 一覧の列: 読み込んだ日時。 */
      loadedAtColumn: string;
      /** 行の下: メッセージ。 */
      messageLabel: string;
      /** 行の下: Module の全ファイルから計算した SHA256。 */
      sha256Label: string;
      /** 「一覧を読み直す」が Module を読み込み直さないことの案内。 */
      reloadNote: string;
      /** 読み込んだモジュールが無いときの表示。 */
      empty: string;
      /** 一覧の読み込みに失敗したときの表示。 */
      loadFailed: string;
      /** 再試行のボタン。 */
      retry: string;
      /** 一覧を読み直すボタン。 */
      refresh: string;
    };
    /** 通知メールの設定の画面（`/admin/notification-smtp`）。 */
    notificationSmtp: {
      /** 画面の見出し。 */
      title: string;
      /** 画面の説明。 */
      description: string;
      /** 未設定の状態。 */
      notConfigured: string;
      /** 設定済みの状態。 */
      configured: string;
      /** ホストの欄。 */
      hostLabel: string;
      /** ポートの欄。 */
      portLabel: string;
      /** ユーザーの欄。 */
      userLabel: string;
      /** パスワードの欄。 */
      passwordLabel: string;
      /** 既定の From の欄。 */
      defaultFromLabel: string;
      /** パスワードが保存済みで、欄は空から始まることの案内。 */
      passwordConfigured: string;
      /** 保存は設定全体の置き換えで、空のパスワードは前回の値を残さないことの案内。 */
      replaceHint: string;
      /** 保存のボタン。 */
      save: string;
      /** 保存中のボタンの文言。 */
      saving: string;
      /** 削除のボタン。 */
      delete: string;
      /** 削除中のボタンの文言。 */
      deleting: string;
      /** 削除の確認の見出し。 */
      deleteConfirmTitle: string;
      /** 削除の確認の説明。 */
      deleteConfirmBody: string;
      /** 削除の確認の決定ボタン。 */
      deleteConfirm: string;
      /** 確認を閉じるボタン。 */
      cancel: string;
      /** ホストが不正なときの誤り。 */
      hostInvalid: string;
      /** ポートが不正なときの誤り。 */
      portInvalid: string;
      /** ユーザーが長すぎるときの誤り。 */
      userInvalid: string;
      /** ユーザーとパスワードの片方だけを入れたときの誤り。 */
      passwordPairInvalid: string;
      /** パスワードのバイト数が範囲外のときの誤り。 */
      passwordBytesInvalid: string;
      /** 既定の From が長すぎるときの誤り。 */
      defaultFromInvalid: string;
      /** 読み込みに失敗したときの表示。 */
      loadFailed: string;
      /** 保存に失敗したときの表示。 */
      saveFailed: string;
      /** 削除に失敗したときの表示。 */
      deleteFailed: string;
      /** 再試行のボタン。 */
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
    /** サービスアカウントの一覧・作成・詳細の画面（`/admin/service-accounts`）。 */
    serviceAccounts: {
      /** 画面の見出し。 */
      title: string;
      /** 画面の説明。 */
      description: string;
      /** サービスアカウントが無いときの表示。 */
      empty: string;
      /** 有効の状態。 */
      active: string;
      /** 無効の状態。 */
      inactive: string;
      /** API キーを持つことの表示。 */
      hasApiKey: string;
      /** API キーを持たないことの表示。 */
      noApiKey: string;
      /** 所属グループの件数。 */
      groupCount: (count: number) => string;
      /** 作成日時の表示。 */
      createdLabel: (value: string) => string;
      /** 詳細を開くリンク。 */
      openDetail: string;
      /** 一覧の読み込みに失敗したときの表示。 */
      loadFailed: string;
      /** 再試行のボタン。 */
      retry: string;
      /** 作成フォームの見出し。 */
      createTitle: string;
      /** 作成フォームの説明。 */
      createDescription: string;
      /** 名前の欄。 */
      nameLabel: string;
      /** 名前の形の案内。 */
      nameHint: string;
      /** 所属グループの選択。 */
      groupsLabel: string;
      /** 選べるグループが無いときの案内。 */
      noGroups: string;
      /** グループの読み込みに失敗したときの表示。 */
      groupsLoadFailed: string;
      /** 作成のボタン。 */
      createSubmit: string;
      /** 作成中のボタンの文言。 */
      creating: string;
      /** 作成した後の案内。 */
      created: (name: string) => string;
      /** 名前が空のときの誤り。 */
      nameRequired: string;
      /** 名前が長すぎるときの誤り。 */
      nameTooLong: (maxLength: number) => string;
      /** 名前の形が不正なときの誤り。 */
      nameInvalidFormat: string;
      /** グループを選んでいないときの誤り。 */
      groupsRequired: string;
      /** 一覧へ戻るリンク。 */
      backToList: string;
      /** 詳細の対象が見つからないときの表示。 */
      notFound: string;
      /** 詳細の読み込みに失敗したときの表示。 */
      detailLoadFailed: string;
      /** 詳細の ID の見出し。 */
      principalIdLabel: string;
      /** 編集の節の見出し。 */
      editTitle: string;
      /** 有効にするかの選択。 */
      activeLabel: string;
      /** 無効にしたときの定期実行への影響の案内。 */
      deactivationNote: string;
      /** API キーの失効は API キーの画面で行うことの案内。 */
      apiKeyNote: string;
      /** 保存のボタン。 */
      saveSubmit: string;
      /** 保存中のボタンの文言。 */
      saving: string;
      /** 保存した後の案内。 */
      saved: string;
      /** 変更が無いときの案内。 */
      unchanged: string;
      /** 詳細から実行リソース許可へ進むリンク。 */
      resourceGrants: string;
    };
    /** 操作できる定義（実行リソース許可）の画面。ユーザーとサービスアカウントで共通。 */
    resourceGrants: {
      /** 画面の見出し。 */
      title: string;
      /** ユーザー一覧へ戻るリンク。 */
      backToUsers: string;
      /** サービスアカウントの詳細へ戻るリンク。 */
      backToServiceAccount: string;
      /** 画面の説明。 */
      description: string;
      /** 読み込みに失敗したときの表示。 */
      loadFailed: string;
      /** 対象が見つからないときの表示。 */
      notFound: string;
      /** 再試行のボタン。 */
      retry: string;
      /** 候補を読めず保存できないことの表示。 */
      candidatesLoadFailed: string;
      /** 件数に上限がある理由の案内。 */
      limitReason: string;
      /** プロジェクトの節の見出し。 */
      projectsTitle: string;
      /** プロジェクトの件数と上限。 */
      projectCount: (count: number, max: number) => string;
      /** プロジェクトが上限を超えたときの誤り。 */
      projectsTooMany: (max: number) => string;
      /** プロジェクトを選んでいないときの案内。 */
      projectsEmpty: string;
      /** 所属していないプロジェクトは保存時に拒否されることの案内。 */
      projectsMembershipNote: string;
      /** プロジェクトを追加する欄。 */
      projectAddLabel: string;
      /** プロジェクトの選択の初期表示。 */
      projectAddPlaceholder: string;
      /** プロジェクトを追加するボタン。 */
      projectAddSubmit: string;
      /** 追加できるプロジェクトが無いときの表示。 */
      noMoreProjects: string;
      /** 外すボタン。 */
      remove: string;
      /** 名前つきの外すボタン（aria-label）。 */
      removeNamed: (name: string) => string;
      /** 候補に無いプロジェクトの表示。 */
      unknownProject: string;
      /** 定義の節の見出し。 */
      definitionsTitle: string;
      /** 定義の件数と上限。 */
      definitionCount: (count: number, max: number) => string;
      /** 定義が上限を超えたときの誤り。 */
      definitionsTooMany: (max: number) => string;
      /** 定義を選んでいないときの案内。 */
      definitionsEmpty: string;
      /** 候補は自分が所属するプロジェクトの定義だけであることの案内。 */
      definitionsScopeNote: string;
      /** 候補が上限で欠けていることの注意。 */
      definitionsTruncated: string;
      /** どのプロジェクトにもまとめられない定義の見出し。 */
      definitionsUnassigned: string;
      /** 選べる定義が無いときの表示。 */
      noDefinitionCandidates: string;
      /** 候補に無い登録済みの定義の見出し。 */
      unknownDefinitionsTitle: string;
      /** 選んだプロジェクトの外にある定義の注意。 */
      outsideProjectsWarning: string;
      /** 保存のボタン。 */
      saveSubmit: string;
      /** 保存中のボタンの文言。 */
      saving: string;
      /** 保存した後の案内。 */
      saved: string;
      /** 制限を外す確認の見出し。 */
      clearConfirmTitle: string;
      /** 制限を外す確認の説明。 */
      clearConfirmBody: (fieldLabels: readonly string[]) => string;
      /** 制限を外す確認の決定ボタン。 */
      clearConfirm: string;
      /** 確認を閉じるボタン。 */
      cancel: string;
    };
  };
};
