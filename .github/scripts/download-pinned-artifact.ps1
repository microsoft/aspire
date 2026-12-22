param(
  [Parameter(Mandatory = $true)]
  [string] $Uri,

  [Parameter(Mandatory = $true)]
  [string] $OutFile,

  [Parameter(Mandatory = $true)]
  [string] $ExpectedSha256,

  [ValidateRange(1, 10)]
  [int] $MaxAttempts = 4,

  [ValidateRange(0, 300)]
  [int] $RetryDelaySeconds = 5
)

$ErrorActionPreference = 'Stop'

# Invoke-WebRequest -MaximumRetryCount only retries when the server answers with a retryable
# HTTP status. A connection reset while the body is being read (observed from the VS Code
# Marketplace as "Unable to read data from the transport connection: Connection reset by peer")
# surfaces as an exception without a response and is never retried, so retry here instead.
function Test-IsRetryableDownloadFailure {
  param([Parameter(Mandatory = $true)] $ErrorRecord)

  $response = $ErrorRecord.Exception.Response
  if ($null -eq $response) {
    return $true
  }

  $statusCode = [int] $response.StatusCode
  return $statusCode -lt 400 -or $statusCode -ge 500 -or $statusCode -in 408, 429
}

# Invoke-WebRequest honors Retry-After on 429 responses, so keep honoring it (and only there). A
# longer wait than $MaxRetryAfterSeconds is not worth holding the job for, and retrying earlier than
# the server asked would only burn attempts, so the caller fails instead.
$MaxRetryAfterSeconds = 120

function Get-RetryAfterSeconds {
  param([Parameter(Mandatory = $true)] $ErrorRecord)

  $headers = $ErrorRecord.Exception.Response.Headers
  $retryAfter = $headers.RetryAfter
  if ($null -eq $retryAfter) {
    # The typed parser rejects delta-seconds that overflow Int32 (for example "Retry-After: 99999999999"),
    # so read the raw value to still treat it as a delay that is too long.
    if ($headers.Contains('Retry-After')) {
      $raw = "$($headers.NonValidated['Retry-After'])".Trim()
      if ($raw -match '^\d+$') {
        return [double] $raw
      }
    }

    return $null
  }

  $seconds = if ($null -ne $retryAfter.Delta) {
    $retryAfter.Delta.TotalSeconds
  }
  elseif ($null -ne $retryAfter.Date) {
    ($retryAfter.Date - [DateTimeOffset]::UtcNow).TotalSeconds
  }
  else {
    return $null
  }

  # Not narrowed to an int: a far-future date would overflow and hide the 429 behind a cast error.
  return [Math]::Max([Math]::Ceiling($seconds), 0)
}

for ($attempt = 1; $attempt -le $MaxAttempts; $attempt++) {
  try {
    Invoke-WebRequest -Uri $Uri -OutFile $OutFile
    break
  }
  catch {
    if ($attempt -eq $MaxAttempts -or -not (Test-IsRetryableDownloadFailure -ErrorRecord $_)) {
      throw
    }

    $delay = $attempt * $RetryDelaySeconds
    if ($null -ne $_.Exception.Response -and [int] $_.Exception.Response.StatusCode -eq 429) {
      $retryAfterSeconds = Get-RetryAfterSeconds -ErrorRecord $_
      if ($retryAfterSeconds -gt $MaxRetryAfterSeconds) {
        Write-Host "Download of '$Uri' was rate limited with Retry-After of ${retryAfterSeconds}s, which exceeds the ${MaxRetryAfterSeconds}s limit."
        throw
      }

      if ($null -ne $retryAfterSeconds -and $retryAfterSeconds -gt $delay) {
        $delay = $retryAfterSeconds
      }
    }

    Write-Host "Download of '$Uri' failed: $($_.Exception.Message) Retrying in ${delay}s (attempt $($attempt + 1) of $MaxAttempts)."
    Remove-Item -LiteralPath $OutFile -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds $delay
  }
}

# A checksum mismatch is not retried: the artifact is pinned, so a different payload is a
# real problem rather than a transient network failure.
$actualSha256 = (Get-FileHash -Path $OutFile -Algorithm SHA256).Hash.ToLowerInvariant()
if ($actualSha256 -ne $ExpectedSha256) {
  throw "Checksum verification failed for '$OutFile'. Expected '$ExpectedSha256', got '$actualSha256'."
}
