param(
    [string]$PythonPath = '',
    [string]$OutputRoot = '',
    [string]$CompilerPath = ''
)
$ErrorActionPreference = 'Stop'
$maonoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if (!$OutputRoot) { $OutputRoot = Join-Path $maonoRoot 'dist' }
$maonoOutput = [IO.Path]::GetFullPath($OutputRoot)
$maonoBuild = Join-Path $maonoOutput '.build'
$maonoApp = Join-Path $maonoOutput 'Maono Pro'
if (!$CompilerPath) { $CompilerPath = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe' }
if (!(Test-Path -LiteralPath $CompilerPath -PathType Leaf)) { throw 'C# compiler not found. Supply -CompilerPath for an installed compatible compiler.' }
if ($PythonPath) {
    $PythonPath = (Resolve-Path -LiteralPath $PythonPath).Path
    if (!(Test-Path -LiteralPath $PythonPath -PathType Leaf)) { throw 'Supply the path to your own installed Python executable.' }
}
foreach ($maonoDirectory in @($maonoBuild,$maonoApp,(Join-Path $maonoApp 'host'),(Join-Path $maonoApp 'optional-ai'),(Join-Path $maonoApp 'panel'),(Join-Path $maonoApp 'desktop'),(Join-Path $maonoApp 'assets'))) {
    New-Item -ItemType Directory -Path $maonoDirectory -Force | Out-Null
}
$maonoIconGenerator = Join-Path $maonoBuild 'RenderHaloIcon.exe'
& $CompilerPath /nologo /target:exe /platform:x64 /optimize+ /codepage:65001 /reference:System.Drawing.dll "/out:$maonoIconGenerator" (Join-Path $maonoRoot 'desktop\assets\RenderHaloIcon.cs')
if ($LASTEXITCODE -ne 0) { throw 'Icon source compilation failed.' }
& $maonoIconGenerator $maonoBuild
if ($LASTEXITCODE -ne 0) { throw 'Icon generation failed.' }
$maonoAiIconGenerator = Join-Path $maonoBuild 'RenderAiIcon.exe'
& $CompilerPath /nologo /target:exe /platform:x64 /optimize+ /codepage:65001 /reference:System.Drawing.dll "/out:$maonoAiIconGenerator" (Join-Path $maonoRoot 'desktop\assets\RenderAiIcon.cs')
if ($LASTEXITCODE -ne 0) { throw 'AI icon source compilation failed.' }
& $maonoAiIconGenerator (Join-Path $maonoBuild 'maono-pro-z-diagonal-transparent.ico') (Join-Path $maonoBuild 'maono-pro-z-diagonal-transparent.png') $maonoBuild
if ($LASTEXITCODE -ne 0) { throw 'AI icon generation failed.' }
$maonoIcon = Join-Path $maonoBuild 'maono-pro-z-ai-v521.ico'
Copy-Item -LiteralPath $maonoIcon -Destination (Join-Path $maonoApp 'assets\maono-pro-z.ico')
Copy-Item -LiteralPath (Join-Path $maonoBuild 'maono-pro-z-ai-v521.png') -Destination (Join-Path $maonoApp 'assets\maono-pro-z.png')
$maonoSources = @('ZzzverDM30.cs','ControlsV2.cs','SoundEditors.cs','SettingHelp.cs','AppStartup.cs','ThinScrollPanel.cs','WindowChrome.cs','InfoTip.cs','VoiceEffects.cs','VoiceAudio.cs','VoiceSystemMicrophone.cs','VoicePanel.cs','NeuralVoiceBridge.cs','AudioInputPresentation.cs','HidRecoveryPolicy.cs') | ForEach-Object { Join-Path $maonoRoot ('desktop\'+$_) }
$maonoExe = Join-Path $maonoApp 'Maono Pro.exe'
& $CompilerPath /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.Core.dll /reference:System.Web.Extensions.dll "/win32manifest:$(Join-Path $maonoRoot 'desktop\app.manifest')" "/win32icon:$maonoIcon" "/out:$maonoExe" $maonoSources
if ($LASTEXITCODE -ne 0) { throw 'Maono Pro compilation failed.' }
$maonoHost = @('device_controller.py','device_discovery.py','device_settings.py','device_stdio.py','effects.py','equalizer.py','profiles.py','protocol.py','rgb_session.py','rgb_worker.py','rgb_diagnostics.py','windows_hid.py','panel_server.py','frame_v2_adapter.py','dm30_diag_v2.py','rgb_transport_trace.py','__init__.py')
foreach ($maonoName in $maonoHost) { Copy-Item -LiteralPath (Join-Path $maonoRoot ('host\'+$maonoName)) -Destination (Join-Path $maonoApp ('host\'+$maonoName)) }
foreach ($maonoName in @('neural_worker.py','state_codec.py','effect_processors.py','radio_squelch.py')) { Copy-Item -LiteralPath (Join-Path $maonoRoot ('optional-ai\'+$maonoName)) -Destination (Join-Path $maonoApp ('optional-ai\'+$maonoName)) }
foreach ($maonoName in @('index.html','style.css','app.js')) { Copy-Item -LiteralPath (Join-Path $maonoRoot ('panel\'+$maonoName)) -Destination (Join-Path $maonoApp ('panel\'+$maonoName)) }
if ($PythonPath) {
    @{python=$PythonPath} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $maonoApp 'desktop\appsettings.json') -Encoding UTF8
}
# This script compiles and stages owned files only. It never starts Maono Pro,
# changes startup/device defaults, accesses USB/audio, or downloads dependencies.
[ordered]@{built=$true;application=$maonoExe;sha256=(Get-FileHash -LiteralPath $maonoExe).Hash.ToLowerInvariant();python_configured=[bool]$PythonPath;third_party_runtime_included=$false;firmware_included=$false;app_started=$false} | ConvertTo-Json
