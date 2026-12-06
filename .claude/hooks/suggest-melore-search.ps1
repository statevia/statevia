#Requires -Version 5.1

<#
.SYNOPSIS
  Claude Code の PreToolUse フック。索引の範囲を再帰的に grep しようとしたとき、Melore の search を勧める一文を追加文脈として返す。

.DESCRIPTION
  セッション記録の集計で、Melore（mcp__melore__*）が遅延ツールとして見えていても選ばれず、
  docs / .spec / dotnet への再帰 grep が繰り返されていた。そこで grep の直前に Melore を思い出させる。

  反応する条件:
  - Grep ツール: path が未指定、リポジトリの直下、または docs / .spec / dotnet の配下のとき。
  - Bash / PowerShell ツール: grep -r / -R / --recursive、rg、git grep、findstr /s のいずれかで、
    検索の対象が docs / .spec / dotnet を含むか、対象を指定していない（カレント以下を全部探す）とき。

  反応しない条件:
  - Grep ツールの path、または grep 等の検索対象がすべて単一ファイル（ファイルの中を探すだけで場所探しではない）。
  - 同じエージェントが既に Melore の search / get / references を呼んでいる。
    status や explain、ToolSearch での読み込みは「使った」とみなさない。
    記録にはツール定義（api-request や deferred_tools_record）にも mcp__melore__ の名前が出るので、
    tool_use の要素だけを見る。
  - 同じエージェントで既に上限回数（$MaxHintsPerSession）だけ勧めている。回数は一時ファイルに残す。

  エージェントの単位:
  フックの入力は、サブエージェントの中のツール呼び出しでは agent_id（と agent_type）を持ち、
  transcript_path は親のセッションの記録を指す。そこで session_id + agent_id ごとに回数を数え、
  Melore の呼び出しの有無はサブエージェント自身の記録
  （<transcript_path の拡張子を除いたパス>/subagents/agent-<agent_id>.jsonl）で判定する。
  親のエージェントの判定には親の記録だけを使う（サブエージェントの呼び出しは親の記録に入らない）。

  ツールの実行は止めない。permissionDecision は返さず、hookSpecificOutput.additionalContext だけを返す。
  入力が読めない・想定外の形のときは何も出力せずに終了する（grep を妨げない側に倒す）。
#>

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# 1 エージェント（親またはサブエージェント）で勧める回数の上限。毎回出すと呼び出し元探しの grep でも煩くなるため、数回に絞る。
$MaxHintsPerSession = 3

$HintText = '場所探しなら先に Melore: ToolSearch で select:mcp__melore__search,mcp__melore__get を読み込み search を使う。呼び出し元・リテラルの探索ならこのまま grep でよい。'

# Melore の索引に入っているディレクトリ（AGENTS.md は単体ファイルなので対象外）。
$IndexedPathPattern = '(^|[\\/"''\s])(docs|\.spec|dotnet)([\\/"''\s]|$)'

# 「Melore を使った」とみなす呼び出し。記録の tool_use 要素（"type":"tool_use","id":…,"name":…）だけに一致させる。
$MeloreUsePattern = '"type":"tool_use","id":"[^"]*","name":"mcp__melore__(search|get|references)"'

[Console]::InputEncoding = [System.Text.Encoding]::UTF8
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

function Get-PropertyValue {
  <# オブジェクトにプロパティがあれば値を、無ければ $null を返す（StrictMode 下でも安全に読むため）。 #>
  param($Object, [string]$Name)
  if ($null -eq $Object) { return $null }
  $property = $Object.PSObject.Properties[$Name]
  if ($null -eq $property) { return $null }
  return $property.Value
}

