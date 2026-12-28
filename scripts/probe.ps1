param([Parameter(Mandatory=$true)][ValidateRange(1,65535)][int]$Port)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Net.Http
$handler = [System.Net.Http.HttpClientHandler]::new()
$handler.UseProxy = $false
$handler.AllowAutoRedirect = $false
$client = [System.Net.Http.HttpClient]::new($handler)
$client.Timeout = [TimeSpan]::FromSeconds(5)
$client.MaxResponseContentBufferSize = 1048576
try {
    $response = $client.GetAsync("http://127.0.0.1:$Port/v1/models").GetAwaiter().GetResult()
    Write-Output ("HTTP " + [int]$response.StatusCode)
    if ($response.StatusCode -eq 200) {
        $body = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
        $ids = @($body.data | Where-Object { $_.id -is [string] -and $_.id.Length -gt 0 })
        Write-Output ("Model IDs found: " + $ids.Count)
    }
} finally {
    if ($response) { $response.Dispose() }
    $client.Dispose()
}
