param(
  [Parameter(Mandatory = $true)]
  [string] $Uri,

  [Parameter(Mandatory = $true)]
  [string] $OutFile,

  [Parameter(Mandatory = $true)]
  [string] $ExpectedSha256,

  [ValidateRange(1, 10)]
  [int] $MaxAttempts = 4,

  # The wait before retry N is RetryBaseDelaySeconds * 2^(N-1) seconds. Tests use 0 to avoid waiting.
  [ValidateRange(0, 600)]
  [int] $RetryBaseDelaySeconds = 5
)

$ErrorActionPreference = 'Stop'

# Invoke-WebRequest -MaximumRetryCount only retries when the server answers with an HTTP error status.
# A connection dropped before or during the response ("Unable to read data from the transport
# connection: An existing connection was forcibly closed by the remote host.") throws without a
# response and is never retried, so the whole download is retried explicitly here.
# https://learn.microsoft.com/powershell/module/microsoft.powershell.utility/invoke-webrequest#-maximumretrycount
$expected = $ExpectedSha256.ToLowerInvariant()
$MaxRetryAfterSeconds = 120

for ($attempt = 1; ; $attempt++) {
  try {
    Invoke-WebRequest -Uri $Uri -OutFile $OutFile -UseBasicParsing
    break
  }
  catch {
    # Transport failures have no HTTP response. Of the HTTP failures, only throttling and server errors
    # are transient; any other client error (for example 404 for a pin that no longer exists) is final.
    $statusCode = $null
    if ($null -ne $_.Exception.Response -and $null -ne $_.Exception.Response.StatusCode) {
      $statusCode = [int] $_.Exception.Response.StatusCode
    }

    $statusText = if ($null -ne $statusCode) { " (HTTP $statusCode)" } else { '' }
    $isRetryable = ($null -eq $statusCode) -or ($statusCode -eq 408) -or ($statusCode -eq 429) -or ($statusCode -ge 500)

    # A dropped connection can leave a partial file behind; never let it survive into a retry or a later step.
    Remove-Item -LiteralPath $OutFile -Force -ErrorAction SilentlyContinue

    if (-not $isRetryable -or $attempt -ge $MaxAttempts) {
      throw "Download of '$Uri'$statusText failed after $attempt attempt(s): $($_.Exception.Message)"
    }

    $delay = [int] ($RetryBaseDelaySeconds * [math]::Pow(2, $attempt - 1))

    # Invoke-WebRequest -MaximumRetryCount waited for the server's Retry-After, so keep honoring it
    # (delta-seconds form, capped so a bad value cannot stall the job) when throttled.
    $retryAfter = $null
    if ($null -ne $statusCode) {
      $retryAfter = $_.Exception.Response.Headers.RetryAfter.Delta
    }
    if ($null -ne $retryAfter) {
      $delay = [int] [math]::Min([math]::Ceiling($retryAfter.TotalSeconds), $MaxRetryAfterSeconds)
    }

    Write-Host "Download attempt $attempt of $MaxAttempts failed$statusText; retrying in ${delay}s. $($_.Exception.Message)"
    if ($delay -gt 0) {
      Start-Sleep -Seconds $delay
    }
  }
}

$actualSha256 = (Get-FileHash -LiteralPath $OutFile -Algorithm SHA256).Hash.ToLowerInvariant()
if ($actualSha256 -ne $expected) {
  throw "Checksum verification failed for '$OutFile'. Expected '$expected', got '$actualSha256'."
}
