param([string]$OutputRoot = '',[string]$CompilerPath = '')
$ErrorActionPreference = 'Stop'
$maonoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if (!$OutputRoot) { $OutputRoot = Join-Path $maonoRoot 'test-results' }
$maonoOutput = [IO.Path]::GetFullPath($OutputRoot)
if (!$CompilerPath) { $CompilerPath = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe' }
if (!(Test-Path -LiteralPath $CompilerPath -PathType Leaf)) { throw 'C# compiler not found.' }
New-Item -ItemType Directory -Path $maonoOutput -Force | Out-Null
$maonoSources = @('ZzzverDM30.cs','ControlsV2.cs','SoundEditors.cs','SettingHelp.cs','AppStartup.cs','ThinScrollPanel.cs','WindowChrome.cs','InfoTip.cs','VoiceEffects.cs','VoiceAudio.cs','VoiceSystemMicrophone.cs','VoicePanel.cs','NeuralVoiceBridge.cs','AudioInputPresentation.cs','HidRecoveryPolicy.cs') | ForEach-Object { Join-Path $maonoRoot ('desktop\'+$_) }
$maonoTests = @(
    @{file='VoiceEffectsChecks.cs';main='ZzzverDM30.VoiceEffectsChecks';output='directory'},
    @{file='VoiceAudioTests.cs';main='ZzzverDM30.VoiceAudioTests';output='directory'},
    @{file='VoiceSystemMicrophoneTests.cs';main='ZzzverDM30.VoiceSystemMicrophoneTests';output='directory'},
    @{file='VoiceGlobalModeChecks.cs';main='ZzzverDM30.VoiceGlobalModeChecks';output='file'},
    @{file='VoiceDeviceSelectionChecks.cs';main='ZzzverDM30.VoiceDeviceSelectionChecks';output='file'},
    @{file='AudioInputPresentationChecks.cs';main='AudioInputPresentationChecks';output='none'},
    @{file='HidRecoveryChecks.cs';main='HidRecoveryChecks';output='none'},
    @{file='VoiceRadioSquelchChecks.cs';main='ZzzverDM30.VoiceRadioSquelchChecks';output='directory'},
    @{file='VoicePanel5Checks.cs';main='V5PanelChecks';output='directory'}
)
foreach ($maonoTest in $maonoTests) {
    $maonoName = [IO.Path]::GetFileNameWithoutExtension($maonoTest.file)
    $maonoFolder = Join-Path $maonoOutput $maonoName
    New-Item -ItemType Directory -Path $maonoFolder -Force | Out-Null
    $maonoExe = Join-Path $maonoFolder ($maonoName+'.exe')
    & $CompilerPath /nologo /target:exe /platform:x64 /optimize+ /codepage:65001 /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.Core.dll /reference:System.Web.Extensions.dll "/main:$($maonoTest.main)" "/out:$maonoExe" $maonoSources (Join-Path $maonoRoot ('desktop\tests\'+$maonoTest.file))
    if ($LASTEXITCODE -ne 0) { throw "Test compilation failed: $maonoName" }
    if ($maonoTest.output -eq 'directory') { & $maonoExe $maonoFolder }
    elseif ($maonoTest.output -eq 'file') { & $maonoExe (Join-Path $maonoFolder 'report.json') }
    else { & $maonoExe }
    if ($LASTEXITCODE -ne 0) { throw "Test failed: $maonoName" }
}
# All entrypoints above use synthetic data/fake backends. Never add the optional
# VoiceAudioTests --enumerate argument to this hardware-free test command.
Write-Output 'All desktop mock checks passed.'
