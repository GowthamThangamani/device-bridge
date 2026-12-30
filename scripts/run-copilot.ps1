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
    [string]$SessionId
)

$ErrorActionPreference = 'Stop'
$copilot = Get-Command copilot -ErrorAction Stop
if ($copilot.CommandType -notin @('Application', 'ExternalScript')) {
    throw 'The copilot command did not resolve to an executable script or application.'
}

$arguments = @(
    '--model', $Model,
    '--reasoning-effort', $ReasoningEffort,
    '--silent'
)
if ($SessionId) {
    $arguments += @('--session-id', $SessionId)
}
$arguments += @('--prompt', $Prompt)
if ($McpConfig) {
    $arguments += @('--additional-mcp-config', "@$McpConfig")
}

& $copilot.Source @arguments
exit $LASTEXITCODE
