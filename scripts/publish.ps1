#Requires -Version 7
<#
.SYNOPSIS
  发布 EchoGarage（win-x64，框架依赖 .NET 10 Desktop Runtime）。
#>
param(
  [switch]$SelfContained,
  [switch]$NoReadyToRun,
  [string]$Output = 'artifacts/publish/win-x64'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

$env:DOTNET_CLI_HOME = Join-Path $root '.dotnet'
$env:NUGET_PACKAGES = Join-Path $root '.nuget'
$env:TEMP = Join-Path $root '.tmp'
$env:TMP = $env:TEMP
New-Item -ItemType Directory -Force $env:TEMP | Out-Null

$outputPath = Join-Path $root $Output
$arguments = @(
  'publish', (Join-Path $root 'src/EchoGarage.App/EchoGarage.App.csproj'),
  '-c', 'Release',
  '-r', 'win-x64',
  '-o', $outputPath,
  '--nologo',
  '-nodeReuse:false',
  '-p:UseSharedCompilation=false'
)

if ($SelfContained) {
  $arguments += @('--self-contained', 'true', '-p:PublishSingleFile=false')
} else {
  $arguments += @('--self-contained', 'false')
}

if (-not $NoReadyToRun) {
  $arguments += '-p:PublishReadyToRun=true'
}

dotnet @arguments
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

# 附带外部转换工具（flac / lame / ssrc 及许可文件）
$toolsSource = Join-Path $root 'tools'
if (Test-Path $toolsSource) {
  $toolsTarget = Join-Path $outputPath 'tools'
  if (Test-Path $toolsTarget) { Remove-Item -Recurse -Force $toolsTarget }
  Copy-Item -Recurse -Force $toolsSource $toolsTarget
  Write-Host "已复制转换工具：$toolsTarget"
}

Write-Host "发布完成：$outputPath"
