#requires -Version 5.1
<#
.SYNOPSIS
    Offline player helper to register a downloaded TTC 3B or 7B .gguf file into local Ollama
    without hand-writing a Modelfile or pulling remote images.
#>
param(
    [Parameter(Mandatory)][string]$GgufPath,
    [ValidateSet('Auto', '3B', '7B')][string]$Tier = 'Auto',
    [string]$ExpectedSha256 = '',
    [string]$OllamaHost = '127.0.0.1:11434',
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $GgufPath -PathType Leaf)) {
    throw "GGUF file not found: $GgufPath"
}
$fi = Get-Item -LiteralPath (Resolve-Path -LiteralPath $GgufPath).ProviderPath
if ($fi.Length -lt 64) { throw "File is too small to be a valid GGUF model: $($fi.FullName)" }

$hdr = New-Object byte[] 8
$fs = [IO.File]::OpenRead($fi.FullName)
try { $n = $fs.Read($hdr, 0, 8) } finally { $fs.Dispose() }
if ($n -lt 8 -or [Text.Encoding]::ASCII.GetString($hdr, 0, 4) -ne 'GGUF') {
    throw "Invalid GGUF magic header in $($fi.FullName)"
}
$ver = [BitConverter]::ToUInt32($hdr, 4)
if ($ver -ne 2 -and $ver -ne 3) {
    throw "Unsupported GGUF format version: $ver"
}

if ($ExpectedSha256) {
    $actual = (Get-FileHash -LiteralPath $fi.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actual -ne $ExpectedSha256.Trim().ToLowerInvariant()) {
        throw "SHA-256 mismatch: expected=$ExpectedSha256 actual=$actual"
    }
}

$resolvedTier = $Tier
if ($resolvedTier -eq 'Auto') {
    if ($fi.Name -match '7b') { $resolvedTier = '7B' }
    elseif ($fi.Name -match '3b') { $resolvedTier = '3B' }
    elseif ($fi.Length -ge 3200000000) { $resolvedTier = '7B' }
    else { $resolvedTier = '3B' }
}

$tag = if ($resolvedTier -eq '7B') {
    'cheatl-qwen25-7b-sftv100-dpo-q28:q4_K_M'
} else {
    'cheatl-qwen25-3b-sftv100-q10:q4_K_M'
}

if ($OllamaHost -notmatch '^(127\.0\.0\.1|localhost|\[::1\]):\d+$') {
    throw "OllamaHost must be a local loopback address: $OllamaHost"
}

$ollamaExe = @(
    (Join-Path $env:LOCALAPPDATA 'Programs\Ollama\ollama.exe'),
    (Join-Path $env:ProgramFiles 'Ollama\ollama.exe')
) | Where-Object { $_ -and (Test-Path -LiteralPath $_ -PathType Leaf) } | Select-Object -First 1
if (-not $ollamaExe) {
    $cmd = Get-Command ollama -ErrorAction SilentlyContinue
    if ($cmd) { $ollamaExe = $cmd.Source }
}
if (-not $ollamaExe) {
    Write-Host "Local Ollama not found. Install it first with:"
    Write-Host "  winget install --id Ollama.Ollama -e"
    Write-Host "Or download from: https://ollama.com/download/windows"
    exit 2
}

$normPath = $fi.FullName.Replace('\', '/').Replace('"', '\"')
$modelfile = @"
FROM "$normPath"
TEMPLATE """{{- if .Messages }}
{{- if or .System .Tools }}<|im_start|>system
{{- if .System }}
{{ .System }}
{{- end }}
{{- if .Tools }}

# Tools

You may call one or more functions to assist with the user query.

You are provided with function signatures within <tools></tools> XML tags:
<tools>
{{- range .Tools }}
{"type": "function", "function": {{ .Function }}}
{{- end }}
</tools>

For each function call, return a json object with function name and arguments within <tool_call></tool_call> XML tags:
<tool_call>
{"name": <function-name>, "arguments": <args-json-object>}
</tool_call>
{{- end }}<|im_end|>
{{ end }}
{{- range `$i, `$_ := .Messages }}
{{- `$last := eq (len (slice `$.Messages `$i)) 1 -}}
{{- if eq .Role "user" }}<|im_start|>user
{{ .Content }}<|im_end|>
{{ else if eq .Role "assistant" }}<|im_start|>assistant
{{ if .Content }}{{ .Content }}
{{- else if .ToolCalls }}<tool_call>
{{ range .ToolCalls }}{"name": "{{ .Function.Name }}", "arguments": {{ .Function.Arguments }}}
{{ end }}</tool_call>
{{- end }}{{ if not `$last }}<|im_end|>
{{ end }}
{{- else if eq .Role "tool" }}<|im_start|>user
<tool_response>
{{ .Content }}
</tool_response><|im_end|>
{{ end }}
{{- if and (ne .Role "assistant") `$last }}<|im_start|>assistant
{{ end }}
{{- end }}
{{- else }}
{{- if .System }}<|im_start|>system
{{ .System }}<|im_end|>
{{ end }}{{ if .Prompt }}<|im_start|>user
{{ .Prompt }}<|im_end|>
{{ end }}<|im_start|>assistant
{{ end }}{{ .Response }}{{ if .Response }}<|im_end|>{{ end }}"""
SYSTEM """You are Qwen, created by Alibaba Cloud. You are a helpful assistant."""
PARAMETER stop "<|im_end|>"
PARAMETER stop "<|endoftext|>"
PARAMETER num_ctx 4096
"@

if ($DryRun) {
    Write-Output ([ordered]@{
        dry_run       = $true
        gguf_path     = $fi.FullName
        gguf_version  = $ver
        resolved_tier = $resolvedTier
        target_tag    = $tag
        ollama_exe    = $ollamaExe
        ollama_host   = $OllamaHost
    } | ConvertTo-Json -Compress)
    exit 0
}

$tmpMf = Join-Path ([IO.Path]::GetTempPath()) ("cheatl-install-" + [guid]::NewGuid().ToString('N') + ".Modelfile")
try {
    [IO.File]::WriteAllText($tmpMf, $modelfile, (New-Object Text.UTF8Encoding($false)))
    $env:OLLAMA_HOST = $OllamaHost
    $env:OLLAMA_NO_CLOUD = '1'
    $env:OLLAMA_CREATE_REMOTE = '0'
    $env:OLLAMA_NOPRUNE = '1'
    & $ollamaExe create $tag -f $tmpMf
    if ($LASTEXITCODE -ne 0) { throw "ollama create exited with code $LASTEXITCODE" }
    Write-Host "Imported $tag successfully. Open TTC -> Local AI menu to enable it."
}
finally {
    if (Test-Path -LiteralPath $tmpMf) { Remove-Item -LiteralPath $tmpMf -Force }
}
