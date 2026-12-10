$ErrorActionPreference = "Stop"

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$TargetDir = Join-Path $env:LOCALAPPDATA "Programs\Lowbeam"
$BackupDir = Join-Path $env:LOCALAPPDATA "Programs\Lowbeam_v1_backup"
$StageDir = Join-Path $env:TEMP ("lowbeam_stage_" + [guid]::NewGuid().ToString("N"))

Write-Host "RepoRoot:  $RepoRoot"
Write-Host "TargetDir: $TargetDir"

foreach ($procName in @("Lowbeam.App", "PotPlayerStudio.App")) {
    Get-Process -Name $procName -ErrorAction SilentlyContinue | ForEach-Object {
        Write-Host "Stopping running $procName ($($_.Id))..."
        $_ | Stop-Process -Force
    }
}

if ((Test-Path $TargetDir) -and -not (Test-Path $BackupDir)) {
    Write-Host "Backing up v1 install to $BackupDir ..."
    Copy-Item -Path $TargetDir -Destination $BackupDir -Recurse -Force
}

New-Item -ItemType Directory -Path $StageDir -Force | Out-Null
try {
    Write-Host "Publishing Release build..."
    & dotnet publish (Join-Path $RepoRoot "src\Lowbeam.App\Lowbeam.App.csproj") -c Release -o $StageDir
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE"
    }

    $StagePython = Join-Path $StageDir "python"
    New-Item -ItemType Directory -Path $StagePython -Force | Out-Null
    Copy-Item -Path (Join-Path $RepoRoot "python\*.py") -Destination $StagePython -Force
    Set-Content -Path (Join-Path $StageDir "lowbeam-repo-root.txt") -Value $RepoRoot -Encoding UTF8

    foreach ($req in @(
        "Lowbeam.App.exe", "libmpv-2.dll", "onnxruntime.dll",
        "python\_ort_cuda.py", "python\darkir_fast.py", "python\propainter_erase.py",
        "python\siglip2_scene_search.py", "python\resemble_voice.py", "python\rife_v426.py",
        "python\spandrel_upscale.py", "python\pulse_upscale.py",
        "python\parakeet_asr.py", "python\whisper_bilingual.py", "python\mossformer_rescue.py", "python\pmrf_faces.py",
        "python\ocr_frame.py", "python\diarize_speakers.py"
    )) {
        if (-not (Test-Path (Join-Path $StageDir $req))) {
            throw "Missing staged artifact: $req"
        }
    }
    if (Test-Path (Join-Path $StageDir "Shaders\lb_anime4k_lite.glsl")) {
        throw "Anime shader must not be staged in release cutover"
    }

    if (Test-Path $TargetDir) {
        Remove-Item -Path $TargetDir -Recurse -Force
    }
    New-Item -ItemType Directory -Path $TargetDir -Force | Out-Null
    Copy-Item -Path (Join-Path $StageDir "*") -Destination $TargetDir -Recurse -Force
    Write-Host "Deployed Lowbeam v2 cleanly to $TargetDir"

    $DeployedExe = Join-Path $TargetDir "Lowbeam.App.exe"
    $StartMenuLnk = Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs\Lowbeam.lnk"
    $DesktopLnk = Join-Path ([Environment]::GetFolderPath("Desktop")) "Lowbeam.lnk"
    $ws = New-Object -ComObject WScript.Shell
    foreach ($lnkPath in @($StartMenuLnk, $DesktopLnk)) {
        $sc = $ws.CreateShortcut($lnkPath)
        $sc.TargetPath = $DeployedExe
        $sc.WorkingDirectory = $TargetDir
        $sc.IconLocation = "$DeployedExe,0"
        $sc.Description = "Lowbeam - Local Media Station"
        $sc.Save()
        Write-Host "Created shortcut: $lnkPath"
    }

    $RegBase = "HKCU:\Software\Classes\Applications\Lowbeam.App.exe"
    New-Item -Path "$RegBase\shell\open\command" -Force | Out-Null
    Set-ItemProperty -Path "$RegBase\shell\open\command" -Name "(default)" -Value "`"$DeployedExe`" `"%1`""
    Set-ItemProperty -Path $RegBase -Name "FriendlyAppName" -Value "Lowbeam" -ErrorAction SilentlyContinue
    Write-Host "Verified HKCU Open With registration -> $DeployedExe"
    $regProc = Start-Process -FilePath $DeployedExe -ArgumentList "--register-shell" -Wait -PassThru
    if ($regProc.ExitCode -ne 0) {
        throw "Lowbeam.App.exe --register-shell failed with exit code $($regProc.ExitCode)"
    }
    Write-Host "Registered Windows Explorer multi-select context menu (Open with Lowbeam)"

    try {
        Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class LowbeamShellRefresh {
    [DllImport("shell32.dll")]
    public static extern void SHChangeNotify(uint wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);
}
"@ -ErrorAction SilentlyContinue
        [LowbeamShellRefresh]::SHChangeNotify(0x08000000, 0x0000, [IntPtr]::Zero, [IntPtr]::Zero)
        Write-Host "Refreshed Windows Explorer icon cache"
    } catch {}
}
finally {
    if (Test-Path $StageDir) {
        Remove-Item -Path $StageDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
