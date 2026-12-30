<#
.SYNOPSIS
Asserts every packed .nupkg carries the suite's package metadata (icon.png, README.md, MIT
licence, tags) and reconciles repository documentation against the packed build artifacts:
  - public namespaces exported by packed assemblies vs docs/site/api/index.md and api-maui/index.md
  - documented third-party dependency versions in README.md and THIRD-PARTY-NOTICES.md vs .nuspec
  - sample and upgrade guide links in README.md, docs/site/getting-started.md, toc.yml and docfx.json
Run after `dotnet pack QavrenEdge.slnx -c Release -o artifacts/packages`, from the repo root.

With -StableOverride, instead asserts the stable-tag guard: every nupkg in -PackagesDir is
versioned exactly -StableOverride, except Qavren.Edge.Ingestion.DataIngestion which must be
"<StableOverride>-preview" (its suffix target, see its .csproj), and that no <StableOverride>
package's nuspec lists a prerelease dependency (the NU5104 rule a stable release tag must satisfy).
Run after `dotnet pack QavrenEdge.slnx -c Release -o artifacts/packages-stable
-p:MinVerVersionOverride=<StableOverride>`.
#>
param(
    [string]$PackagesDir = 'artifacts/packages',
    [int]$ExpectedCount = 18,
    [string]$StableOverride,
    [string]$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
Add-Type -AssemblyName System.Reflection.Metadata

function Get-ExportedPublicNamespaces {
    param([System.IO.Compression.ZipArchive]$Zip)

    # Prefer lib/net10.0/*.dll (matches docs/site/docfx.json); fall back to lib/net10.0-android/*.dll
    # for platform-only packages such as Qavren.Edge.Maui (matches docs/site/docfx.maui.json).
    $dllEntries = @($Zip.Entries | Where-Object { $_.FullName -match '^lib/net10\.0/[^/]+\.dll$' })
    if ($dllEntries.Count -eq 0) {
        $dllEntries = @($Zip.Entries | Where-Object { $_.FullName -match '^lib/net10\.0-android[^/]*/[^/]+\.dll$' })
    }

    $namespaces = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
    foreach ($dll in $dllEntries) {
        $ms = [System.IO.MemoryStream]::new()
        $stream = $dll.Open()
        try {
            $stream.CopyTo($ms)
            $ms.Position = 0
            $pe = [System.Reflection.PortableExecutable.PEReader]::new($ms)
            try {
                if (-not $pe.HasMetadata) { continue }
                $md = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
                foreach ($handle in $md.TypeDefinitions) {
                    $td = $md.GetTypeDefinition($handle)
                    $vis = $td.Attributes -band [System.Reflection.TypeAttributes]::VisibilityMask
                    if ($vis -ne [System.Reflection.TypeAttributes]::Public) { continue }
                    $ns = $md.GetString($td.Namespace)
                    if ([string]::IsNullOrEmpty($ns)) { continue }
                    if ($ns -match '^Qavren\.Edge\..*\.Internal$') { continue }
                    [void]$namespaces.Add($ns)
                }
            }
            finally { $pe.Dispose() }
        }
        finally {
            $stream.Dispose()
            $ms.Dispose()
        }
    }

    return $namespaces
}

# One tag that only the sub-project's Directory.Build.props supplies, keyed by id prefix.
# Order matters: the first matching prefix wins, so Ingestion.* precedes the plain foundation rule.
$folderTag = @(
    @{ Prefix = 'Qavren.Edge.Ingestion'; Tag = 'chunking' },
    @{ Prefix = 'Qavren.Edge.Chat';      Tag = 'genai' },
    @{ Prefix = 'Qavren.Edge.Rag';       Tag = 'genai' },
    @{ Prefix = 'Qavren.Edge.Onnx';      Tag = 'onnxruntime' },
    @{ Prefix = 'Qavren.Edge.Embeddings';Tag = 'onnxruntime' },
    @{ Prefix = 'Qavren.Edge.VectorData';Tag = 'onnxruntime' },
    @{ Prefix = 'Qavren.Edge';           Tag = 'hosting' }
)

# The one package whose suffix target (see its .csproj) keeps it prerelease even on a stable
# suite tag - see -StableOverride above.
$prereleaseOnlyId = 'Qavren.Edge.Ingestion.DataIngestion'

$nupkgs = @(Get-ChildItem "$PackagesDir/*.nupkg" | Where-Object Name -notlike '*.symbols.nupkg')
if ($nupkgs.Count -ne $ExpectedCount) { throw "expected $ExpectedCount packages in $PackagesDir, found $($nupkgs.Count)" }

$packageDeps = @{}
$externalDeps = @{}
$externalDepOwners = @{}
$namespaceOwners = @{}
$mauiNamespaces = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)

