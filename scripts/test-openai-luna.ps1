$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($env:OPENAI_API_KEY)) {
    throw 'OPENAI_API_KEY is not available in this PowerShell process. Set it in the Windows user environment, then open a new PowerShell window.'
}

$body = @{
    model = 'gpt-6-luna'
    instructions = 'Return only the exact text LUNA_API_OK.'
    input = 'Connectivity check.'
    reasoning = @{ effort = 'low' }
    max_output_tokens = 24
    store = $false
} | ConvertTo-Json -Depth 5 -Compress

$headers = @{
    Authorization = "Bearer $env:OPENAI_API_KEY"
}

try {
    $response = Invoke-RestMethod `
        -Uri 'https://api.openai.com/v1/responses' `
        -Method Post `
        -ContentType 'application/json' `
        -Headers $headers `
        -Body $body `
        -TimeoutSec 45
}
catch {
    $status = 'unknown'
    if ($null -ne $_.Exception.Response -and $null -ne $_.Exception.Response.StatusCode) {
        $status = [int]$_.Exception.Response.StatusCode
    }
    throw "Luna API smoke test failed (HTTP $status). Verify OPENAI_API_KEY and access to gpt-6-luna; do not paste the key into chat."
}

if ($response.status -ne 'completed') {
    throw "The Responses API returned status '$($response.status)' instead of completed."
}

$outputText = [string]$response.output_text
if ([string]::IsNullOrWhiteSpace($outputText)) {
    $textParts = [System.Collections.Generic.List[string]]::new()
    foreach ($item in $response.output) {
        if ($item.type -ne 'message') {
            continue
        }
        foreach ($content in $item.content) {
            if ($content.type -eq 'output_text' -and $null -ne $content.text) {
                $textParts.Add([string]$content.text)
            }
        }
    }
    $outputText = [string]::Join('', $textParts)
}

if ($outputText.Trim() -ne 'LUNA_API_OK') {
    throw 'The Responses API call succeeded, but the probe did not return the expected text.'
}

Write-Output 'OpenAI Responses API reachable; gpt-6-luna probe passed.'
