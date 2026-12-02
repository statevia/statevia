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
  - そのセッションで既に mcp__melore__ を呼んでいる（transcript_path を見て判定する）。
  - そのセッションで既に上限回数（$MaxHintsPerSession）だけ勧めている。回数はセッション ID ごとの一時ファイルに残す。

  ツールの実行は止めない。permissionDecision は返さず、hookSpecificOutput.additionalContext だけを返す。
  入力が読めない・想定外の形のときは何も出力せずに終了する（grep を妨げない側に倒す）。
#>

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# 1 セッションで勧める回数の上限。毎回出すと呼び出し元探しの grep でも煩くなるため、数回に絞る。
$MaxHintsPerSession = 3

$HintText = '場所探しなら先に Melore: ToolSearch で select:mcp__melore__search,mcp__melore__get を読み込み search を使う。呼び出し元・リテラルの探索ならこのまま grep でよい。'

# Melore の索引に入っているディレクトリ（AGENTS.md は単体ファイルなので対象外）。
$IndexedPathPattern = '(^|[\\/"''\s])(docs|\.spec|dotnet)([\\/"''\s]|$)'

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

function Test-IndexedSearchRoot {
  <#
    Grep ツールの path が Melore の索引の範囲に当たるかを返す。
    未指定・"."・リポジトリ直下は全体を探すので対象とみなす。
  #>
  param([string]$SearchPath, [string]$WorkingDirectory)
  if ([string]::IsNullOrWhiteSpace($SearchPath)) { return $true }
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
  #>
  param([string]$Command)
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

    if ($changesIntoIndexedDirectory -or $text -match $IndexedPathPattern) { return $true }

    # 引用符を一塊として語に分け、オプションと最初の非オプション（検索パターン）を除いた残りを検索対象とみなす。
    $tokens = [regex]::Matches($text, '"[^"]*"|''[^'']*''|\S+') | ForEach-Object { $_.Value }
    $commandIndex = -1
    for ($index = 0; $index -lt $tokens.Count; $index++) {
      if ($tokens[$index] -in @('grep', 'rg', 'findstr')) { $commandIndex = $index; break }
    }
    if ($commandIndex -lt 0) { continue }
    $operands = @($tokens | Select-Object -Skip ($commandIndex + 1) | Where-Object { -not ($_.StartsWith('-') -or $_.StartsWith('/')) -or $_ -eq '.' -or $_ -like '/*/*' })
    $targets = @($operands | Select-Object -Skip 1)
    if ($targets.Count -eq 0) { return $true }
    if (@($targets | Where-Object { $_ -eq '.' -or $_ -eq './' }).Count -gt 0) { return $true }
  }
  return $false
}

function Test-MeloreAlreadyUsed {
  <# セッション記録に mcp__melore__ の呼び出しがあるかを返す。読めないときは「未使用」とみなす。 #>
  param([string]$TranscriptPath)
  if ([string]::IsNullOrWhiteSpace($TranscriptPath) -or -not (Test-Path -LiteralPath $TranscriptPath)) { return $false }
  try {
    return [bool](Select-String -LiteralPath $TranscriptPath -SimpleMatch -Pattern '"name":"mcp__melore__' -Quiet)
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

$shouldHint = switch ($toolName) {
  'Grep' { Test-IndexedSearchRoot -SearchPath ([string](Get-PropertyValue $toolInput 'path')) -WorkingDirectory $workingDirectory }
  { $_ -in @('Bash', 'PowerShell') } { Test-RecursiveSearchCommand -Command ([string](Get-PropertyValue $toolInput 'command')) }
  default { $false }
}
if (-not $shouldHint) { exit 0 }

if (Test-MeloreAlreadyUsed -TranscriptPath ([string](Get-PropertyValue $payload 'transcript_path'))) { exit 0 }

$sessionId = [string](Get-PropertyValue $payload 'session_id')
if (-not [string]::IsNullOrWhiteSpace($sessionId)) {
  $safeSessionId = $sessionId -replace '[^A-Za-z0-9_-]', '_'
  $counterDirectory = Join-Path ([System.IO.Path]::GetTempPath()) 'statevia-melore-hint'
  $counterPath = Join-Path $counterDirectory "$safeSessionId.count"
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