function Test-SingleFilePath {
  <#
    検索対象のパスが単一ファイルかを返す。相対パスは作業ディレクトリから解決する。
    存在するファイルなら真、存在するディレクトリなら偽。存在しないときは、最後の要素に拡張子があれば
    ファイルとみなす（".spec" のように先頭がドットで他にドットが無い名前はディレクトリとみなす）。
    ワイルドカードを含むパスは複数ファイルを指しうるので偽。
  #>
  param([string]$TargetPath, [string]$WorkingDirectory)
  if ([string]::IsNullOrWhiteSpace($TargetPath)) { return $false }
  $trimmed = $TargetPath.Trim().Trim('"', '''')
  if ($trimmed -eq '' -or $trimmed -match '[*?]') { return $false }
  $resolved = $trimmed
  try {
    if (-not [System.IO.Path]::IsPathRooted($trimmed) -and -not [string]::IsNullOrWhiteSpace($WorkingDirectory)) {
      $resolved = Join-Path $WorkingDirectory $trimmed
    }
    if (Test-Path -LiteralPath $resolved -PathType Leaf) { return $true }
    if (Test-Path -LiteralPath $resolved -PathType Container) { return $false }
  } catch {
    # パスとして読めない文字を含むときは名前だけで判定する。
  }
  $leaf = ($trimmed.Replace('\', '/').TrimEnd('/') -split '/')[-1]
  return ($leaf -match '^.+\.[A-Za-z0-9]+$' -and $leaf -notmatch '^\.[^.]+$')
}

function Test-IndexedSearchRoot {
  <#
    Grep ツールの path が Melore の索引の範囲に当たるかを返す。
    未指定・"."・リポジトリ直下は全体を探すので対象とみなす。単一ファイルは対象外。
  #>
  param([string]$SearchPath, [string]$WorkingDirectory)
  if ([string]::IsNullOrWhiteSpace($SearchPath)) { return $true }
  if (Test-SingleFilePath -TargetPath $SearchPath -WorkingDirectory $WorkingDirectory) { return $false }
  $normalized = $SearchPath.Replace('\', '/').TrimEnd('/')
  if ($normalized -eq '.' -or $normalized -eq '') { return $true }
  if (-not [string]::IsNullOrWhiteSpace($WorkingDirectory)) {
    $root = $WorkingDirectory.Replace('\', '/').TrimEnd('/')
    if ($normalized -ieq $root) { return $true }
  }
  return ($normalized -match '(^|/)(docs|\.spec|dotnet)(/|$)')
}

function Test-RecursiveSearchCommand {
  <#
    Bash / PowerShell のコマンドに、索引の範囲を再帰的に探す検索が含まれるかを返す。
    パイプや ; && で区切った各部分を見て、検索コマンドの部分だけを判定する。
    検索対象がすべて単一ファイルの部分は対象外とする。
  #>
  param([string]$Command, [string]$WorkingDirectory)
  if ([string]::IsNullOrWhiteSpace($Command)) { return $false }
  # 「cd dotnet && grep -rn X core」のように、先に索引の範囲へ移ってから相対パスで探す形も対象にする。
  $changesIntoIndexedDirectory = $Command -match '(^|[\s;&(])cd\s+\S*(docs|\.spec|dotnet)'
  $segments = $Command -split '\|\||&&|[|;\r\n]'
  foreach ($segment in $segments) {
    $text = $segment.Trim()
    $isRecursive =
      ($text -match '(^|\s)git\s+grep(\s|$)') -or
      ($text -match '(^|\s)rg(\s|$)') -or
      ($text -match '(^|\s)grep\s(.*\s)?(-[a-zA-Z]*[rR][a-zA-Z]*|--recursive|--dereference-recursive)(\s|$)') -or
      ($text -match '(?i)(^|\s)findstr\s(.*\s)?/[a-z]*s[a-z]*(\s|$)')
    if (-not $isRecursive) { continue }

    # 引用符を一塊として語に分け、オプションと最初の非オプション（検索パターン）を除いた残りを検索対象とみなす。
    $tokens = @([regex]::Matches($text, '"[^"]*"|''[^'']*''|\S+') | ForEach-Object { $_.Value })
    $commandIndex = -1
    for ($index = 0; $index -lt $tokens.Count; $index++) {
      if ($tokens[$index] -in @('grep', 'rg', 'findstr')) { $commandIndex = $index; break }
    }
    $targets = @()
    if ($commandIndex -ge 0) {
      $operands = @($tokens | Select-Object -Skip ($commandIndex + 1) | Where-Object { -not ($_.StartsWith('-') -or $_.StartsWith('/')) -or $_ -eq '.' -or $_ -like '/*/*' })
      $targets = @($operands | Select-Object -Skip 1)
    }

    # 対象がすべて単一ファイルなら、ファイルの中を探すだけなので勧めない。
    $singleFileTargets = @($targets | Where-Object { Test-SingleFilePath -TargetPath $_ -WorkingDirectory $WorkingDirectory })
    if ($targets.Count -gt 0 -and $singleFileTargets.Count -eq $targets.Count) { continue }

    if ($changesIntoIndexedDirectory -or $text -match $IndexedPathPattern) { return $true }
    if ($commandIndex -lt 0) { continue }
    if ($targets.Count -eq 0) { return $true }
    if (@($targets | Where-Object { $_ -eq '.' -or $_ -eq './' }).Count -gt 0) { return $true }
  }
  return $false
}

function Get-AgentTranscriptPath {
  <#
    Melore の呼び出しの有無を判定する記録のパスを返す。
    親のエージェントは transcript_path、サブエージェントは
    <transcript_path の拡張子を除いたパス>/subagents/agent-<agent_id>.jsonl。
  #>
  param([string]$TranscriptPath, [string]$AgentId)
  if ([string]::IsNullOrWhiteSpace($TranscriptPath)) { return $null }
  if ([string]::IsNullOrWhiteSpace($AgentId)) { return $TranscriptPath }
  $safeAgentId = $AgentId -replace '[^A-Za-z0-9_-]', '_'
  $sessionDirectory = [System.IO.Path]::ChangeExtension($TranscriptPath, $null).TrimEnd('.')
  return (Join-Path (Join-Path $sessionDirectory 'subagents') "agent-$safeAgentId.jsonl")
}

function Test-MeloreAlreadyUsed {
  <#
    記録に Melore の search / get / references の tool_use があるかを返す。読めないときは「未使用」とみなす。
  #>
  param([string]$TranscriptPath)
  if ([string]::IsNullOrWhiteSpace($TranscriptPath) -or -not (Test-Path -LiteralPath $TranscriptPath)) { return $false }
  try {
    return [bool](Select-String -LiteralPath $TranscriptPath -Pattern $MeloreUsePattern -Quiet)
  } catch {
    return $false
  }
}

$rawPayload = [Console]::In.ReadToEnd()
if ([string]::IsNullOrWhiteSpace($rawPayload)) { exit 0 }

try {
  $payload = $rawPayload | ConvertFrom-Json
} catch {
  exit 0
}

$toolName = [string](Get-PropertyValue $payload 'tool_name')
$toolInput = Get-PropertyValue $payload 'tool_input'
$workingDirectory = [string](Get-PropertyValue $payload 'cwd')
$agentId = [string](Get-PropertyValue $payload 'agent_id')

$shouldHint = switch ($toolName) {
  'Grep' { Test-IndexedSearchRoot -SearchPath ([string](Get-PropertyValue $toolInput 'path')) -WorkingDirectory $workingDirectory }
  { $_ -in @('Bash', 'PowerShell') } { Test-RecursiveSearchCommand -Command ([string](Get-PropertyValue $toolInput 'command')) -WorkingDirectory $workingDirectory }
  default { $false }
}
if (-not $shouldHint) { exit 0 }

$agentTranscriptPath = Get-AgentTranscriptPath -TranscriptPath ([string](Get-PropertyValue $payload 'transcript_path')) -AgentId $agentId
if (Test-MeloreAlreadyUsed -TranscriptPath $agentTranscriptPath) { exit 0 }

$sessionId = [string](Get-PropertyValue $payload 'session_id')
if (-not [string]::IsNullOrWhiteSpace($sessionId)) {
  $counterKey = if ([string]::IsNullOrWhiteSpace($agentId)) { $sessionId } else { "$sessionId.$agentId" }
  $safeCounterKey = $counterKey -replace '[^A-Za-z0-9_.-]', '_'
  $counterDirectory = Join-Path ([System.IO.Path]::GetTempPath()) 'statevia-melore-hint'
  $counterPath = Join-Path $counterDirectory "$safeCounterKey.count"
  try {
    if (-not (Test-Path -LiteralPath $counterDirectory)) { New-Item -ItemType Directory -Path $counterDirectory -Force | Out-Null }
    $count = 0
    if (Test-Path -LiteralPath $counterPath) { [int]::TryParse((Get-Content -LiteralPath $counterPath -Raw).Trim(), [ref]$count) | Out-Null }
    if ($count -ge $MaxHintsPerSession) { exit 0 }
    Set-Content -LiteralPath $counterPath -Value ($count + 1) -Encoding ASCII
  } catch {
    # 回数の記録に失敗しても、勧める文は出す。
  }
}

$output = @{
  hookSpecificOutput = @{
    hookEventName     = 'PreToolUse'
    additionalContext = $HintText
  }
} | ConvertTo-Json -Compress -Depth 4
[Console]::Out.Write($output)
exit 0
