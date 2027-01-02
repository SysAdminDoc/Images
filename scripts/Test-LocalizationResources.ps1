param(
    [string]$ResourcesRoot = (Join-Path $PSScriptRoot '..\src\Images\Localization'),
    [string]$SourceRoot = (Join-Path $PSScriptRoot '..\src\Images'),
    [string]$PseudoCulture = 'qps-ploc',
    [switch]$GeneratePseudoLocale,
    [switch]$SkipPseudoLocale
)

$ErrorActionPreference = 'Stop'

function ConvertTo-PseudoText {
    param([AllowEmptyString()][string]$Value)

    if ([string]::IsNullOrEmpty($Value)) { return $Value }

    $placeholderPattern = '\{[0-9]+(?:[^{}]*)\}'
    $matches = [regex]::Matches($Value, $placeholderPattern)
    $builder = [System.Text.StringBuilder]::new()
    $lastIndex = 0

    foreach ($match in $matches) {
        if ($match.Index -gt $lastIndex) {
            $segment = $Value.Substring($lastIndex, $match.Index - $lastIndex)
            [void]$builder.Append($segment)
        }

        [void]$builder.Append($match.Value)
        $lastIndex = $match.Index + $match.Length
    }

    if ($lastIndex -lt $Value.Length) {
        $segment = $Value.Substring($lastIndex)
        [void]$builder.Append($segment)
    }

    $pseudo = $builder.ToString()
    if ($Value -notmatch '[A-Za-z0-9]') { return $pseudo }

    $padLength = [Math]::Min(12, [Math]::Max(2, [int][Math]::Ceiling($Value.Length * 0.25)))
    $padding = '!' * $padLength
    return "[$padding $pseudo $padding]"
}

function Get-FormatPlaceholders {
    param([AllowEmptyString()][string]$Value)

    [regex]::Matches($Value, '\{[0-9]+(?:[^{}]*)\}') |
        ForEach-Object { $_.Value }
}

function Write-PseudoLocale {
    param(
        [Parameter(Mandatory)][string]$BasePath,
        [Parameter(Mandatory)][string]$OutputPath
    )

    [xml]$document = Get-Content -LiteralPath $BasePath
    foreach ($data in $document.root.data) {
        if (-not $data.name -or $null -eq $data.value) { continue }
        $data.value = ConvertTo-PseudoText ([string]$data.value)
    }

    $settings = [System.Xml.XmlWriterSettings]::new()
    $settings.Encoding = [System.Text.UTF8Encoding]::new($false)
    $settings.Indent = $true
    $settings.NewLineChars = "`n"
    $settings.NewLineHandling = [System.Xml.NewLineHandling]::Replace

    $writer = [System.Xml.XmlWriter]::Create($OutputPath, $settings)
    try {
        $document.Save($writer)
    } finally {
        $writer.Dispose()
    }
}

function Test-PseudoLocale {
    param(
        [Parameter(Mandatory)][string]$BasePath,
        [Parameter(Mandatory)][string]$PseudoPath
    )

    [xml]$baseDocument = Get-Content -LiteralPath $BasePath
    [xml]$pseudoDocument = Get-Content -LiteralPath $PseudoPath
    $pseudoByKey = @{}
    foreach ($data in $pseudoDocument.root.data) {
        if ($data.name) { $pseudoByKey[$data.name] = [string]$data.value }
    }

    $failures = New-Object System.Collections.Generic.List[string]
    foreach ($data in $baseDocument.root.data) {
        if (-not $data.name) { continue }

        $key = [string]$data.name
        $baseValue = [string]$data.value
        $pseudoValue = [string]$pseudoByKey[$key]

        $basePlaceholders = @(Get-FormatPlaceholders $baseValue)
        $pseudoPlaceholders = @(Get-FormatPlaceholders $pseudoValue)
        if (($basePlaceholders -join '|') -ne ($pseudoPlaceholders -join '|')) {
            $failures.Add("$key changed format placeholders.")
        }

        if ($baseValue -match '[A-Za-z]' -and $pseudoValue -eq $baseValue) {
            $failures.Add("$key was not pseudo-localized.")
        }

        if ($baseValue -match '[A-Za-z]' -and $pseudoValue.Length -lt $baseValue.Length) {
            $failures.Add("$key pseudo value is shorter than the base value.")
        }
    }

    if ($failures.Count -gt 0) {
        throw "Pseudo-locale validation failed: $($failures -join '; ')"
    }
}

function Get-ResxKeys {
    param([Parameter(Mandatory)][string]$Path)

    [xml]$document = Get-Content -LiteralPath $Path
    $document.root.data |
        Where-Object { $_.name } |
        ForEach-Object { $_.name } |
        Sort-Object -Unique
}

