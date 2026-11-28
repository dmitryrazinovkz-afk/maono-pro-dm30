param([Parameter(Mandatory=$true)][string]$PythonPath,[string]$WorkRoot='')
$ErrorActionPreference = 'Stop'
$maonoPython = (Resolve-Path -LiteralPath $PythonPath).Path
if ($WorkRoot) { & $maonoPython -B (Join-Path $PSScriptRoot 'run_python_tests.py') --work-root $WorkRoot }
else { & $maonoPython -B (Join-Path $PSScriptRoot 'run_python_tests.py') }
if ($LASTEXITCODE -ne 0) { throw 'Mock Python tests failed.' }
