/**
 * 識別子（定義名・イベント名）に許可する文字種。サーバー `IdentifierConstraints` と同一。
 * 先頭は英字、以降は半角英数字・`.`・`_`・`-`。
 */
export const DEFINITION_NAME_PATTERN = /^[A-Za-z][A-Za-z0-9._-]{0,99}$/;

/**
 * Definition 名の最大文字数。
 */
export const DEFINITION_NAME_MAX_LENGTH = 100;

/**
 * 実行イベント名に許可する文字種（先頭は英字、以降は半角英数字・`.`・`_`・`-`）。
 */
export const EVENT_NAME_PATTERN = /^[A-Za-z][A-Za-z0-9._-]*$/;

/**
 * 実行イベント名の最大文字数。
 */
export const EVENT_NAME_MAX_LENGTH = 64;

/**
 * topic / 非空 key の最大文字数。サーバー `IdentifierConstraints.TopicMaxLength` と同一。
 */
export const TOPIC_IDENTIFIER_MAX_LENGTH = 256;

/**
 * topic / 非空 key が ASCII 識別子として有効か。空文字は無効。
 * @param value trim 済みの値
 */
export function isTopicIdentifier(value: string): boolean {
  return (
    value.length > 0 &&
    value.length <= TOPIC_IDENTIFIER_MAX_LENGTH &&
    EVENT_NAME_PATTERN.test(value)
  );
}

/**
 * 実行開始時 `input` JSON の最大 UTF-8 バイト数（64KB）。
 */
export const START_INPUT_MAX_BYTES = 65536;

/**
 * Definition YAML の最大 UTF-8 バイト数（256KB）。
 * Service API の `DefinitionYamlConstraints.MaxUtf8Bytes` と同値（サーバー側でも同じ上限で 422 を返す）。
 */
export const DEFINITION_YAML_MAX_BYTES = 256 * 1024;

/**
 * 定義 YAML のマップと配列のネストの上限（ルートのマップを 1 段目と数える）。
 * サーバーの `DefinitionYamlDeserializer.MaxNestingDepth` と同じ値。保存する前に知らせるために持つ。
 */
export const DEFINITION_YAML_MAX_NESTING_DEPTH = 50;

/**
 * 表示名（ユーザー / グループ / API キー）の ASCII allowlist。サーバー `AsciiLabelConstraints` と同一。
 */
export const ASCII_LABEL_PATTERN = /^[A-Za-z0-9](?:[A-Za-z0-9 ._-]*[A-Za-z0-9])?$/;

/**
 * グループ名・API キー名の最大文字数。
 */
export const ASCII_LABEL_DEFAULT_MAX_LENGTH = 128;

/**
 * ユーザー displayName の最大文字数。
 */
export const ASCII_LABEL_DISPLAY_NAME_MAX_LENGTH = 256;
