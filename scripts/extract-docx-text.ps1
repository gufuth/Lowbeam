param(
    [Parameter(Mandatory = $true)]
    [string[]] $Path,

    [Parameter(Mandatory = $true)]
    [string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$wordNamespace = 'http://schemas.openxmlformats.org/wordprocessingml/2006/main'
New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null

foreach ($sourcePath in $Path) {
    $resolvedPath = (Resolve-Path -LiteralPath $sourcePath).Path
    $archive = [System.IO.Compression.ZipFile]::OpenRead($resolvedPath)
    try {
        $documentEntry = $archive.GetEntry('word/document.xml')
        if ($null -eq $documentEntry) {
            throw "Missing word/document.xml in $resolvedPath"
        }

        $styleNames = @{}
        $stylesEntry = $archive.GetEntry('word/styles.xml')
        if ($null -ne $stylesEntry) {
            $stylesReader = [System.IO.StreamReader]::new($stylesEntry.Open())
            try {
                [xml] $stylesXml = $stylesReader.ReadToEnd()
            }
            finally {
                $stylesReader.Dispose()
            }

            $styleManager = [System.Xml.XmlNamespaceManager]::new($stylesXml.NameTable)
            $styleManager.AddNamespace('w', $wordNamespace)
            foreach ($style in $stylesXml.SelectNodes('//w:style', $styleManager)) {
                $styleId = $style.GetAttribute('styleId', $wordNamespace)
                $nameNode = $style.SelectSingleNode('w:name', $styleManager)
                if ($styleId -and $null -ne $nameNode) {
                    $styleNames[$styleId] = $nameNode.GetAttribute('val', $wordNamespace)
                }
            }
        }

        $documentReader = [System.IO.StreamReader]::new($documentEntry.Open())
        try {
            [xml] $documentXml = $documentReader.ReadToEnd()
        }
        finally {
            $documentReader.Dispose()
        }

        $documentManager = [System.Xml.XmlNamespaceManager]::new($documentXml.NameTable)
        $documentManager.AddNamespace('w', $wordNamespace)
        $lines = [System.Collections.Generic.List[string]]::new()

        foreach ($paragraph in $documentXml.SelectNodes('//w:body/w:p', $documentManager)) {
            $textParts = $paragraph.SelectNodes('.//w:t', $documentManager) | ForEach-Object { $_.'#text' }
            $paragraphText = ($textParts -join '').Trim()
            if (-not $paragraphText) {
                continue
            }

            $styleNode = $paragraph.SelectSingleNode('w:pPr/w:pStyle', $documentManager)
            $styleId = if ($null -ne $styleNode) { $styleNode.GetAttribute('val', $wordNamespace) } else { '' }
            $styleName = if ($styleNames.ContainsKey($styleId)) { $styleNames[$styleId] } else { $styleId }

            if ($styleName -match '^Heading\s*([1-6])$') {
                $level = [int] $Matches[1]
                $lines.Add(('#' * $level) + ' ' + $paragraphText)
            }
            elseif ($styleName -eq 'Title') {
                $lines.Add('# ' + $paragraphText)
            }
            else {
                $lines.Add($paragraphText)
            }

            $lines.Add('')
        }

        $outputName = [System.IO.Path]::GetFileNameWithoutExtension($resolvedPath) + '.md'
        $outputPath = Join-Path $OutputDirectory $outputName
        [System.IO.File]::WriteAllLines($outputPath, $lines, [System.Text.UTF8Encoding]::new($false))
        [pscustomobject]@{
            Source = $resolvedPath
            Output = $outputPath
            Paragraphs = [int] ($lines.Count / 2)
        }
    }
    finally {
        $archive.Dispose()
    }
}
