param([Parameter(Mandatory=$true)][string]$Label,[ValidateSet('update','setup','stub','unit')][string]$Mode='update')
$ErrorActionPreference='Stop'
if(Test-Path 'D:\LauncherBuild\R012\artifacts\TESTING-BLOCKED.json'){throw 'R01.2.1 isolation incident: builds/tests stopped. Review preserved evidence before a separately authorized continuation.'}
Push-Location 'D:\LauncherBuild\R012\native-source'
try { & "$PSScriptRoot\Build-Native.ps1" -Mode $Mode -Label $Label; exit $LASTEXITCODE } finally { Pop-Location }