foreach ($nupkg in $nupkgs) {
    $zip = [IO.Compression.ZipFile]::OpenRead($nupkg.FullName)
    try {
        $names = $zip.Entries.FullName
        $entry = $zip.Entries | Where-Object FullName -like '*.nuspec' | Select-Object -First 1
        $reader = New-Object IO.StreamReader($entry.Open())
        try { $xml = [xml]$reader.ReadToEnd() } finally { $reader.Dispose() }
        $m = $xml.package.metadata
        $pkgId = [string]$m.id

        if ($StableOverride) {
            $expectedVersion = if ($pkgId -eq $prereleaseOnlyId) { "$StableOverride-preview" } else { $StableOverride }
            if ($m.version -ne $expectedVersion) { throw "${pkgId}: version is '$($m.version)', expected '$expectedVersion'" }
            if ($m.version -eq $StableOverride) {
                $deps = $xml.SelectNodes("//*[local-name()='dependency']")
                foreach ($dep in $deps) {
                    if ($dep.version -match '-') { throw "$pkgId $($m.version): dependency $($dep.id) $($dep.version) is a prerelease (NU5104)" }
                }
            }
            continue
        }

        foreach ($required in 'icon.png', 'README.md') {
            if ($names -notcontains $required) { throw "$($nupkg.Name) is missing $required at the package root" }
        }
        if ($m.icon -ne 'icon.png')       { throw "${pkgId}: PackageIcon is '$($m.icon)', expected icon.png" }
        if ($m.readme -ne 'README.md')    { throw "${pkgId}: PackageReadmeFile is '$($m.readme)', expected README.md" }
        if ($m.license.'#text' -ne 'MIT') { throw "${pkgId}: licence expression is '$($m.license.'#text')', expected MIT" }
        $tags = ($m.tags -split ' ')
        $rule = $folderTag | Where-Object { $pkgId.StartsWith($_.Prefix, [StringComparison]::Ordinal) } | Select-Object -First 1
        if (-not $rule) { throw "${pkgId}: no sub-project tag rule matches this package id" }
        if ($tags -notcontains $rule.Tag) { throw "${pkgId}: tags '$($m.tags)' lack the sub-project tag '$($rule.Tag)'" }
        foreach ($suite in 'sqlite', 'maui') {
            if ($tags -notcontains $suite) { throw "${pkgId}: tags '$($m.tags)' lack the suite tag '$suite'" }
        }
        # Android consumers only get the glibc-native guard if its targets file is in the package.
        $androidGuard = 'buildTransitive/net10.0-android36.0/Qavren.Edge.Onnx.targets'
        if ($pkgId -eq 'Qavren.Edge.Onnx' -and $names -notcontains $androidGuard) { throw "${pkgId}: $androidGuard is missing" }

        $depsForPkg = @{}
        foreach ($dep in $xml.SelectNodes("//*[local-name()='dependency']")) {
            $depId = [string]$dep.id
            $depVer = [string]$dep.version
            if ($depsForPkg.ContainsKey($depId) -and $depsForPkg[$depId] -ne $depVer) {
                throw "${pkgId}: conflicting nuspec versions for ${depId}: '$($depsForPkg[$depId])' vs '$depVer'"
            }
            $depsForPkg[$depId] = $depVer
            if (-not $depId.StartsWith('Qavren.Edge', [StringComparison]::Ordinal)) {
                if ($externalDeps.ContainsKey($depId) -and $externalDeps[$depId] -ne $depVer) {
                    throw "cross-package dependency skew for ${depId}: '$($externalDeps[$depId])' vs '$depVer'"
                }
                $externalDeps[$depId] = $depVer
                if (-not $externalDepOwners.ContainsKey($depId)) {
                    $externalDepOwners[$depId] = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
                }
                [void]$externalDepOwners[$depId].Add($pkgId)
            }
        }
        $packageDeps[$pkgId] = $depsForPkg

        $hasNet10 = @($zip.Entries | Where-Object { $_.FullName -match '^lib/net10\.0/[^/]+\.dll$' }).Count -gt 0
        foreach ($ns in (Get-ExportedPublicNamespaces -Zip $zip)) {
            if (-not $namespaceOwners.ContainsKey($ns)) {
                $namespaceOwners[$ns] = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
            }
            [void]$namespaceOwners[$ns].Add($pkgId)
            if (-not $hasNet10) {
                [void]$mauiNamespaces.Add($ns)
            }
        }
    }
    finally { $zip.Dispose() }
}

