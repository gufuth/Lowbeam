[CmdletBinding()]
param(
    [string]$FfmpegPath = 'C:\ffmpeg\bin\ffmpeg.exe',
    [string]$OutputPath = (Join-Path $PSScriptRoot '..\artifacts\shot-boundaries-8s.mp4')
)

$ErrorActionPreference = 'Stop'
$resolvedOutput = [System.IO.Path]::GetFullPath($OutputPath)
$outputDirectory = [System.IO.Path]::GetDirectoryName($resolvedOutput)
[System.IO.Directory]::CreateDirectory($outputDirectory) | Out-Null

& $FfmpegPath -nostdin -hide_banner -loglevel error `
    -f lavfi -i 'color=c=0x151719:s=640x360:r=24:d=2' `
    -f lavfi -i 'color=c=0xC9976B:s=640x360:r=24:d=2' `
    -f lavfi -i 'color=c=0x738997:s=640x360:r=24:d=2' `
    -f lavfi -i 'color=c=0xE8E2D8:s=640x360:r=24:d=2' `
    -filter_complex '[0:v][1:v][2:v][3:v]concat=n=4:v=1:a=0,format=yuv420p[v]' `
    -map '[v]' -c:v libx264 -preset veryfast -crf 18 -movflags +faststart -y $resolvedOutput
if ($LASTEXITCODE -ne 0) {
    throw "FFmpeg failed with exit code $LASTEXITCODE."
}

Get-Item -LiteralPath $resolvedOutput
