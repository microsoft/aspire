param(
  [Parameter(Mandatory = $true)]
  [string] $Uri,

  [Parameter(Mandatory = $true)]
  [string] $OutFile,

  [Parameter(Mandatory = $true)]
  [string] $ExpectedSha256,

  [Parameter(Mandatory = $true)]
  [long] $RetryDeadlineUnixSeconds,

  [ValidateRange(1, 10)]
  [int] $MaxAttempts = 4,

  [ValidateRange(0, 300)]
  [int] $RetryDelaySeconds = 5
)

$ErrorActionPreference = 'Stop'

# Invoke-WebRequest -MaximumRetryCount only retries when the server answers with a retryable
# HTTP status. A connection reset while the body is being read (observed from the VS Code
# Marketplace as "Unable to read data from the transport connection: Connection reset by peer")
# surfaces as an exception without a response and is never retried, so look for the
# underlying socket error rather than treating all errors without a response as transient.
function Test-IsRetryableDownloadFailure {
  param([Parameter(Mandatory = $true)] $ErrorRecord)

  $response = $ErrorRecord.Exception.Response
  if ($null -ne $response) {
    $statusCode = [int] $response.StatusCode
    return $statusCode -lt 400 -or $statusCode -ge 500 -or $statusCode -in 408, 429
  }

  for ($exception = $ErrorRecord.Exception; $null -ne $exception; $exception = $exception.InnerException) {
    if ($exception -is [System.Net.Sockets.SocketException] -and
        $exception.SocketErrorCode -eq [System.Net.Sockets.SocketError]::ConnectionReset) {
      return $true
    }
  }

  return $false
}

function Get-RetryAfterSeconds {
  param([Parameter(Mandatory = $true)] $ErrorRecord)

  # Retry-After can be a delay ("Retry-After: 121") or an HTTP date.
  # https://www.rfc-editor.org/rfc/rfc9110#section-10.2.3
  $headers = $ErrorRecord.Exception.Response.Headers
  $retryAfter = $headers.RetryAfter
  if ($null -eq $retryAfter) {
    # The typed parser rejects delta-seconds above Int32.MaxValue (e.g. "Retry-After: 99999999999").
    # Distinguish that from a missing or malformed header so we do not retry ahead of the server.
    if ($headers.Contains('Retry-After') -and "$($headers.NonValidated['Retry-After'])".Trim() -match '^[0-9]+$') {
      return [double]::PositiveInfinity
    }

    return $null
  }

  if ($null -ne $retryAfter.Delta) {
    return $retryAfter.Delta.TotalSeconds
  }

  return [Math]::Max([Math]::Ceiling(($retryAfter.Date - [DateTimeOffset]::UtcNow).TotalSeconds), 0)
}

$retryDeadline = [DateTimeOffset]::FromUnixTimeSeconds($RetryDeadlineUnixSeconds)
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
      if ([double]::IsPositiveInfinity($retryAfterSeconds)) {
        Write-Host "Download of '$Uri' was rate limited with a Retry-After delay outside the supported numeric range."
        throw
      }

      if ($null -ne $retryAfterSeconds) {
        $delay = $retryAfterSeconds
      }
    }

    if ($delay -ge ($retryDeadline - [DateTimeOffset]::UtcNow).TotalSeconds) {
      Write-Host "Download of '$Uri' failed: $($_.Exception.Message) The ${delay}s retry delay does not fit in the remaining retry budget."
      throw
    }

    # Start-Sleep supports at most Int32.MaxValue milliseconds.
    if ($delay -gt 2147483) {
      Write-Host "Download of '$Uri' failed: $($_.Exception.Message) The ${delay}s retry delay is outside the supported sleep range."
      throw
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
