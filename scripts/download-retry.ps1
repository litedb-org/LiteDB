# Dot-source this file. Same rules as scripts/download_retry.py.
function Save-Download {
    <#
    .SYNOPSIS
    Save a URL to a file. Ask again after HTTP 429, HTTP 5xx, a timeout or a broken connection.
    .DESCRIPTION
    Any other answer fails at once. For content without a fixed SHA-256; the caller verifies it.
    #>
    param(
        [Parameter(Mandatory = $true)][string]$Uri,
        [Parameter(Mandatory = $true)][string]$OutFile,
        [int[]]$PauseSeconds = @(3, 9, 27),
        [int]$MaxRetryAfterSeconds = 30,
        [int]$TimeoutSeconds = 60
    )
    $attempts = @()
    while ($true) {
        $asked = 0
        try {
            # -TimeoutSec ends with the headers; the other limit covers a body that stalls.
            $response = Invoke-WebRequest $Uri -OutFile $OutFile -PassThru -SkipHttpErrorCheck -ErrorAction Stop `
                -TimeoutSec $TimeoutSeconds -OperationTimeoutSeconds $TimeoutSeconds
            $status = [int]$response.StatusCode
            if ($status -ge 200 -and $status -lt 300) { return }
            $attempts += "HTTP $status"
            $retry = $status -eq 429 -or $status -ge 500
            $header = [string]($response.Headers['Retry-After'] | Select-Object -First 1)
            $date = [DateTimeOffset]::MinValue
            if ($header -match '^\d{1,9}$') { $asked = [int]$header }
            elseif ([DateTimeOffset]::TryParse($header, [ref]$date)) {
                $asked = [Math]::Ceiling(($date - [DateTimeOffset]::UtcNow).TotalSeconds)
            }
        } catch [System.Net.Http.HttpRequestException], [System.OperationCanceledException], [System.IO.IOException] {
            $attempts += $_.Exception.GetBaseException().Message
            $retry = $true
        }
        # The body of an error answer must not stay behind as the file.
        Remove-Item $OutFile -Force -ErrorAction SilentlyContinue
        if (!$retry -or $attempts.Count -gt $PauseSeconds.Count) {
            throw "Downloading $Uri failed. Attempts: $($attempts -join '; ')."
        }
        $pause = [Math]::Max($PauseSeconds[$attempts.Count - 1], [Math]::Min($asked, $MaxRetryAfterSeconds))
        Write-Host "${Uri}: $($attempts[-1]), next attempt in $pause s"
        Start-Sleep -Seconds $pause
    }
}
