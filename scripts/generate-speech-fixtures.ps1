param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '..\artifacts\speech-fixtures'),
    [string]$FfmpegPath = 'C:\ffmpeg\bin\ffmpeg.exe',
    [string]$FfprobePath = 'C:\ffmpeg\bin\ffprobe.exe'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$outputRoot = [System.IO.Path]::GetFullPath($OutputDirectory)
if (-not (Test-Path -LiteralPath $FfmpegPath -PathType Leaf)) {
    throw "FFmpeg was not found at $FfmpegPath"
}
if (-not (Test-Path -LiteralPath $FfprobePath -PathType Leaf)) {
    throw "FFprobe was not found at $FfprobePath"
}

New-Item -ItemType Directory -Path $outputRoot -Force | Out-Null
$rawRoot = Join-Path $outputRoot 'source-voices'
New-Item -ItemType Directory -Path $rawRoot -Force | Out-Null

Add-Type -AssemblyName System.Speech

$phrases = [ordered]@{
    English = [ordered]@{
        Voice = 'Microsoft Zira Desktop'
        Text = 'The lantern beside the window is still glowing.'
    }
    Spanish = [ordered]@{
        Voice = 'Microsoft Helena Desktop'
        Text = 'La lámpara junto a la ventana todavía está encendida.'
    }
    French = [ordered]@{
        Voice = 'Microsoft Hortense Desktop'
        Text = 'La lampe près de la fenêtre est encore allumée.'
    }
}

function Write-SpeechWave {
    param(
        [Parameter(Mandatory)] [string]$Voice,
        [Parameter(Mandatory)] [string]$Text,
        [Parameter(Mandatory)] [string]$Path
    )

    $synthesizer = New-Object System.Speech.Synthesis.SpeechSynthesizer
    try {
        $synthesizer.SelectVoice($Voice)
        $synthesizer.Rate = -1
        $synthesizer.Volume = 100
        $synthesizer.SetOutputToWaveFile($Path)
        $synthesizer.Speak($Text)
    }
    finally {
        $synthesizer.Dispose()
    }
}

function Invoke-Ffmpeg {
    param([Parameter(Mandatory)] [string[]]$Arguments)

    & $FfmpegPath -hide_banner -loglevel error -y @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "FFmpeg failed with exit code $LASTEXITCODE."
    }
}

function Get-DurationSeconds {
    param([Parameter(Mandatory)] [string]$Path)

    $value = & $FfprobePath -v error -show_entries format=duration -of default=noprint_wrappers=1:nokey=1 $Path
    if ($LASTEXITCODE -ne 0) {
        throw "FFprobe failed for $Path"
    }
    return [Math]::Round([double]::Parse($value, [Globalization.CultureInfo]::InvariantCulture), 3)
}

$sourcePaths = @{}
foreach ($entry in $phrases.GetEnumerator()) {
    $path = Join-Path $rawRoot ($entry.Key.ToLowerInvariant() + '.wav')
    Write-SpeechWave -Voice $entry.Value.Voice -Text $entry.Value.Text -Path $path
    $sourcePaths[$entry.Key] = $path
}

$fixtures = [System.Collections.Generic.List[object]]::new()

function Add-Fixture {
    param(
        [Parameter(Mandatory)] [string]$Id,
        [Parameter(Mandatory)] [string]$Category,
        [Parameter(Mandatory)] [string]$Language,
        [Parameter(Mandatory)] [string]$FileName,
        [Parameter(Mandatory)] [AllowEmptyString()] [string]$ExpectedText,
        [double]$RangeStartSeconds = 0.5,
        [double]$RangeEndInsetSeconds = 0.5,
        [bool]$ExpectSpeech = $true,
        [string]$Notes = ''
    )

    $path = Join-Path $outputRoot $FileName
    $duration = Get-DurationSeconds -Path $path
    $fixtures.Add([ordered]@{
        id = $Id
        category = $Category
        language = $Language
        path = $path
        durationSeconds = $duration
        rangeStartSeconds = $RangeStartSeconds
        rangeEndSeconds = [Math]::Max($RangeStartSeconds + 0.5, $duration - $RangeEndInsetSeconds)
        expectSpeech = $ExpectSpeech
        expectedText = $ExpectedText
        notes = $Notes
    })
}

$english = $sourcePaths.English
$spanish = $sourcePaths.Spanish
$french = $sourcePaths.French

Invoke-Ffmpeg -Arguments @('-i', $english, '-af', 'aresample=16000,adelay=1200,apad=pad_dur=1.2,volume=0.035', '-ac', '1', '-ar', '16000', (Join-Path $outputRoot 'quiet-clean-en.wav'))
Add-Fixture -Id 'quiet-clean-en' -Category 'quiet-clean' -Language 'English' -FileName 'quiet-clean-en.wav' -ExpectedText $phrases.English.Text -RangeStartSeconds 0.8 -RangeEndInsetSeconds 0.8 -Notes 'Synthetic clean speech attenuated to 3.5 percent amplitude.'

