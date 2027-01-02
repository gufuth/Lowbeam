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
        "python\_ort_cuda.py", "python\_speech_prep.py", "python\_video_pipe.py", "python\darkir_fast.py", "python\propainter_erase.py",
        "python\siglip2_scene_search.py", "python\resemble_voice.py", "python\lavasr_rescue.py", "python\vad_silence.py", "python\rife_v426.py",
        "python\spandrel_upscale.py", "python\seedvr2_rescue.py", "python\pulse_upscale.py",
        "python\parakeet_asr.py", "python\whisper_bilingual.py", "python\gemini_transcribe.py", "python\qwen3_asr.py",
        "python\mossformer_rescue.py", "python\pmrf_faces.py", "python\fastdvdnet_denoise.py", "python\raw_decode.py",
        "python\restormer.py", "python\ddcolor.py", "python\sam2_track.py", "python\sam_audio_erase.py",
        "python\_codeformer_arch.py", "python\codeformer_video.py", "python\sam2_fx.py", "python\matanyone_cutout.py",
        "python\depth_bokeh.py", "python\voice_dub_swap.py", "python\photo_prompt_edit.py",
        "python\audio_separate.py", "python\birefnet_cutout.py", "python\lama_inpaint.py", "python\ced_tagger.py", "python\kandinsky_sr.py",
        "python\ocr_frame.py", "python\diarize_speakers.py", "python\transnetv2_shots.py", "python\vmaf_shrink.py",
        "python\stem_fission_run.py", "python\photo_geometry.py", "python\photo_dedupe.py",
        "Shaders\lb_whitebalance.glsl", "Shaders\lb_crisp_live.glsl", "Shaders\KrigBilateral.glsl", "Shaders\SSimSuperRes.glsl",
        "tools\alass\alass-cli.exe"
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

    $regProc = Start-Process -FilePath $DeployedExe -ArgumentList "--register-shell" -Wait -PassThru
    if ($regProc.ExitCode -ne 0) {
        throw "Lowbeam.App.exe --register-shell failed with exit code $($regProc.ExitCode)"
    }
    Write-Host "Registered Windows Explorer Open With & multi-select context menu -> $DeployedExe"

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
