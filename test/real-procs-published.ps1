# Drives the two PUBLISHED self-contained executables over loopback to verify the
# full console path end-to-end: discovery -> handshake -> messaging -> close.
# Self-contained single-file publishing is what gets past Smart App Control on
# this machine (see README "Windows Application Control note").
$ErrorActionPreference = 'Stop'
$pub  = Join-Path $PSScriptRoot '..\publish'
$ini  = Join-Path $pub 'initiator\initiator.exe'
$rec  = Join-Path $pub 'recipient\recipient.exe'
$port = '41288'

function New-Proc($path, $argline) {
  $psi = New-Object System.Diagnostics.ProcessStartInfo
  $psi.FileName = $path
  $psi.Arguments = $argline
  $psi.RedirectStandardInput  = $true
  $psi.RedirectStandardOutput = $true
  $psi.UseShellExecute = $false
  return [System.Diagnostics.Process]::Start($psi)
}

$recP = New-Proc $rec "--nick bob --auto --disc-port $port"
Start-Sleep -Milliseconds 800
$iniP = New-Proc $ini "--target bob --nick alice --timeout 15 --disc-port $port --bcast 127.0.0.1"

Start-Sleep -Seconds 2
$iniP.StandardInput.WriteLine('hello from alice')
Start-Sleep -Milliseconds 800
$recP.StandardInput.WriteLine('hi alice')
Start-Sleep -Milliseconds 800
$iniP.StandardInput.WriteLine('/quit')

$null = $iniP.WaitForExit(6000)
$null = $recP.WaitForExit(6000)
if (-not $iniP.HasExited) { $iniP.Kill() }
if (-not $recP.HasExited) { $recP.Kill() }

Write-Host "===== INITIATOR ====="
Write-Host $iniP.StandardOutput.ReadToEnd()
Write-Host "===== RECIPIENT ====="
Write-Host $recP.StandardOutput.ReadToEnd()
Write-Host "initiator exit=$($iniP.ExitCode) recipient exit=$($recP.ExitCode)"