if ($StableOverride) {
    Write-Host "OK: $($nupkgs.Count) packages are versioned $StableOverride ($prereleaseOnlyId excepted at $StableOverride-preview) with no prerelease dependency on a stable package"
    return
}

# 1. Reconcile API index pages (docs/site/api/index.md + docs/site/api-maui/index.md) against packed DLLs.
function Read-ApiIndexTable {
    param([string]$FilePath)
    if (-not (Test-Path -LiteralPath $FilePath)) { throw "missing API index file: $FilePath" }
    $map = @{}
    foreach ($line in (Get-Content -LiteralPath $FilePath)) {
        if ($line -match '^\|\s*<xref:([^>]+)>\s*\|\s*(.+?)\s*\|$') {
            $ns = $Matches[1].Trim()
            $cell = $Matches[2]
            $pkgs = @([regex]::Matches($cell, '`(Qavren\.Edge(?:\.[A-Za-z0-9]+)*)`') | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique)
            if ($pkgs.Count -eq 0) { throw "${FilePath}: namespace '$ns' lists no Qavren.Edge package" }
            if ($map.ContainsKey($ns)) { throw "${FilePath}: duplicate namespace row '$ns'" }
            $map[$ns] = $pkgs
        }
    }
    return $map
}

$net10ApiMap = Read-ApiIndexTable -FilePath (Join-Path $RepoRoot 'docs/site/api/index.md')
$mauiApiMap  = Read-ApiIndexTable -FilePath (Join-Path $RepoRoot 'docs/site/api-maui/index.md')

foreach ($ns in $namespaceOwners.Keys) {
    $expectedPkgs = @($namespaceOwners[$ns] | Sort-Object)
    $targetMap = if ($mauiNamespaces.Contains($ns)) { $mauiApiMap } else { $net10ApiMap }
    $targetName = if ($mauiNamespaces.Contains($ns)) { 'docs/site/api-maui/index.md' } else { 'docs/site/api/index.md' }
    if (-not $targetMap.ContainsKey($ns)) {
        throw "${targetName}: missing exported public namespace '$ns' (packed in: $($expectedPkgs -join ', '))"
    }
    $declaredPkgs = @($targetMap[$ns] | Sort-Object)
    if (($expectedPkgs -join ',') -ne ($declaredPkgs -join ',')) {
        throw "${targetName}: namespace '$ns' declares [$($declaredPkgs -join ', ')], but packed assemblies place it in [$($expectedPkgs -join ', ')]"
    }
}
foreach ($pair in @(@{ Name = 'docs/site/api/index.md'; Map = $net10ApiMap }, @{ Name = 'docs/site/api-maui/index.md'; Map = $mauiApiMap })) {
    foreach ($ns in $pair.Map.Keys) {
        if (-not $namespaceOwners.ContainsKey($ns)) {
            throw "$($pair.Name): lists namespace '$ns', which no packed assembly exports"
        }
    }
}

# 2. Reconcile README.md package inventory and documented dependency versions against packed nuspecs.
$rootReadmePath = Join-Path $RepoRoot 'README.md'
if (-not (Test-Path -LiteralPath $rootReadmePath)) { throw "missing root README: $rootReadmePath" }
$rootReadme = Get-Content -LiteralPath $rootReadmePath -Raw
$readmePackages = @{}
foreach ($line in ($rootReadme -split "`r?`n")) {
    if ($line -match '^\|\s*`(Qavren\.Edge(?:\.[A-Za-z0-9]+)*)`\s*\|[^|]*\|[^|]*\|\s*([^|]*)\|$') {
        $pkgId = $Matches[1]
        $depCell = $Matches[2]
        $readmePackages[$pkgId] = $depCell
        if (-not $packageDeps.ContainsKey($pkgId)) {
            throw "README.md Packages table lists '$pkgId', which is not among the packed .nupkg artifacts"
        }
        foreach ($m in [regex]::Matches($depCell, '`([A-Za-z0-9_]+(?:\.[A-Za-z0-9_]+)+)`\s+([0-9]+\.[0-9]+\.[0-9]+(?:-[A-Za-z0-9.]+)?)')) {
            $depId = $m.Groups[1].Value
            $docVer = $m.Groups[2].Value
            if (-not $packageDeps[$pkgId].ContainsKey($depId)) {
                throw "README.md lists dependency '$depId' on '$pkgId', but '$pkgId' nuspec does not depend on '$depId'"
            }
            $actualVer = $packageDeps[$pkgId][$depId]
            $matchesPreviewPrefix = $docVer.EndsWith('-preview', [StringComparison]::Ordinal) -and $actualVer.StartsWith("$docVer.", [StringComparison]::Ordinal)
            if ($actualVer -ne $docVer -and -not $matchesPreviewPrefix) {
                throw "README.md lists $depId $docVer for $pkgId, but packed nuspec depends on $depId $actualVer"
            }
        }
    }
}
foreach ($pkgId in $packageDeps.Keys) {
    if (-not $readmePackages.ContainsKey($pkgId)) {
        throw "README.md Packages table omits packed package '$pkgId'"
    }
}

