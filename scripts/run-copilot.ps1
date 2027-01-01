[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateNotNullOrEmpty()]
    [string]$Prompt,

    [Parameter(Mandatory = $true)]
    [ValidateNotNullOrEmpty()]
    [string]$Model,

    [Parameter(Mandatory = $true)]
    [ValidateSet('none', 'minimal', 'low', 'medium', 'high', 'xhigh', 'max')]
    [string]$ReasoningEffort,

    [Parameter(Mandatory = $false)]
    [ValidateNotNullOrEmpty()]
    [string]$McpConfig,

    [Parameter(Mandatory = $false)]
    [string]$SessionId,

    [Parameter(Mandatory = $false)]
    [ValidateNotNullOrEmpty()]
    [string]$AttachmentPath,

    [Parameter(Mandatory = $false)]
    [switch]$DisableTools
)

$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSVersion.Major -lt 7) {
    throw 'PowerShell 7 or later is required to preserve Copilot CLI prompt arguments.'
}

$copilot = Get-Command copilot -ErrorAction Stop
if ($copilot.CommandType -notin @('Application', 'ExternalScript')) {
    throw 'The copilot command did not resolve to an executable script or application.'
}

$arguments = @(
    '--model', $Model,
    '--reasoning-effort', $ReasoningEffort,
    '--secret-env-vars=OPENAI_API_KEY',
    '--silent',
    '--stream', 'on'
)
if (-not $DisableTools) {
    $arguments += '--allow-all'
}
if ($SessionId) {
    $arguments += @('--session-id', $SessionId)
}
if ($AttachmentPath) {
    if (-not (Test-Path -LiteralPath $AttachmentPath -PathType Leaf)) {
        throw 'The Copilot attachment file does not exist.'
    }
    $arguments += @('--attachment', $AttachmentPath)
}
$arguments += @('--prompt', $Prompt)
if ($McpConfig) {
    $arguments += @('--additional-mcp-config', "@$McpConfig")
}
if ($DisableTools) {
    $arguments += '--available-tools'
}

& $copilot.Source @arguments
exit $LASTEXITCODE