# V140-326: the plural forms a language's whole numbers use, from Windows' ICU, as resource
# suffixes (One, Few, Many...). Null when ICU isn't there or doesn't know the language.
function Get-PluralForms {
    param([Parameter(Mandatory)][string]$Culture)

    if (-not ('ImagesGate.Icu' -as [type])) {
        try {
            Add-Type -Namespace ImagesGate -Name Icu -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("icu.dll", CallingConvention = System.Runtime.InteropServices.CallingConvention.Cdecl, CharSet = System.Runtime.InteropServices.CharSet.Ansi)]
public static extern System.IntPtr uplrules_open(string locale, ref int status);
[System.Runtime.InteropServices.DllImport("icu.dll", CallingConvention = System.Runtime.InteropServices.CallingConvention.Cdecl, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
public static extern int uplrules_select(System.IntPtr rules, double number, [System.Runtime.InteropServices.Out] char[] keyword, int capacity, ref int status);
[System.Runtime.InteropServices.DllImport("icu.dll", CallingConvention = System.Runtime.InteropServices.CallingConvention.Cdecl)]
public static extern void uplrules_close(System.IntPtr rules);
'@
        }
        catch {
            return $null
        }
    }

    $status = 0
    try {
        $rules = [ImagesGate.Icu]::uplrules_open($Culture.Replace('-', '_'), [ref]$status)
    }
    catch {
        return $null
    }
    # -127 is ICU falling back to its root rules, which only know "other".
    if ($status -gt 0 -or $status -eq -127 -or $rules -eq [IntPtr]::Zero) {
        return $null
    }

    $forms = [System.Collections.Generic.HashSet[string]]::new()
    $buffer = [char[]]::new(32)
    try {
        for ($number = 0; $number -le 1000; $number++) {
            $status = 0
            $length = [ImagesGate.Icu]::uplrules_select($rules, [double]$number, $buffer, $buffer.Length, [ref]$status)
            if ($status -le 0 -and $length -gt 0) {
                $keyword = -join $buffer[0..($length - 1)]
                [void]$forms.Add($keyword.Substring(0, 1).ToUpperInvariant() + $keyword.Substring(1))
            }
        }
    }
    finally {
        [ImagesGate.Icu]::uplrules_close($rules)
    }

    return $forms
}

function Get-StringsCsProperties {
    param([Parameter(Mandatory)][string]$Path)

    if (-not (Test-Path -LiteralPath $Path)) { return @() }
    $content = Get-Content -LiteralPath $Path -Raw
    $matches = [regex]::Matches($content, 'public\s+static\s+string\s+(\w+)\s*=>\s*Get\(nameof\(')
    $matches | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique
}

# --- Check base resx exists ---
$basePath = Join-Path $ResourcesRoot 'Strings.resx'
if (-not (Test-Path -LiteralPath $basePath)) {
    throw "Base localization resource missing: $basePath"
}

$baseKeys = @(Get-ResxKeys -Path $basePath)
if ($baseKeys.Count -eq 0) {
    throw "Base localization resource has no keys: $basePath"
}

$pseudoPath = Join-Path $ResourcesRoot "Strings.$PseudoCulture.resx"
if ($GeneratePseudoLocale) {
    Write-PseudoLocale -BasePath $basePath -OutputPath $pseudoPath
    Write-Host "Generated pseudo-locale resource: $pseudoPath"
}

if (-not $SkipPseudoLocale) {
    if (-not (Test-Path -LiteralPath $pseudoPath)) {
        throw "Pseudo-locale resource missing: $pseudoPath. Run this script with -GeneratePseudoLocale."
    }

    Test-PseudoLocale -BasePath $basePath -PseudoPath $pseudoPath
}

# --- Check locale file parity ---
$localeFiles = @(Get-ChildItem -LiteralPath $ResourcesRoot -Filter 'Strings.*.resx' -File |
    Where-Object { $_.Name -ne 'Strings.resx' })

$failed = $false

# The plural families: a base name with _One and _Other forms. A translation may add the forms its
# language needs (_Zero, _Two, _Few, _Many) and must have every one of them (V140-326).
$pluralFamilies = @($baseKeys | Where-Object { $_ -like '*_Other' } | ForEach-Object { $_.Substring(0, $_.Length - 6) } |
    Where-Object { "$($_)_One" -in $baseKeys })

foreach ($localeFile in $localeFiles) {
    $localeKeys = @(Get-ResxKeys -Path $localeFile.FullName)
    $missing = @($baseKeys | Where-Object { $_ -notin $localeKeys })
    $extra = @($localeKeys | Where-Object {
            $_ -notin $baseKeys -and
            -not ($_ -match '^(.+)_(Zero|Two|Few|Many)$' -and $Matches[1] -in $pluralFamilies)
        })

    $culture = $localeFile.Name.Substring('Strings.'.Length, $localeFile.Name.Length - 'Strings.'.Length - '.resx'.Length)
    if (-not $culture.StartsWith('qps-', [StringComparison]::OrdinalIgnoreCase) -and $pluralFamilies.Count -gt 0) {
        $forms = Get-PluralForms -Culture $culture
        if ($null -eq $forms) {
            Write-Host "Note: Windows' ICU couldn't say which plural forms $culture uses, so $($localeFile.Name) wasn't checked for them."
        }
        else {
            $needed = @($forms | Where-Object { $_ -in 'Zero', 'Two', 'Few', 'Many' } | Sort-Object)
            $missingForms = @(foreach ($family in $pluralFamilies) {
                    foreach ($form in $needed) {
                        if ("$($family)_$form" -notin $localeKeys) { "$($family)_$form" }
                    }
                })
            if ($missingForms.Count -gt 0) {
                Write-Error "$($localeFile.Name) is missing plural forms $culture needs ($($needed -join ', ')): $($missingForms -join ', ')" -ErrorAction Continue
                $failed = $true
            }
        }
    }

    if ($missing.Count -gt 0) {
        Write-Error "$($localeFile.Name) is missing keys: $($missing -join ', ')"
        $failed = $true
    }
    if ($extra.Count -gt 0) {
        Write-Error "$($localeFile.Name) has unknown keys: $($extra -join ', ')"
        $failed = $true
    }
}

# --- Check Strings.cs has properties for all resx keys ---
$stringsCs = Join-Path $ResourcesRoot 'Strings.cs'
if (Test-Path -LiteralPath $stringsCs) {
    $csProperties = @(Get-StringsCsProperties -Path $stringsCs)
    $orphanedProperties = @($csProperties | Where-Object { $_ -notin $baseKeys })

    if ($orphanedProperties.Count -gt 0) {
        Write-Error "Strings.cs has properties with no matching resx key: $($orphanedProperties -join ', ')"
        $failed = $true
    }

    $resxOnlyCount = ($baseKeys | Where-Object { $_ -notin $csProperties }).Count
    if ($resxOnlyCount -gt 0) {
        Write-Host "Note: $resxOnlyCount resx keys have no Strings.cs property (used via XAML {Loc}, a quoted key or Strings.FormatPlural)."
    }
}

# --- Literal user-facing text: every XAML file, toast and message box calls, plural suffixes ---
function Get-SourceFiles {
    param([Parameter(Mandatory)][string]$Filter)

    @(Get-ChildItem -LiteralPath $SourceRoot -Filter $Filter -Recurse -File |
        Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' -and $_.Name -notmatch '\.g\.' })
}

function Get-LineNumber {
    param([string]$Content, [int]$Index)

    ([regex]::Matches($Content.Substring(0, $Index), "`n")).Count + 1
}

# Text that reads the same in every language. Each entry says why it is not translated.
$xamlLiteralAllowList = @{
    'A' = 'compare slot letter, the same mark as the A/B compare overlay'
    'B' = 'compare slot letter, the same mark as the A/B compare overlay'
    'Enter' = 'key cap name, printed unlocalized like CommandShortcutService.ToDisplayText'
    'Esc' = 'key cap name, printed unlocalized like CommandShortcutService.ToDisplayText'
    'F11' = 'key cap name, printed unlocalized like CommandShortcutService.ToDisplayText'
    'O / X' = 'key cap names, printed unlocalized like CommandShortcutService.ToDisplayText'
    'Space / Bksp' = 'key cap names, printed unlocalized like CommandShortcutService.ToDisplayText'
    'Hex' = 'colour notation'
    'RGB' = 'colour model abbreviation'
    'HSV / Alpha' = 'colour model abbreviation and channel name'
    '{date}_{counter}' = 'default rename pattern; its tokens are pattern syntax the user types as they are'
}
$codeLiteralAllowList = @{
    'Images' = 'product name, the message box caption'
    'G4' = 'numeric format specifier'
}

function Test-IgnoredXamlLiteral {
    param([AllowEmptyString()][string]$Value)

    if ([string]::IsNullOrWhiteSpace($Value)) { return $true }
    $decoded = [System.Net.WebUtility]::HtmlDecode($Value)
    if ($decoded -notmatch '[A-Za-z]') { return $true }
    if ($xamlLiteralAllowList.ContainsKey($decoded)) { return $true }
    if ($decoded -match '^(Auto|Segoe|Consolas|Courier)') { return $true }
    if ($decoded -match '^pack://' -or $decoded -match '^[A-Z]:\\') { return $true }
    return $false
}

$baseKeySet = [System.Collections.Generic.HashSet[string]]::new([string[]]$baseKeys, [System.StringComparer]::Ordinal)

function Test-ResourceKeyLiteral {
    param([string]$Value)

    # A resource key, or the base name Strings.FormatPlural adds _One/_Other to.
    $baseKeySet.Contains($Value) -or $baseKeySet.Contains("$($Value)_One")
}

function Get-CallArguments {
    param([string]$Content, [int]$OpenIndex)

    $depth = 0
    $i = $OpenIndex
    while ($i -lt $Content.Length) {
        $c = $Content[$i]
        if ($c -eq '"') {
            $verbatim = $i -gt 0 -and ($Content[$i - 1] -eq '@' -or ($i -gt 1 -and $Content[$i - 1] -eq '$' -and $Content[$i - 2] -eq '@'))
            $i++
            while ($i -lt $Content.Length) {
                if ($verbatim -and $Content[$i] -eq '"' -and $i + 1 -lt $Content.Length -and $Content[$i + 1] -eq '"') { $i += 2; continue }
                if (-not $verbatim -and $Content[$i] -eq '\') { $i += 2; continue }
                if ($Content[$i] -eq '"') { break }
                $i++
            }
        } elseif ($c -eq '(') {
            $depth++
        } elseif ($c -eq ')') {
            $depth--
            if ($depth -eq 0) { return $Content.Substring($OpenIndex, $i - $OpenIndex + 1) }
        }
        $i++
    }
    return $Content.Substring($OpenIndex)
}

$missingXamlResourceMatches = New-Object System.Collections.Generic.List[string]
$xamlLiteralMatches = New-Object System.Collections.Generic.List[string]
$xamlAttributePattern = '(?<![\w.:])(Text|Content|Header|Title|ToolTip|AutomationProperties\.Name|AutomationProperties\.HelpText)\s*=\s*"([^"]*)"'
$xamlElementPattern = '<(TextBlock|Run|Label|Hyperlink|Span|Bold|Italic|Underline|Paragraph|ToolTip|Button|CheckBox|RadioButton|MenuItem|ComboBoxItem|ListBoxItem|GroupBox|Expander|TabItem)\b[^>]*(?<!/)>([^<]*[A-Za-z][^<]*)<'
foreach ($xamlFile in (Get-SourceFiles -Filter '*.xaml')) {
    $content = [System.IO.File]::ReadAllText($xamlFile.FullName)
    $locMatches = [regex]::Matches($content, '\{loc:Loc\s+(?:Key\s*=\s*)?([A-Za-z_][A-Za-z0-9_.]*)')
    foreach ($m in $locMatches) {
        $key = $m.Groups[1].Value
        if (-not $baseKeySet.Contains($key)) {
            $missingXamlResourceMatches.Add("$($xamlFile.Name): $key")
        }
    }

    foreach ($m in [regex]::Matches($content, $xamlAttributePattern)) {
        $value = $m.Groups[2].Value
        if ($value.StartsWith('{}')) { $value = $value.Substring(2) }
        elseif ($value.StartsWith('{')) { continue }
        if (-not (Test-IgnoredXamlLiteral $value)) {
            $xamlLiteralMatches.Add("$($xamlFile.Name):$(Get-LineNumber $content $m.Index) $($m.Groups[1].Value)=""$value""")
        }
    }

    foreach ($m in [regex]::Matches($content, $xamlElementPattern)) {
        $value = $m.Groups[2].Value.Trim()
        if (-not (Test-IgnoredXamlLiteral $value)) {
            $xamlLiteralMatches.Add("$($xamlFile.Name):$(Get-LineNumber $content $m.Index) <$($m.Groups[1].Value)>$value")
        }
    }
}

$codeLiteralMatches = New-Object System.Collections.Generic.List[string]
$codeSuffixMatches = New-Object System.Collections.Generic.List[string]
$pluralKeyMatches = New-Object System.Collections.Generic.List[string]
$callPattern = '(?<![\w.])(?:\w*[Tt]oast(?:WithUndo)?|MessageBox\.Show)\s*\('
$literalPattern = '(?:\$@|@\$|\$|@)?"(?:[^"\\\r\n]|\\.)*"'
$suffixPattern = '\?\s*(?:""|string\.Empty)\s*:\s*"s"|\?\s*"s"\s*:\s*(?:""|string\.Empty)'
$sourceRootLength = (Resolve-Path -LiteralPath $SourceRoot).Path.TrimEnd('\').Length + 1
foreach ($csFile in (Get-SourceFiles -Filter '*.cs')) {
    $content = [System.IO.File]::ReadAllText($csFile.FullName)
    $relative = $csFile.FullName.Substring($sourceRootLength)

    foreach ($call in [regex]::Matches($content, $callPattern)) {
        $arguments = Get-CallArguments -Content $content -OpenIndex ($call.Index + $call.Length - 1)
        foreach ($literal in [regex]::Matches($arguments, $literalPattern)) {
            $text = $literal.Value
            if ($text.StartsWith('$') -or $text.StartsWith('@$')) { $text = [regex]::Replace($text, '\{[^{}]*\}', '') }
            $text = $text.TrimStart('$', '@').Trim('"')
            if ($text -notmatch '[A-Za-z]' -or (Test-ResourceKeyLiteral $text) -or $codeLiteralAllowList.ContainsKey($text)) { continue }
            $codeLiteralMatches.Add("$($relative):$(Get-LineNumber $content $call.Index) $($literal.Value)")
        }
    }

    foreach ($m in [regex]::Matches($content, $suffixPattern)) {
        $codeSuffixMatches.Add("$($relative):$(Get-LineNumber $content $m.Index)")
    }

    foreach ($m in [regex]::Matches($content, 'FormatPlural\(\s*"([A-Za-z_][A-Za-z0-9_]*)"')) {
        $key = $m.Groups[1].Value
        if (-not $baseKeySet.Contains("$($key)_One") -or -not $baseKeySet.Contains("$($key)_Other")) {
            $pluralKeyMatches.Add("$($relative):$(Get-LineNumber $content $m.Index) $key")
        }
    }
}

# --- Services that keep their user-facing text in resources ---
# Messages, labels and exception text in these services come from Strings, so a string literal
# that reads as English prose is a regression. Logging calls stay English for support and are
# skipped. The services missing from the list keep English on purpose:
# - CliReport, PerformanceBudgetService and the *Cli.cs command-line modes, whose output scripts
#   read and users paste into bug reports (--system-info also fills About's Copy and the support
#   bundle), the same reason logging stays English;
# - CrashLog, Log and LaunchTiming, which write the support logs;
# - ImageEventSource, whose ETW event names and messages must be constant attribute values.
# SupportBundleService and the face, object and orientation detection services aren't moved yet.
$resourceTextServices = @(
    'AestheticScoringService.cs'
    'AiGenerationMetadataReader.cs'
    'AnimationWorkbenchService.cs'
    'ApngReader.cs'
    'AppStorage.cs'
    'ArchiveBookService.cs'
    'ArchiveBudgetPolicy.cs'
    'ArchiveReadPositionService.cs'
    'AssetSmartFilterService.cs'
    'AtomicFileReplace.cs'
    'BackgroundDecodePolicy.cs'
    'BackgroundJobsService.cs'
    'BatchProcessorService.cs'
    'BestOfExport.cs'
    'BioFormatsBridge.cs'
    'BoundedProcessRunner.cs'
    'BoundedTextFileReader.cs'
    'BoundedXmlReader.cs'
    'C2paManifestService.cs'
    'C2paToolRuntime.cs'
    'CatalogService.cs'
    'CatalogWatchService.cs'
    'ChildProcessJob.cs'
    'ClipboardImportService.cs'
    'ClipboardService.cs'
    'ClipEmbeddingProvider.cs'
    'ClipImagePreprocessor.cs'
    'ClipTokenizer.cs'
    'CodecCapabilityService.cs'
    'CodecMetadata.cs'
    'CodecRuntime.cs'
    'CommandShortcutService.cs'
    'CompleteFileMove.cs'
    'ContactSheetService.cs'
    'ContentKindClassifier.cs'
    'CropSelectionService.cs'
    'DecodeHostPool.cs'
    'DecodeHostServer.cs'
    'DirectoryNavigator.cs'
    'DisplayColorService.cs'
    'DuplicateCleanupService.cs'
    'DuplicateKeepRules.cs'
    'EmailShareService.cs'
    'ExifDirectoryEditor.cs'
    'ExplorerViewOrderService.cs'
    'ExportCapabilityWarningService.cs'
    'ExportEncoderRuntime.cs'
    'ExportEncoderService.cs'
    'ExportPreviewService.cs'
    'FaceClusterService.cs'
    'FaceCullingHintService.cs'
    'FaceMwgRegionService.cs'
    'FaceRecognitionService.cs'
    'FaceReviewService.cs'
    'FileDragOut.cs'
    'FileHealthScanService.cs'
    'FilterPluginService.cs'
    'FolderWalker.cs'
    'FormatSignatureDetector.cs'
    'GhostscriptRequiredException.cs'
    'GmicRuntime.cs'
    'GoogleTakeoutImportService.cs'
    'HdrDisplayCapabilityProbe.cs'
    'HuginRuntime.cs'
    'IccMatrixProfile.cs'
    'ImageAdjustmentService.cs'
    'ImageAnnotationService.cs'
    'ImageAutoEnhanceService.cs'
    'ImageColorAnalysisService.cs'
    'ImageExportService.cs'
    'ImageLoader.cs'
    'ImageSelectionService.cs'
    'ImportInboxService.cs'
    'JpegMetadataSegments.cs'
    'JpegTranRuntime.cs'
    'JpegTranTransformService.cs'
    'KeywordSetService.cs'
    'KritaDocument.cs'
    'LeftoverTidyService.cs'
    'ListenService.cs'
    'LiveRegionBehavior.cs'
    'LocalDataStoreRegistry.cs'
    'LocalExposureBrushService.cs'
    'LosslessJpegTransformPolicy.cs'
    'LosslessRepackService.cs'
    'MacroActionService.cs'
    'MagickSecurityPolicy.cs'
    'MediaBox.cs'
    'MetadataDate.cs'
    'MetadataEditService.cs'
    'MetadataFields.cs'
    'MetadataTemplateService.cs'
    'ModelManagerService.cs'
    'NativeRuntimeVersionService.cs'
    'NaturalEarthShapes.cs'
    'NetworkEgressService.cs'
    'NonDestructiveEditService.cs'
    'ObjectKeywordDraftService.cs'
    'OcioViewTransform.cs'
    'OcrService.cs'
    'OfflineSandbox.cs'
    'OiioToolRuntime.cs'
    'OnnxRuntimeService.cs'
    'OpenSlideLibrary.cs'
    'PdfContactSheetWriter.cs'
    'PerceptualHashService.cs'
    'PerceptualScoreService.cs'
    'PhotoCullingOverlayService.cs'
    'PhotoLocation.cs'
    'PicasaImportService.cs'
    'PixelInspectorService.cs'
    'PluginService.cs'
    'PngColorChunks.cs'
    'PreloadService.cs'
    'PrintService.cs'
    'ProgramLayout.cs'
    'RawDevelopService.cs'
    'RecoveryCenterService.cs'
    'RecycleBinDeleteService.cs'
    'RedEyeCorrectionService.cs'
    'ReferenceBoardLayoutService.cs'
    'RenameService.cs'
    'RetouchBrushService.cs'
    'SafetyClassificationService.cs'
    'SandboxCleanupService.cs'
    'ScalableDrawing.cs'
    'ScanService.cs'
    'SceneClassificationService.cs'
    'ScriptActionService.cs'
    'SemanticSearchService.cs'
    'SettingsService.cs'
    'SettingsTransferService.cs'
    'ShellIntegration.cs'
    'ShellRecycleBin.cs'
    'SidecarInheritance.cs'
    'SidecarWriter.cs'
    'SigLipEmbeddingProvider.cs'
    'SingleInstanceService.cs'
    'SketchSearchService.cs'
    'SlideHostReader.cs'
    'SlideshowPlayerExportService.cs'
    'SmartCollectionService.cs'
    'SoftProofService.cs'
    'SqliteConnectionPolicy.cs'
    'StackCompositor.cs'
    'StoreExtensionService.cs'
    'SupportedImageFormats.cs'
    'SvgSanitizer.cs'
    'TagGraphService.cs'
    'ThumbnailCache.cs'
    'TiffTags.cs'
    'TileService.cs'
    'ToneMapService.cs'
    'UpdateCheckService.cs'
    'ViewDecoder.cs'
    'ViewSyncService.cs'
    'WallpaperService.cs'
    'WasmDecodeSandbox.cs'
    'WatchFolderService.cs'
    'WebGalleryService.cs'
    'WebPMetadata.cs'
    'WholeSlideService.cs'
    'WicJpegSecurityPolicy.cs'
    'WritebackGuardService.cs'
)
# Literals in those services that are not prose. Each entry says why it stays as it is.
$serviceLiteralAllowList = @{
    'BatchProcessorService.cs|"Images batch output"' = 'default output folder name on disk; it stays the same in every language so later runs find the folder'
    'MacroActionService.cs|"Images macro output"' = 'default output folder name on disk; it stays the same in every language so later runs find the folder'
    'DuplicateCleanupService.cs|"Images quarantine"' = 'first line of the quarantine manifest.tsv, a file format read by tools'
    'DuplicateCleanupService.cs|$"MOVED\t{item.SourcePath}\t{item.DestinationPath}"' = 'quarantine manifest.tsv row marker, a file format read by tools'
    'DuplicateCleanupService.cs|$"FAILED\t{item.Path}\t{item.Error}"' = 'quarantine manifest.tsv row marker, a file format read by tools'
    'NonDestructiveEditService.cs|$"upright-{index + 1}"' = 'edit operation id stored in the sidecar'
    'NonDestructiveEditService.cs|$"as-stored-{index + 1}"' = 'edit operation id stored in the sidecar'
    'RecoveryCenterService.cs|$" (restored {i})"' = 'restored file name on disk, the same pattern as " (restored)"'
    'RecoveryCenterService.cs|$"{stem}-restored-{Guid.NewGuid():N}{extension}"' = 'restored file name on disk'
    'BackgroundJobsService.cs|$"job-{Interlocked.Increment(ref _nextId)}"' = 'job id used as a key, never shown'
    'C2paManifestService.cs|"no claim found"' = 'text c2patool prints, matched to tell a missing manifest from a failure'
    'C2paManifestService.cs|"no manifest"' = 'text c2patool prints, matched to tell a missing manifest from a failure'
    'ClipboardImportService.cs|$"clipboard-{stamp}-{guid:N}.png"' = 'file name of the pasted picture on disk'
    'ImageExportService.cs|"JPEG XL|*.jxl"' = 'format name in the save dialog filter, the same in every language'
    'ImageExportService.cs|"Radiance HDR|*.hdr"' = 'format name in the save dialog filter, the same in every language'
    'ImageExportService.cs|$".images-export-{Guid.NewGuid():N}{Path.GetExtension(targetPath)}.tmp"' = 'temporary file name on disk'
    'ImportInboxService.cs|$" (recovered {attempt})"' = 'recovered file name on disk, the same pattern as " (restored)"'
    'ImportInboxService.cs|$"{stem} (recovered {Guid.NewGuid():N}){extension}"' = 'recovered file name on disk'
    'JpegTranTransformService.cs|"yyyy-MM-dd HH.mm"' = 'date pattern for a file name, not prose'
    'RenameService.cs|$"{Path.GetFileNameWithoutExtension(first.Current)}.images-rename-{Guid.NewGuid():N}{Path.GetExtension(first.Current)}"' = 'temporary file name on disk during a swap rename'
    'SqliteConnectionPolicy.cs|"SELECT sqlite_version();"' = 'SQL'
    'SqliteConnectionPolicy.cs|"PRAGMA trusted_schema;"' = 'SQL'
    'WatchFolderService.cs|"Watch folder owner"' = 'thread name for debuggers'
    'DecodeHostServer.cs|$"Could not lower the decoder''s integrity level: {error}"' = 'the decoder writes this to its stderr, which only the log reads'
    'AiGenerationMetadataReader.cs|"Negative prompt:"' = 'WebUI metadata marker'
    'AiGenerationMetadataReader.cs|"Model hash"' = 'WebUI metadata field'
    'AppStorage.cs|$".write-check-{Environment.ProcessId}"' = 'temporary write probe file name'
    'AssetSmartFilterService.cs|$"{label}:{string.Join("' = 'gate stops at nested quote in filter separator'
    'CatalogService.cs|"SELECT source_path, width, height, format, camera_make, palette FROM catalog_assets WHERE content_kind_state = 0;"' = 'SQL'
    'CatalogService.cs|"UPDATE catalog_assets SET content_kind = $kind, content_kind_state = 1 WHERE source_path = $path AND content_kind_state = 0;"' = 'SQL'
    'CatalogService.cs|"SELECT source_path FROM catalog_assets WHERE color_grid_state = 0 AND width > 0;"' = 'SQL'
    'CatalogService.cs|"UPDATE catalog_assets SET color_grid = $grid, color_grid_state = 1 WHERE source_path = $path AND color_grid_state = 0;"' = 'SQL'
    'CatalogService.cs|"SELECT source_path, color_grid FROM catalog_assets WHERE color_grid IS NOT NULL;"' = 'SQL'
    'CatalogService.cs|"SELECT content_kind FROM catalog_assets WHERE source_path = $path AND content_kind_state = 1 LIMIT 1;"' = 'SQL'
    'CatalogService.cs|"SELECT source_path, content_kind, content_kind_state FROM catalog_assets WHERE content_kind_state <> 0;"' = 'SQL'
    'CatalogService.cs|"UPDATE catalog_assets SET content_kind = NULL, content_kind_state = 2 WHERE source_path = $path;"' = 'SQL'
    'CatalogService.cs|"SELECT root_path, last_scanned_utc, indexed_count, failed_count FROM catalog_roots ORDER BY root_path COLLATE NOCASE;"' = 'SQL'
    'CatalogService.cs|"DELETE FROM catalog_assets WHERE source_path = $path;"' = 'SQL'
    'CatalogService.cs|"DELETE FROM catalog_roots WHERE root_path = $root;"' = 'SQL'
    'CatalogService.cs|"UPDATE catalog_assets SET source_path = $path, sidecar_path = $sidecar WHERE id = $id;"' = 'SQL'
    'CatalogService.cs|$"SELECT {column} FROM {table};"' = 'SQL'
    'CatalogService.cs|$"UPDATE {table} SET {column} = $new WHERE {column} = $old;"' = 'SQL'
    'CatalogService.cs|"SELECT id, source_path, fingerprint, size_bytes, sidecar_path FROM catalog_assets ORDER BY source_path COLLATE NOCASE;"' = 'SQL'
    'CatalogService.cs|"UPDATE catalog_assets SET scanned_utc = $scanned WHERE source_path = $path;"' = 'SQL'
    'CatalogService.cs|"SELECT id FROM catalog_assets WHERE source_path = $path LIMIT 1;"' = 'SQL'
    'CatalogService.cs|"DELETE FROM catalog_tags WHERE asset_id = $assetId;"' = 'SQL'
    'CatalogService.cs|"INSERT OR IGNORE INTO catalog_tags (asset_id, tag) VALUES ($assetId, $tag);"' = 'SQL'
    'CatalogService.cs|"UPDATE catalog_assets SET size_bytes = -1 WHERE source_path = $path;"' = 'SQL'
    'CatalogService.cs|"UPDATE catalog_assets SET gps_lat = $lat, gps_lon = $lon WHERE source_path = $path;"' = 'SQL'
    'CatalogService.cs|"DELETE FROM catalog_places WHERE source_path = $path;"' = 'SQL'
    'CatalogService.cs|"SELECT DISTINCT tag FROM catalog_tags WHERE tag LIKE ''person:%'' ORDER BY tag;"' = 'SQL'
    'CatalogService.cs|"Could not read the people named in the catalog"' = 'support log passed to query helper'
    'CatalogService.cs|"Could not read the photos with a catalog tag"' = 'support log passed to query helper'
    'CatalogService.cs|"path_directory_name(a.source_path) = $folder COLLATE NOCASE"' = 'SQL'
    'CatalogService.cs|"a.source_path COLLATE NOCASE"' = 'SQL'
    'CatalogService.cs|$"$term{i}"' = 'SQL'
    'CatalogService.cs|$"$takenFrom{i}"' = 'SQL'
    'CatalogService.cs|$"$takenTo{i}"' = 'SQL'
    'CatalogService.cs|$"$takenFromUtc{i}"' = 'SQL'
    'CatalogService.cs|$"$takenToUtc{i}"' = 'SQL'
    'CatalogService.cs|"(a.captured_utc IS NULL)"' = 'SQL'
    'CatalogService.cs|"SELECT root_path FROM catalog_roots NOT INDEXED;"' = 'SQL'
    'CatalogService.cs|"SELECT COUNT(*) FROM pragma_table_info(''catalog_assets'') WHERE name = ''captured_offset_min'';"' = 'SQL'
    'CatalogService.cs|"ALTER TABLE catalog_assets ADD COLUMN captured_offset_min INTEGER NULL;"' = 'SQL'
    'CatalogService.cs|"SELECT rowid, body FROM catalog_text;"' = 'SQL'
    'CatalogService.cs|"UPDATE catalog_text SET body = $body WHERE rowid = $rowId;"' = 'SQL'
    'CatalogService.cs|"INSERT INTO catalog_text(body) VALUES ($body); SELECT last_insert_rowid();"' = 'SQL'
    'CatalogService.cs|"a.gps_lon BETWEEN $minLon AND $maxLon"' = 'SQL'
    'CatalogService.cs|"(a.gps_lon >= $minLon OR a.gps_lon <= $maxLon)"' = 'SQL'
    'CatalogService.cs|"haversine_km(a.gps_lat, a.gps_lon, $latitude, $longitude), a.source_path COLLATE NOCASE"' = 'SQL'
    'CatalogService.cs|"gps_lon BETWEEN $minLon AND $maxLon"' = 'SQL'
    'CatalogService.cs|"(gps_lon >= $minLon OR gps_lon <= $maxLon)"' = 'SQL'
    'CatalogService.cs|$"{dbPath}.set-aside-{DateTime.Now:yyyyMMdd-HHmmss}"' = 'unreadable catalog file name on disk'
    'CatalogService.cs|"SELECT root_path FROM catalog_roots;"' = 'SQL'
    'CatalogService.cs|"PRAGMA user_version;"' = 'SQL'
    'CatalogService.cs|"ALTER TABLE catalog_assets ADD COLUMN palette TEXT NULL;"' = 'SQL'
    'CatalogService.cs|"SELECT COUNT(*) FROM pragma_table_info(''catalog_assets'') WHERE name = ''content_kind'';"' = 'SQL'
    'CatalogService.cs|"SELECT COUNT(*) FROM pragma_table_info(''catalog_assets'') WHERE name = ''color_grid'';"' = 'SQL'
    'CatalogService.cs|"UPDATE catalog_assets SET perceptual_hash_state = 2 WHERE perceptual_hash_state = 1;"' = 'SQL'
    'CatalogService.cs|$"PRAGMA user_version = {version};"' = 'SQL'
    'CatalogService.cs|"PRAGMA integrity_check;"' = 'SQL'
    'CatalogService.cs|"PRAGMA wal_checkpoint(TRUNCATE);"' = 'SQL'
    'CatalogService.cs|$"SELECT COUNT(*) FROM catalog_assets AS a WHERE {predicate};"' = 'SQL'
    'CatalogService.cs|$"NOT COALESCE({match}, 0)"' = 'SQL'
    'CatalogService.cs|"SELECT source_path FROM catalog_date_recheck;"' = 'SQL'
    'CatalogService.cs|"UPDATE catalog_assets SET captured_utc = $captured WHERE source_path = $path AND captured_utc IS NULL;"' = 'SQL'
    'CatalogService.cs|"DELETE FROM catalog_date_recheck WHERE source_path = $path;"' = 'SQL'
    'CatalogService.cs|"UPDATE catalog_assets SET width = $width, height = $height, perceptual_hash_state = 1 WHERE source_path = $path;"' = 'SQL'
    'CatalogService.cs|"INSERT OR IGNORE INTO catalog_roots (root_path, last_scanned_utc, indexed_count, failed_count) VALUES ($root, 0, 0, 0);"' = 'SQL'
    'CatalogService.cs|"SELECT tag FROM catalog_tags WHERE asset_id = $assetId ORDER BY tag;"' = 'SQL'
    'CatalogService.cs|"SELECT source_path, size_bytes, modified_utc, sidecar_path, sidecar_modified_utc, perceptual_hash_state FROM catalog_assets;"' = 'SQL'
    'CatalogService.cs|"SELECT tag FROM catalog_tags WHERE asset_id = $id ORDER BY tag;"' = 'SQL'
    'ContentKindClassifier.cs|@"^(screenshot|screen shot|screen_shot|scrnshot|capture d.\s?[\u00e9e]cran|bildschirmfoto)"' = 'screenshot filename regex'
    'DuplicateKeepRules.cs|$"{(rule.IsEnabled ? "' = 'gate stops at nested quote in stored rule syntax'
    'ExplorerViewOrderService.cs|"Explorer view order"' = 'debugger thread name'
    'FileHealthScanService.cs|"Images file-health quarantine"' = 'quarantine manifest field'
    'FileHealthScanService.cs|$"KIND\t{finding.Kind}"' = 'quarantine manifest field'
    'FileHealthScanService.cs|$"SOURCE\t{finding.Path}"' = 'quarantine manifest field'
    'FileHealthScanService.cs|$"DESTINATION\t{destination}"' = 'quarantine manifest field'
    'FileHealthScanService.cs|$"DETAIL\t{finding.Detail}"' = 'quarantine manifest field'
    'FolderWalker.cs|"System Volume Information"' = 'Windows system folder name'
    'LeftoverTidyService.cs|"yyyy-MM-dd HH.mm"' = 'restored file date pattern'
    'ListenService.cs|$"tcp://127.0.0.1:{Port}"' = 'loopback listener URL'
    'LocalDataStoreRegistry.cs|"Images quarantine"' = 'quarantine manifest signature'
    'ModelManagerService.cs|"test validation input"' = 'tokenizer validation input'
    'NetworkEgressService.cs|"yyyy-MM-dd HH:mm:ss"' = 'timestamp pattern'
    'OnnxRuntimeService.cs|"ONNX Runtime"' = 'execution provider name'
    'PhotoLocation.cs|$"https://www.openstreetmap.org/?mlat={latitude}&mlon={longitude}#map=15/{latitude}/{longitude}"' = 'OpenStreetMap URL'
    'SandboxCleanupService.cs|@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppContainer\Mappings"' = 'Windows registry path'
    'ScanService.cs|"yyyy-MM-dd HHmmss"' = 'scan file date pattern'
    'SemanticSearchService.cs|"DELETE FROM semantic_roots;"' = 'SQL'
    'SemanticSearchService.cs|"SELECT source_path, model_id, provider_id FROM semantic_assets;"' = 'SQL'
    'SemanticSearchService.cs|"DELETE FROM semantic_assets WHERE source_path = $path;"' = 'SQL'
    'SemanticSearchService.cs|"PRAGMA user_version;"' = 'SQL'
    'SemanticSearchService.cs|$"PRAGMA user_version = {CurrentSchemaVersion};"' = 'SQL'
    'SemanticSearchService.cs|$"rating-{asset.Rating}"' = 'semantic index rating token'
    'SettingsService.cs|"PRAGMA user_version;"' = 'SQL'
    'SettingsService.cs|$"PRAGMA user_version = {CurrentSchemaVersion};"' = 'SQL'
    'SettingsService.cs|"SELECT value FROM settings WHERE key = $k LIMIT 1;"' = 'SQL'
    'SettingsService.cs|"SELECT action, key, modifiers FROM hotkeys WHERE action = $a LIMIT 1;"' = 'SQL'
    'SettingsService.cs|"SELECT action, key, modifiers FROM hotkeys ORDER BY action;"' = 'SQL'
    'SettingsService.cs|"DELETE FROM hotkeys WHERE action = $a;"' = 'SQL'
    'SettingsService.cs|"Data Source=:memory:"' = 'SQLite connection string'
    'SettingsService.cs|"DELETE FROM settings WHERE key = $key;"' = 'SQL'
    'SettingsService.cs|"INSERT INTO settings (key, value) VALUES ($key, $value) ON CONFLICT(key) DO UPDATE SET value = excluded.value;"' = 'SQL'
    'SettingsService.cs|"DELETE FROM hotkeys WHERE action = $action;"' = 'SQL'
    'SettingsService.cs|"INSERT INTO hotkeys (action, key, modifiers) VALUES ($action, $key, $modifiers) ON CONFLICT(action) DO UPDATE SET key = excluded.key, modifiers = excluded.modifiers;"' = 'SQL'
    'SettingsService.cs|"DELETE FROM recent_folders WHERE lower(path) = lower($p);"' = 'SQL'
    'SettingsService.cs|"SELECT path FROM recent_folders ORDER BY last_opened DESC LIMIT $n;"' = 'SQL'
    'SingleInstanceService.cs|$"Images.Open.{identity.User?.Value ?? Environment.UserName}.{Process.GetCurrentProcess().SessionId}"' = 'named pipe identifier'
    'UpdateCheckService.cs|$"Images/{AppInfo.Current.DisplayVersion} (+https://github.com/SysAdminDoc/Images)"' = 'HTTP user agent'
    'UpdateCheckService.cs|"timed out"' = 'timeout matched by UpdateCheckController'
    'UpdateCheckService.cs|$"network: {ex.Message}"' = 'network error prefix matched by UpdateCheckController'
    'UpdateCheckService.cs|$".update-check-{Guid.NewGuid():N}.json.tmp"' = 'temporary file name on disk'
    'ViewSyncService.cs|$"Images.ViewSync.{identity.User?.Value ?? Environment.UserName}.{Process.GetCurrentProcess().SessionId}."' = 'named pipe identifier'
    'AnimationWorkbenchService.cs|$"{SanitizeFileName(stem)}-frame-{frameIndex + 1:000}.png"' = 'exported frame file name on disk'
    'AtomicFileReplace.cs|$".images-replace-{Guid.NewGuid():N}{Path.GetExtension(targetPath)}.tmp"' = 'temporary file name on disk'
    'AtomicFileReplace.cs|$".images-replace-{Guid.NewGuid():N}{Path.GetExtension(targetPath)}.bak"' = 'backup file name on disk'
    'BestOfExport.cs|"JPEG XL"' = 'format identifier'
    'BioFormatsBridge.cs|$"-Xmx{HeapMegabytes}m"' = 'Java heap size argument'
    'C2paToolRuntime.cs|"app-local Codecs\\C2paTool"' = 'runtime source identifier compared in the probe cache'
    'ContactSheetService.cs|"Segoe UI"' = 'font family name'
    'EmailShareService.cs|$"images-email-{now:yyyyMMdd-HHmmss}-{newGuid():N}.eml"' = 'email draft file name on disk'
    'EmailShareService.cs|$".images-email-{newGuid():N}{Path.GetExtension(sourcePath)}"' = 'temporary file name on disk'
    'EmailShareService.cs|$"Content-Type: multipart/mixed; boundary=\"{boundary}\""' = 'MIME header syntax'
    'EmailShareService.cs|$"Content-Type: application/octet-stream; {EncodeFileNameParameter("' = 'gate token ending at a nested quote in a MIME header'
    'EmailShareService.cs|$"Content-Disposition: attachment; {EncodeFileNameParameter("' = 'gate token ending at a nested quote in a MIME header'
    'EmailShareService.cs|$"{parameter}*=UTF-8''''{sb}"' = 'MIME header syntax'
    'ExportEncoderRuntime.cs|$"available for {Pin.Format} export"' = 'encoder status matched by Test-ReleaseDiagnostics.ps1'
    'ExportEncoderRuntime.cs|$"hash mismatch, not used; {fallback}"' = 'encoder status matched by Test-ReleaseDiagnostics.ps1'
    'ExportEncoderRuntime.cs|$"unreadable, not used; {fallback}"' = 'encoder status matched by Test-ReleaseDiagnostics.ps1'
    'ExportEncoderRuntime.cs|$"not staged; {fallback}"' = 'encoder status matched by Test-ReleaseDiagnostics.ps1'
    'FileDragOut.cs|"Preferred DropEffect"' = 'Windows clipboard format name'
    'IccMatrixProfile.cs|"No copyright, use freely."' = 'copyright field in the binary ICC profile'
    'ImageAnnotationService.cs|"Segoe UI"' = 'font family name'
    'JpegMetadataSegments.cs|$"app{segment.Marker - App0}"' = 'JPEG application segment identifier'
    'LosslessRepackService.cs|$".images-repack-{Guid.NewGuid():N}{Path.GetExtension(target)}.tmp"' = 'temporary file name on disk'
    'MetadataDate.cs|"yyyy-MM-dd HH:mm:ss zzz"' = 'metadata date pattern'
    'MetadataDate.cs|"yyyy-MM-dd HH:mm:ss"' = 'metadata date pattern'
    'MetadataEditService.cs|$"Photoshop:{name}"' = 'metadata tag identifier'
    'MetadataEditService.cs|$"Profile:{name}"' = 'metadata tag identifier'
    'MetadataEditService.cs|$"Text:{name}"' = 'metadata tag identifier'
    'MetadataEditService.cs|$"Iptc:{tag}"' = 'metadata tag identifier'
    'MetadataEditService.cs|$"Xmp:{element.Name.LocalName}"' = 'metadata tag identifier'
    'MetadataEditService.cs|$"Xmp:{attribute.Name.LocalName}"' = 'metadata tag identifier'
    'MetadataFields.cs|"yyyy:MM:dd HH:mm:ss"' = 'metadata date pattern'
    'MetadataFields.cs|$"{north:R}, {east:R}{(height is { } value ? $"' = 'gate token ending at a nested quote in GPS data'
    'OiioToolRuntime.cs|@"Max error\s*=\s*(?<value>[-+0-9.eE]+)(?:\s*@\s*\((?<at>[^)]*)\))?"' = 'regular expression for idiff output'
    'OiioToolRuntime.cs|"Full command line"' = 'prefix matched in tool output'
    'PdfContactSheetWriter.cs|"Segoe UI"' = 'font family name'
    'PngColorChunks.cs|"CIE XYZ"' = 'color space identifier'
    'PngColorChunks.cs|$"{cicp.PrimariesName} (cICP)"' = 'embedded ICC profile name'
    'PngColorChunks.cs|$"{name} (cICP)"' = 'embedded ICC profile name'
    'PrintService.cs|"Segoe UI"' = 'font family name'
    'SidecarInheritance.cs|$"before-{Guid.NewGuid():N}-{Path.GetFileName(sidecarPath)}"' = 'sidecar backup file name'
    'SidecarWriter.cs|$".{Guid.NewGuid():N}.images-tmp"' = 'temporary file name on disk'
    'SlideshowPlayerExportService.cs|$"interval-ms={Math.Clamp(options.SecondsPerPicture, 1, 3600) * 1000}\n"' = 'slideshow manifest field'
    'SlideshowPlayerExportService.cs|$"loop={(options.Loop ? "' = 'gate token ending at a nested quote in the slideshow manifest'
    'SlideshowPlayerExportService.cs|$"hint={OneLine(Strings.SlideshowExportPlayerHint)}\n"' = 'slideshow manifest field'
    'SlideshowPlayerExportService.cs|$"unreadable={OneLine(Strings.SlideshowExportPlayerUnreadable)}\n"' = 'slideshow manifest field'
    'SlideshowPlayerExportService.cs|$"picture={offset},{length}\n"' = 'slideshow manifest field'
    'WallpaperService.cs|@"Control Panel\Desktop"' = 'Windows registry path'
    'WallpaperService.cs|$".images-wallpaper-{Guid.NewGuid():N}{Path.GetExtension(stableTarget)}.tmp"' = 'temporary file name on disk'
    'WebGalleryService.cs|"<!doctype html>\n<html lang=\"en\">\n<head>\n<meta charset=\"utf-8\">\n"' = 'gallery HTML markup'
    'WebGalleryService.cs|"<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n"' = 'gallery HTML markup'
    'WebGalleryService.cs|"<meta name=\"generator\" content=\"Images\">\n"' = 'gallery HTML markup'
    'WebGalleryService.cs|"</p></header>\n<main class=\"grid\">\n"' = 'gallery HTML markup'
    'WebGalleryService.cs|"\"><img src=\""' = 'gallery HTML markup'
    'WebGalleryService.cs|"<div class=\"lightbox\" hidden role=\"dialog\" aria-modal=\"true\" aria-label=\"Photo\">\n"' = 'gallery HTML markup'
    'WebGalleryService.cs|"<button class=\"close\" type=\"button\" aria-label=\"Close\">&#x2715;</button>\n"' = 'gallery HTML markup'
    'WebGalleryService.cs|"<button class=\"prev\" type=\"button\" aria-label=\"Previous photo\">&#x2039;</button>\n"' = 'gallery HTML markup'
    'WebGalleryService.cs|"<figure><img alt=\"\" draggable=\"false\"><figcaption></figcaption></figure>\n"' = 'gallery HTML markup'
    'WebGalleryService.cs|"<button class=\"next\" type=\"button\" aria-label=\"Next photo\">&#x203A;</button>\n"' = 'gallery HTML markup'
    'WebGalleryService.cs|"Segoe UI"' = 'font family in gallery CSS'
    'CodecCapabilityService.cs|"SELECT sqlite_version()"' = 'SQLite query shown in runtime provenance'
    'CodecMetadata.cs|"gif:XMP DataXMP"' = 'GIF XMP metadata identifier'
    'CodecMetadata.cs|"XMP DataXMP"' = 'GIF XMP metadata identifier'
    'DisplayColorService.cs|"Test display state."' = 'test fixture in CreateStateForTest'
    'DisplayColorService.cs|"Test DXGI display state."' = 'test fixture in CreateStateForTest'
    'DisplayColorService.cs|"Test DXGI state unavailable."' = 'test fixture in CreateStateForTest'
    'DisplayColorService.cs|"sRGB Color Space Profile.icm"' = 'Windows ICC profile file name'
    'DisplayColorService.cs|"sRGB IEC61966-2.1.icc"' = 'Windows ICC profile file name'
    'FormatSignatureDetector.cs|"JPEG XL"' = 'format identifier'
    'HdrDisplayCapabilityProbe.cs|"RGB PQ (BT.2020)"' = 'DXGI color space identifier'
    'HdrDisplayCapabilityProbe.cs|"YCbCr PQ (BT.2020)"' = 'DXGI color space identifier'
    'MagickSecurityPolicy.cs|$"  <policy domain=\"delegate\" rights=\"execute\" pattern=\"{{{string.Join('','', AllowedDocumentDelegates)}}}\" />"' = 'ImageMagick delegate policy XML'
    'NativeRuntimeVersionService.cs|"Data Source=:memory:"' = 'SQLite connection string'
    'OcioViewTransform.cs|"OCIO view"' = 'fallback view identifier in tone map cache keys'
    'OfflineSandbox.cs|"Images scripts"' = 'Windows AppContainer registration'
    'OfflineSandbox.cs|"Runs the Images scripts you turn on, without network access."' = 'Windows AppContainer registration'
    'OfflineSandbox.cs|"Images OpenImageIO"' = 'Windows AppContainer registration'
    'OfflineSandbox.cs|"Runs OpenImageIO for Images, without network access."' = 'Windows AppContainer registration'
    'OfflineSandbox.cs|"Runs G''MIC filters for Images, without network access."' = 'Windows AppContainer registration'
    'OfflineSandbox.cs|"Images quality scores"' = 'Windows AppContainer registration'
    'OfflineSandbox.cs|"Runs the picture quality scorers for Images, without network access."' = 'Windows AppContainer registration'
    'OfflineSandbox.cs|"Images decoder"' = 'Windows AppContainer registration'
    'OfflineSandbox.cs|"Decodes pictures for Images, without network access."' = 'Windows AppContainer registration'
    'OfflineSandbox.cs|"Images Content Credentials"' = 'Windows AppContainer registration'
    'OfflineSandbox.cs|"Reads Content Credentials for Images, without network access."' = 'Windows AppContainer registration'
    'OfflineSandbox.cs|"Images jpegtran"' = 'Windows AppContainer registration'
    'OfflineSandbox.cs|"Turns and crops JPEG photos for Images, without network access."' = 'Windows AppContainer registration'
    'OfflineSandbox.cs|"Images Hugin"' = 'Windows AppContainer registration'
    'OfflineSandbox.cs|"Stitches and merges photos with Hugin for Images, without network access."' = 'Windows AppContainer registration'
    'OfflineSandbox.cs|"Images plugin "' = 'Windows AppContainer registration'
    'OfflineSandbox.cs|"Runs the Images plugin "' = 'Windows AppContainer registration'
    'OfflineSandbox.cs|", without network access."' = 'Windows AppContainer registration'
    'PreloadService.cs|$"preload-decode:{Path.GetFileName(path)}"' = 'background task name'
    'PreloadService.cs|$"preload-stamp:{Path.GetFileName(path)}"' = 'background task name'
    'PreloadService.cs|"file is missing"' = 'preload skip reason used only in debug logs'
    'PreloadService.cs|$"{file.Length} bytes is at or above the preload limit"' = 'preload skip reason used only in debug logs'
    'PreloadService.cs|$"{heldType} content waits for an explicit open"' = 'preload skip reason used only in debug logs'
    'PreloadService.cs|"its type could not be read"' = 'preload skip reason used only in debug logs'
    'PreloadService.cs|$"{width}x{height} exceeds 40 MP"' = 'preload skip reason used only in debug logs'
    'SlideHostReader.cs|$"Ignoring a slide ICC profile ImageMagick can''t use: {ex.Message}"' = 'decode host stderr diagnostic'
    'TileService.cs|$"{fullPath}|{info.Length}|{info.LastWriteTimeUtc.Ticks}|page:{Math.Max(0, pageIndex)}|upright"' = 'tile cache key'
    'ToneMapService.cs|$"view:{view.Display}|{view.View}|{view.Size}"' = 'tone map cache key'
    'ToneMapService.cs|$"curve:{choice.Operator}"' = 'tone map cache key'
    'ToneMapService.cs|$"min(1,max(0,(((u*(0.15*u+0.05)+0.004)/(u*(0.15*u+0.50)+0.06))-0.0666666667)/"' = 'ImageMagick expression'
    'ToneMapService.cs|$"min(1,max(0,((u*(2.51*u+0.03))/(u*(2.43*u+0.59)+0.14))/"' = 'ImageMagick expression'
    'ToneMapService.cs|$"min(1,max(0,u*(1+u/({white}*{white}))/(1+u)))"' = 'ImageMagick expression'
    'WicJpegSecurityPolicy.cs|"MMMM yyyy"' = 'month and year format pattern'
    'WicJpegSecurityPolicy.cs|@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion"' = 'Windows registry path'
}
$serviceTokenPattern = '//[^\r\n]*|/\*[\s\S]*?\*/|(?:\$@|@\$)"(?:[^"]|"")*"|@"(?:[^"]|"")*"|\$?"(?:[^"\\\r\n]|\\.)*"|''(?:[^''\\\r\n]|\\.)+'''
$serviceProseMatches = New-Object System.Collections.Generic.List[string]
foreach ($csFile in (Get-SourceFiles -Filter '*.cs')) {
    if ($csFile.Directory.Name -ne 'Services' -or $resourceTextServices -notcontains $csFile.Name) { continue }
    $content = [System.IO.File]::ReadAllText($csFile.FullName)
    $relative = $csFile.FullName.Substring($sourceRootLength)

    $logSpans = New-Object System.Collections.Generic.List[int[]]
    # Any logger (Log, _log, LogSink, Log.For<T>()): the ILogger level methods are the logging calls.
    foreach ($call in [regex]::Matches($content, '\.Log(?:Trace|Debug|Information|Warning|Error|Critical)\s*\(')) {
        $open = $call.Index + $call.Length - 1
        $logSpans.Add(@($call.Index, ($open + (Get-CallArguments -Content $content -OpenIndex $open).Length)))
    }

    foreach ($token in [regex]::Matches($content, $serviceTokenPattern)) {
        $text = $token.Value
        if ($text.StartsWith('/') -or $text.StartsWith("'")) { continue }
        if (@($logSpans | Where-Object { $token.Index -ge $_[0] -and $token.Index -lt $_[1] }).Count -gt 0) { continue }

        $interpolated = $text.StartsWith('$') -or $text.StartsWith('@$')
        $body = $text.TrimStart('$', '@')
        $body = $body.Substring(1, $body.Length - 2)
        $isProse = if ($interpolated) {
            # Any word outside the holes, except a file extension after a dot.
            [regex]::Replace($body, '\{[^{}]*\}', ' ') -match '(?<![.\w\\])[A-Za-z]{2,}'
        } else {
            $body -match '[A-Za-z]{2,} +[A-Za-z]{2,}'
        }
        if (-not $isProse -or $serviceLiteralAllowList.ContainsKey("$($csFile.Name)|$text")) { continue }
        $serviceProseMatches.Add("$($relative):$(Get-LineNumber $content $token.Index) $text")
    }
}

[xml]$baseDocumentForPlurals = Get-Content -LiteralPath $basePath
$resourceSuffixMatches = @($baseDocumentForPlurals.root.data |
    Where-Object { $_.name -and [string]$_.value -match '[A-Za-z]{2}\{\d+(?:[,:][^}]*)?\}|[A-Za-z]\((?:s|es)\)' } |
    ForEach-Object { $_.name })

if ($xamlLiteralMatches.Count -gt 0) {
    Write-Error "XAML Text, Content, Header, Title, ToolTip and automation values must use {loc:Loc} or a binding: $($xamlLiteralMatches -join '; ')" -ErrorAction Continue
    $failed = $true
}

if ($codeLiteralMatches.Count -gt 0) {
    Write-Error "Toast and MessageBox calls must take resource text, not string literals: $($codeLiteralMatches -join '; ')" -ErrorAction Continue
    $failed = $true
}

if ($serviceProseMatches.Count -gt 0) {
    Write-Error "These services keep their text in resources; move English prose to Strings: $($serviceProseMatches -join '; ')" -ErrorAction Continue
    $failed = $true
}

if ($codeSuffixMatches.Count -gt 0) {
    Write-Error "Code picks an English plural ending; use Strings.FormatPlural with _One/_Other resources: $($codeSuffixMatches -join '; ')" -ErrorAction Continue
    $failed = $true
}

if ($resourceSuffixMatches.Count -gt 0) {
    Write-Error "Resources make a plural by gluing a placeholder or (s) to a word; split them into _One/_Other forms: $($resourceSuffixMatches -join ', ')" -ErrorAction Continue
    $failed = $true
}

if ($pluralKeyMatches.Count -gt 0) {
    Write-Error "Strings.FormatPlural keys need both _One and _Other resources: $($pluralKeyMatches -join '; ')" -ErrorAction Continue
    $failed = $true
}

if ($missingXamlResourceMatches.Count -gt 0) {
    Write-Error "XAML localization references have no base resource: $($missingXamlResourceMatches -join '; ')" -ErrorAction Continue
    $failed = $true
}

if ($failed) {
    exit 1
}

Write-Host "Localization resource parity passed. Base keys: $($baseKeys.Count); locale files: $($localeFiles.Count); Strings.cs properties verified; pseudo-locale: $PseudoCulture."
