<#
.SYNOPSIS
  VrcWindowRtsp が使用する外部バイナリ（mediamtx.exe / ffmpeg.exe）を取得し、tools\ へ配置するスクリプト。
.DESCRIPTION
  MediaMTX（MIT License）と FFmpeg（GPL / essentialsビルド）の公式リリースを取得します。
  本スクリプトは開発・セットアップ時の手動実行用です。アプリ本体は外部通信を行いません。
#>
param(
    [string]$OutputDir = (Join-Path $PSScriptRoot "..\tools")
)

$ErrorActionPreference = "Stop"
New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
$tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("vrc_rtsp_fetch_" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force -Path $tempDir | Out-Null

try {
    Write-Host "=== 1/2 MediaMTX (Windows amd64) を取得中 ===" -ForegroundColor Cyan
    $mtxRelease = Invoke-RestMethod -Uri "https://api.github.com/repos/bluenviron/mediamtx/releases/latest" -Headers @{ "User-Agent" = "VrcWindowRtsp-Fetch" }
    $mtxAsset = $mtxRelease.assets | Where-Object { $_.name -match "windows_amd64\.zip$" } | Select-Object -First 1
    if (-not $mtxAsset) {
        throw "MediaMTX の Windows amd64 リリースが見つかりませんでした。"
    }
    $mtxZip = Join-Path $tempDir "mediamtx.zip"
    Invoke-WebRequest -Uri $mtxAsset.browser_download_url -OutFile $mtxZip
    $mtxExtract = Join-Path $tempDir "mediamtx"
    Expand-Archive -Path $mtxZip -DestinationPath $mtxExtract -Force
    $mtxExe = Get-ChildItem -Path $mtxExtract -Filter "mediamtx.exe" -Recurse | Select-Object -First 1
    if (-not $mtxExe) {
        throw "展開したアーカイブ内に mediamtx.exe が見つかりませんでした。"
    }
    Copy-Item -Path $mtxExe.FullName -Destination (Join-Path $OutputDir "mediamtx.exe") -Force
    $mtxLicense = Get-ChildItem -Path $mtxExtract -Filter "LICENSE*" -Recurse | Select-Object -First 1
    if ($mtxLicense) {
        Copy-Item -Path $mtxLicense.FullName -Destination (Join-Path $OutputDir "MEDIAMTX_LICENSE.txt") -Force
    }
    Write-Host "配置完了: $OutputDir\mediamtx.exe ($($mtxRelease.tag_name))" -ForegroundColor Green

    Write-Host "=== 2/2 FFmpeg (Windows 64bit essentials) を取得中 ===" -ForegroundColor Cyan
    $ffZip = Join-Path $tempDir "ffmpeg.zip"
    Invoke-WebRequest -Uri "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip" -OutFile $ffZip
    $ffExtract = Join-Path $tempDir "ffmpeg"
    Expand-Archive -Path $ffZip -DestinationPath $ffExtract -Force
    $ffExe = Get-ChildItem -Path $ffExtract -Filter "ffmpeg.exe" -Recurse | Select-Object -First 1
    if (-not $ffExe) {
        throw "展開したアーカイブ内に ffmpeg.exe が見つかりませんでした。"
    }
    Copy-Item -Path $ffExe.FullName -Destination (Join-Path $OutputDir "ffmpeg.exe") -Force
    $ffLicense = Get-ChildItem -Path $ffExtract -Filter "LICENSE*" -Recurse | Select-Object -First 1
    if ($ffLicense) {
        Copy-Item -Path $ffLicense.FullName -Destination (Join-Path $OutputDir "FFMPEG_LICENSE.txt") -Force
    }
    Write-Host "配置完了: $OutputDir\ffmpeg.exe" -ForegroundColor Green

    # Release ビルド出力先が既にあればそこにもコピー
    $candidateTargets = @(
        (Join-Path $PSScriptRoot "..\src\VrcWindowRtsp\bin\x64\Release\net8.0-windows10.0.19041.0\tools"),
        (Join-Path $PSScriptRoot "..\src\VrcWindowRtsp\bin\Release\net8.0-windows10.0.19041.0\tools")
    )
    foreach ($releaseTools in $candidateTargets) {
        if (Test-Path (Split-Path $releaseTools -Parent)) {
            New-Item -ItemType Directory -Force -Path $releaseTools | Out-Null
            Copy-Item -Path (Join-Path $OutputDir "*") -Destination $releaseTools -Force
            Write-Host "Release 出力先にもコピーしました: $releaseTools" -ForegroundColor Green
        }
    }

    Write-Host "`nすべての外部ツール配置が完了しました。" -ForegroundColor Green
    Write-Host "注意: FFmpeg の essentials ビルドは libx264 を含む GPL ビルドです。再配布時は THIRD_PARTY_NOTICES.md を確認してください。" -ForegroundColor Yellow
}
finally {
    if (Test-Path $tempDir) {
        Remove-Item -Path $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
