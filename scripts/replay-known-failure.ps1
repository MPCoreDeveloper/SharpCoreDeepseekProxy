param(
    [string]$OldProxyUrl = "http://localhost:8787",
    [string]$NewProxyUrl = "http://localhost:8788",
    [string]$ApiKey = "test"
)

$payload = @{
    model = "deepseek-reasoner"
    max_tokens = 512
    messages = @(
        @{
            role = "assistant"
            content = "Calling lookup."
            tool_calls = @(
                @{
                    id = "call-repro"
                    type = "function"
                    function = @{
                        name = "lookup"
                        arguments = "{}"
                    }
                }
            )
        },
        @{
            role = "tool"
            tool_call_id = "call-repro"
            content = '{"answer":"captured"}'
        }
    )
    tools = @(
        @{
            type = "function"
            function = @{
                name = "lookup"
                description = "Look up a value"
                parameters = @{ type = "object"; properties = @{} }
            }
        }
    )
} | ConvertTo-Json -Depth 10

foreach ($entry in @(
    @{ Name = "old"; Url = $OldProxyUrl },
    @{ Name = "new"; Url = $NewProxyUrl }
)) {
    Write-Host "[$($entry.Name)] POST $($entry.Url)/v1/chat/completions"
    try {
        $response = Invoke-WebRequest `
            -Uri "$($entry.Url)/v1/chat/completions" `
            -Method Post `
            -Headers @{ Authorization = "Bearer $ApiKey"; "X-Correlation-ID" = "repro-$($entry.Name)" } `
            -ContentType "application/json" `
            -Body $payload `
            -TimeoutSec 30
        Write-Host "status=$([int]$response.StatusCode) correlation=$($response.Headers['X-Correlation-ID'])"
        Write-Host $response.Content
    }
    catch {
        $status = $_.Exception.Response.StatusCode.Value__ 2>$null
        Write-Host "status=$status error=$($_.Exception.Message)"
    }
}
