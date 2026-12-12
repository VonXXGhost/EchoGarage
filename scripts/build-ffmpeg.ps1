#Requires -Version 7
<#
.SYNOPSIS
  在 WSL Docker 中可复现地编译 Audio-Only LGPL v2.1 FFmpeg (win-x64) 及 echogarage_ffmpeg.dll，
  并将 DLL 与 LGPL 许可文件输出到 tools/ffmpeg/。
#>
param(
  [string]$FfmpegVersion = '7.1.6',
  [string]$WslDistro = 'Ubuntu-26.04',
  [string]$Proxy = $env:HTTP_PROXY
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$nativeDir = Join-Path $root 'native\ffmpeg-bridge'
$outputDir = Join-Path $root 'tools\ffmpeg'

$wslNativeDir = (wsl -d $WslDistro -- wslpath -a ($nativeDir -replace '\\', '/')).Trim()
$wslOutputDir = (wsl -d $WslDistro -- wslpath -a ($outputDir -replace '\\', '/')).Trim()

New-Item -ItemType Directory -Force $outputDir | Out-Null

$imageTag = "echogarage-ffmpeg-builder:$FfmpegVersion"
$buildArgs = @('build', '--network=host', '--progress=plain')
if (-not [string]::IsNullOrWhiteSpace($Proxy)) {
  $buildArgs += @('--build-arg', "http_proxy=$Proxy", '--build-arg', "https_proxy=$Proxy", '--build-arg', "HTTP_PROXY=$Proxy", '--build-arg', "HTTPS_PROXY=$Proxy")
}
$buildArgs += @('--build-arg', "FFMPEG_VERSION=$FfmpegVersion", '-t', $imageTag, $wslNativeDir)

Write-Host "正在构建 Audio-Only LGPL FFmpeg $FfmpegVersion (win-x64)..."
& wsl -d $WslDistro -- docker @buildArgs
if ($LASTEXITCODE -ne 0) {
  throw "Docker FFmpeg 构建失败（退出码 $LASTEXITCODE）。"
}

$cid = (& wsl -d $WslDistro -- docker create $imageTag).Trim()
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($cid)) {
  throw "创建临时导出容器失败。"
}

try {
  Get-ChildItem $outputDir -Filter *.dll -ErrorAction SilentlyContinue | Remove-Item -Force
  & wsl -d $WslDistro -- docker cp "${cid}:/out/." $wslOutputDir
  if ($LASTEXITCODE -ne 0) {
    throw "复制编译产物失败（退出码 $LASTEXITCODE）。"
  }
}
finally {
  & wsl -d $WslDistro -- docker rm -f $cid | Out-Null
}

Write-Host "已输出到：$outputDir"
Get-ChildItem $outputDir | Select-Object Name, @{N='KB';E={[math]::Round($_.Length/1KB,1)}} | Format-Table -AutoSize
