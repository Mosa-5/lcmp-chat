# Publishes both apps as self-contained single-file executables into .\publish\.
# On Windows machines with Smart App Control enabled, these published exes run
# while plain `dotnet run` of the freshly built DLLs may be blocked (0x800711C7).
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$rid  = 'win-x64'

Write-Host "Publishing Initiator..."
dotnet publish (Join-Path $root 'src\Lcmp.Initiator\Lcmp.Initiator.csproj') `
  -c Release -r $rid --self-contained true -p:PublishSingleFile=true `
  -o (Join-Path $root 'publish\initiator') --nologo | Select-Object -Last 1

Write-Host "Publishing Recipient..."
dotnet publish (Join-Path $root 'src\Lcmp.Recipient\Lcmp.Recipient.csproj') `
  -c Release -r $rid --self-contained true -p:PublishSingleFile=true `
  -o (Join-Path $root 'publish\recipient') --nologo | Select-Object -Last 1

Write-Host ""
Write-Host "Done. Run them in two terminals:"
Write-Host "  .\publish\recipient\recipient.exe --nick bob"
Write-Host "  .\publish\initiator\initiator.exe --target bob --nick alice"