# 3. Reconcile THIRD-PARTY-NOTICES.md package dependency versions and package-only attributions against packed nuspecs.
$noticesPath = Join-Path $RepoRoot 'THIRD-PARTY-NOTICES.md'
if (-not (Test-Path -LiteralPath $noticesPath)) { throw "missing THIRD-PARTY-NOTICES.md: $noticesPath" }
$noticesText = Get-Content -LiteralPath $noticesPath -Raw
$noticeMatches = [regex]::Matches($noticesText, '(?ms)^##\s+([^\r\n]+)\r?\n(.+?)(?=^##\s+|\z)')
foreach ($section in $noticeMatches) {
    $heading = $section.Groups[1].Value.Trim()
    $body = $section.Groups[2].Value
    if ($body -match 'Package id `([A-Za-z0-9_.]+)`[^\r\n]*?version\s+([0-9]+\.[0-9]+\.[0-9]+(?:-[A-Za-z0-9.]+)?)') {
        $depId = $Matches[1]
        $docVer = $Matches[2]
        if (-not $externalDeps.ContainsKey($depId)) {
            throw "THIRD-PARTY-NOTICES.md names package '$depId', which no packed .nupkg depends on"
        }
        if ($externalDeps[$depId] -ne $docVer) {
            throw "THIRD-PARTY-NOTICES.md lists $depId version $docVer, but packed nuspec depends on $($externalDeps[$depId])"
        }
        if ($heading -match '(Qavren\.Edge(?:\.[A-Za-z0-9]+)+)\s+only$') {
            $claimedOwner = $Matches[1]
            $actualOwners = @($externalDepOwners[$depId] | Sort-Object)
            if ($actualOwners.Count -ne 1 -or $actualOwners[0] -ne $claimedOwner) {
                throw "THIRD-PARTY-NOTICES.md attributes $depId to '$claimedOwner only', but packed owners are [$($actualOwners -join ', ')]"
            }
        }
    }
}

# 4. Verify sample README and consumer upgrade guide existence and links.
$sampleReadme = Join-Path $RepoRoot 'foundation/samples/Qavren.Edge.Sample/README.md'
if (-not (Test-Path -LiteralPath $sampleReadme)) {
    throw "missing sample guide: foundation/samples/Qavren.Edge.Sample/README.md"
}
if ($rootReadme -notmatch '\(foundation/samples/Qavren\.Edge\.Sample/README\.md\)') {
    throw "README.md does not link directly to foundation/samples/Qavren.Edge.Sample/README.md"
}
$gettingStartedPath = Join-Path $RepoRoot 'docs/site/getting-started.md'
if (-not (Test-Path -LiteralPath $gettingStartedPath)) { throw "missing docs/site/getting-started.md" }
$gettingStarted = Get-Content -LiteralPath $gettingStartedPath -Raw
if ($gettingStarted -notmatch '\(\.\./\.\./foundation/samples/Qavren\.Edge\.Sample/README\.md\)') {
    throw "docs/site/getting-started.md does not link directly to ../../foundation/samples/Qavren.Edge.Sample/README.md"
}
$upgradingPath = Join-Path $RepoRoot 'docs/site/upgrading.md'
if (-not (Test-Path -LiteralPath $upgradingPath)) { throw "missing consumer upgrade guide: docs/site/upgrading.md" }
$tocText = Get-Content -LiteralPath (Join-Path $RepoRoot 'docs/site/toc.yml') -Raw
if ($tocText -notmatch '(?m)^\s*href:\s*upgrading\.md\s*$') {
    throw "docs/site/toc.yml does not include upgrading.md"
}

Write-Host "OK: $($nupkgs.Count) packages carry icon.png, README.md, MIT and tags; API index, dependency versions and sample/upgrade links match packed artifacts"