Invoke-Ffmpeg -Arguments @('-i', $english, '-af', 'aresample=16000,lowpass=f=950,highpass=f=120,volume=0.20,adelay=1200,apad=pad_dur=1.2', '-ac', '1', '-ar', '16000', (Join-Path $outputRoot 'muffled-en.wav'))
Add-Fixture -Id 'muffled-en' -Category 'muffled' -Language 'English' -FileName 'muffled-en.wav' -ExpectedText $phrases.English.Text -RangeStartSeconds 0.8 -RangeEndInsetSeconds 0.8 -Notes 'Synthetic band-limited speech; no source audio is replaced.'

Invoke-Ffmpeg -Arguments @('-i', $english, '-f', 'lavfi', '-i', 'anoisesrc=color=pink:amplitude=0.10:sample_rate=16000', '-filter_complex', '[0:a]aresample=16000,adelay=1000,apad=whole_dur=8000,volume=0.34[s];[1:a]atrim=0:8[n];[s][n]amix=inputs=2:duration=longest:normalize=0[out]', '-map', '[out]', '-t', '8', '-ac', '1', '-ar', '16000', (Join-Path $outputRoot 'speech-under-noise-en.wav'))
Add-Fixture -Id 'speech-under-noise-en' -Category 'speech-under-noise' -Language 'English' -FileName 'speech-under-noise-en.wav' -ExpectedText $phrases.English.Text -RangeStartSeconds 0.6 -RangeEndInsetSeconds 2.0 -Notes 'Synthetic English speech mixed with bounded pink background noise.'

foreach ($language in @('English', 'Spanish', 'French')) {
    $source = $sourcePaths[$language]
    $fileName = 'language-' + $language.ToLowerInvariant() + '.wav'
    Invoke-Ffmpeg -Arguments @('-i', $source, '-af', 'aresample=16000,adelay=800,apad=pad_dur=0.8,volume=0.75', '-ac', '1', '-ar', '16000', (Join-Path $outputRoot $fileName))
    Add-Fixture -Id ('language-' + $language.ToLowerInvariant()) -Category 'language' -Language $language -FileName $fileName -ExpectedText $phrases[$language].Text -RangeStartSeconds 0.4 -RangeEndInsetSeconds 0.4
}

Invoke-Ffmpeg -Arguments @('-i', $english, '-i', $spanish, '-i', $french, '-filter_complex', '[0:a]aresample=16000,apad=pad_dur=0.45[e];[1:a]aresample=16000,apad=pad_dur=0.45[s];[2:a]aresample=16000[f];[e][s][f]concat=n=3:v=0:a=1,adelay=600,apad=pad_dur=0.6,volume=0.75[out]', '-map', '[out]', '-ac', '1', '-ar', '16000', (Join-Path $outputRoot 'language-change-auto.wav'))
Add-Fixture -Id 'language-change-auto' -Category 'language-change' -Language 'Auto' -FileName 'language-change-auto.wav' -ExpectedText ($phrases.English.Text + ' ' + $phrases.Spanish.Text + ' ' + $phrases.French.Text) -RangeStartSeconds 0.2 -RangeEndInsetSeconds 0.2 -Notes 'Three locally generated voices change English to Spanish to French in one recording.'

Invoke-Ffmpeg -Arguments @('-f', 'lavfi', '-i', 'anullsrc=r=16000:cl=mono', '-t', '8', '-ac', '1', '-ar', '16000', (Join-Path $outputRoot 'silence.wav'))
Add-Fixture -Id 'silence' -Category 'negative-control' -Language 'Auto' -FileName 'silence.wav' -ExpectedText '' -RangeStartSeconds 0.5 -RangeEndInsetSeconds 0.5 -ExpectSpeech $false -Notes 'Digital silence negative control; any generated words count as invented speech.'

Invoke-Ffmpeg -Arguments @('-f', 'lavfi', '-i', 'anoisesrc=color=pink:amplitude=0.08:sample_rate=16000', '-t', '8', '-ac', '1', '-ar', '16000', (Join-Path $outputRoot 'noise-only.wav'))
Add-Fixture -Id 'noise-only' -Category 'negative-control' -Language 'Auto' -FileName 'noise-only.wav' -ExpectedText '' -RangeStartSeconds 0.5 -RangeEndInsetSeconds 0.5 -ExpectSpeech $false -Notes 'Pink-noise negative control; any generated words count as invented speech.'

$manifest = [ordered]@{
    schemaVersion = 1
    generatedAtUtc = [DateTimeOffset]::UtcNow.ToString('O')
    authorization = 'Synthetic fixtures generated locally by the Lowbeam project; no private recording or external media is used.'
    limitations = 'Synthetic voices do not replace testing with varied real speakers, rooms, microphones, accents, or natural code-switching.'
    fixtures = $fixtures
}
$manifestPath = Join-Path $outputRoot 'manifest.json'
$manifest | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $manifestPath -Encoding utf8

Write-Output "Generated $($fixtures.Count) authorized speech fixtures."
Write-Output $manifestPath
