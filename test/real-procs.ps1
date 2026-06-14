# Drives the two real built executables over loopback to verify the console
# (stdin/stdout) path end-to-end: discovery -> handshake -> messaging -> close.
$ErrorActionPreference = 'Stop'
$base = Join-Path $PSScriptRoot '..\src'
$ini  = Join-Path $base 'Lcmp.Initiator\bin\Debug\net8.0\initiator.dll'
$rec  = Join-Path $base 'Lcmp.Recipient\bin\Debug\net8.0\recipient.dll'
$port = '41295'

# Launch via the trusted `dotnet` host (the native apphost .exe can be blocked
# by Windows Application Control on freshly-built binaries).
function New-Proc($dll, $argline) {
  $psi = New-Object System.Diagnostics.ProcessStartInfo
  $psi.FileName = 'dotnet'
  $psi.Arguments = "`"$dll`" $argline"
  $psi.RedirectStandardInput  = $true
  $psi.RedirectStandardOutput = $true
  $psi.UseShellExecute = $false
  $p = [System.Diagnostics.Process]::Start($psi)
  return $p
}

$recP = New-Proc $rec "--nick bob --auto --disc-port $port"
Start-Sleep -Milliseconds 1200
$iniP = New-Proc $ini "--target bob --nick alice --timeout 15 --disc-port $port --bcast 127.0.0.1"

# Wait for the handshake, then exchange messages and quit.
Start-Sleep -Seconds 2
$iniP.StandardInput.WriteLine('hello from alice')
Start-Sleep -Milliseconds 800
$recP.StandardInput.WriteLine('hi alice')
Start-Sleep -Milliseconds 800
$iniP.StandardInput.WriteLine('/quit')

$iniDone = $iniP.WaitForExit(6000)
$recDone = $recP.WaitForExit(6000)
if (-not $iniDone) { $iniP.Kill() }
if (-not $recDone) { $recP.Kill() }

Write-Host "===== INITIATOR ====="
Write-Host $iniP.StandardOutput.ReadToEnd()
Write-Host "===== RECIPIENT ====="
Write-Host $recP.StandardOutput.ReadToEnd()
Write-Host "initiator exit=$($iniP.ExitCode) recipient exit=$($recP.ExitCode)"
