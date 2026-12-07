<#
.SYNOPSIS
  Copies the TS3Co-Op repo to a new folder and restructures the copy into the
  planned layout. The original folder is never modified.

.USAGE
  powershell -ExecutionPolicy Bypass -File .\Restructure-TS3CoOp.ps1
  (optional) -Source "<repo path>" -Destination "<new folder>"

  If the destination already exists the script stops; delete or rename it
  yourself and run again.
#>
param(
    [string]$Source      = "C:\Users\Sven\Desktop\Sims 3 Co-Op\TS3Co-Op",
    [string]$Destination = "C:\Users\Sven\Desktop\Sims 3 Co-Op\TS3Co-Op-restructured",
    [string]$GameBin     = "D:\Steam\steamapps\common\The Sims 3\Game\Bin"
)

$ErrorActionPreference = 'Stop'
$utf8 = New-Object System.Text.UTF8Encoding($false)
function Write-File([string]$Path, [string]$Text) {
    $dir = Split-Path $Path -Parent
    if ($dir -and -not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir | Out-Null }
    [System.IO.File]::WriteAllText($Path, $Text.Replace("`r`n", "`n").Replace("`n", "`r`n"), $utf8)
}
function Step([string]$m) { Write-Host "==> $m" -ForegroundColor Cyan }

# --- Sanity checks -----------------------------------------------------------
if (-not (Test-Path $Source)) { throw "Source not found: $Source" }
if (Test-Path $Destination) { throw "Destination already exists: $Destination  (remove or rename it, then rerun)" }
$oldProjDir = Join-Path $Source 'TS3CoOp'
if (-not (Test-Path (Join-Path $oldProjDir 'TS3CoOp.csproj'))) {
    throw "Expected $oldProjDir\TS3CoOp.csproj - has the layout already been changed?"
}

# --- 1. Copy everything (including .git) except build output -----------------
Step "Copying repo to $Destination (skipping bin, obj, .vs)"
robocopy $Source $Destination /E /XD bin obj .vs /NFL /NDL /NJH /NJS /NP | Out-Null
if ($LASTEXITCODE -ge 8) { throw "robocopy failed with exit code $LASTEXITCODE" }
$global:LASTEXITCODE = 0

$D = $Destination

# --- 2. Move the mod project to src\TS3CoOp.Mod --------------------------------
Step "Moving TS3CoOp -> src\TS3CoOp.Mod"
New-Item -ItemType Directory -Path (Join-Path $D 'src') | Out-Null
Move-Item (Join-Path $D 'TS3CoOp') (Join-Path $D 'src\TS3CoOp.Mod')
$modDir = Join-Path $D 'src\TS3CoOp.Mod'
Rename-Item (Join-Path $modDir 'TS3CoOp.csproj') 'TS3CoOp.Mod.csproj'
$csproj = Join-Path $modDir 'TS3CoOp.Mod.csproj'

# Tuning XML into Tuning\
$tuningSrc = Join-Path $modDir 'TS3CoOp.Instantiator.xml'
if (Test-Path $tuningSrc) {
    New-Item -ItemType Directory -Path (Join-Path $modDir 'Tuning') | Out-Null
    Move-Item $tuningSrc (Join-Path $modDir 'Tuning\TS3CoOp.Instantiator.xml')
}

# --- 3. Fix the .csproj (reference paths, Copy Local, tuning path) ------------
Step "Updating TS3CoOp.Mod.csproj"
[xml]$proj = Get-Content $csproj -Raw
$nsUri = $proj.DocumentElement.NamespaceURI
$ns = New-Object System.Xml.XmlNamespaceManager($proj.NameTable)
if ($nsUri) { $ns.AddNamespace('m', $nsUri); $p = 'm:' } else { $p = '' }

foreach ($ref in $proj.SelectNodes("//${p}Reference", $ns)) {
    $hint = $ref.SelectSingleNode("${p}HintPath", $ns)
    if ($null -eq $hint) { continue }
    if ($hint.InnerText -match '[\\/]ref[\\/]') {
        # Point every game DLL at the shared ref folder via Directory.Build.props
        $hint.InnerText = '$(TS3RefDir)' + [System.IO.Path]::GetFileName($hint.InnerText)
    }
    $priv = $ref.SelectSingleNode("${p}Private", $ns)
    if ($null -eq $priv) {
        $priv = $proj.CreateElement('Private', $nsUri)
        [void]$ref.AppendChild($priv)
    }
    $priv.InnerText = 'False'   # Copy Local = False: keep EA DLLs out of bin\
}
foreach ($node in $proj.SelectNodes("//*[@Include='TS3CoOp.Instantiator.xml']", $ns)) {
    $node.SetAttribute('Include', 'Tuning\TS3CoOp.Instantiator.xml')
}
$proj.Save($csproj)

# --- 4. Point the solution at the new project path ----------------------------
Step "Updating TS3CoOp.slnx"
$slnx = Join-Path $D 'TS3CoOp.slnx'
$text = Get-Content $slnx -Raw
$text = $text -replace 'TS3CoOp[\\/]TS3CoOp\.csproj', 'src/TS3CoOp.Mod/TS3CoOp.Mod.csproj'
Write-File $slnx $text

# --- 5. Placeholder folders for what comes next -------------------------------
Step "Creating placeholder folders"
foreach ($f in 'src\TS3CoOp.Shared','src\TS3CoOp.Bridge','src\TS3CoOp.Server',
               'tools\TS3CoOp.Packer','tests\TS3CoOp.Tests') {
    Write-File (Join-Path $D "$f\.gitkeep") ''
}

# --- 6. Shared build settings and per-machine paths ---------------------------
Step "Writing Directory.Build.props, Local.props.example and Local.props"
Write-File (Join-Path $D 'Directory.Build.props') @'
<Project>
  <!-- Shared settings for every project in the repo. -->
  <PropertyGroup>
    <TS3CoOpRoot>$(MSBuildThisFileDirectory)</TS3CoOpRoot>
    <TS3RefDir>$(TS3CoOpRoot)ref\</TS3RefDir>
  </PropertyGroup>

  <!-- Per-machine paths (game folder, Mods folder). Not committed. -->
  <Import Project="$(MSBuildThisFileDirectory)Local.props"
          Condition="Exists('$(MSBuildThisFileDirectory)Local.props')" />
</Project>
'@

$localTemplate = @'
<Project>
  <!-- Copy this file to Local.props and adjust the paths for your machine. -->
  <PropertyGroup>
    <TS3GameBin>__GAMEBIN__</TS3GameBin>
    <TS3ModsPackages>__MODS__</TS3ModsPackages>
  </PropertyGroup>
</Project>
'@
$docs = [Environment]::GetFolderPath('MyDocuments')
$mods = Join-Path $docs 'Electronic Arts\The Sims 3\Mods\Packages'
Write-File (Join-Path $D 'Local.props.example') ($localTemplate.Replace('__GAMEBIN__','C:\Path\To\The Sims 3\Game\Bin').Replace('__MODS__','C:\Users\You\Documents\Electronic Arts\The Sims 3\Mods\Packages'))
Write-File (Join-Path $D 'Local.props')         ($localTemplate.Replace('__GAMEBIN__',$GameBin).Replace('__MODS__',$mods))

# --- 7. .gitattributes, docs, ref README --------------------------------------
Step "Writing .gitattributes, docs\README.md, ref\README.md"
Write-File (Join-Path $D '.gitattributes') @'
# Normalise line endings so Windows and Linux contributors don't fight
* text=auto
*.sh   text eol=lf
*.ps1  text eol=crlf
*.dll  binary
*.package binary
'@

Write-File (Join-Path $D 'docs\README.md') @'
# TS3Co-Op docs

Architecture, protocol and setup notes live here.
'@

Write-File (Join-Path $D 'ref\README.md') @'
# ref/

This folder holds The Sims 3's own script assemblies, which the mod compiles
against. They are EA's copyrighted files, so they are **never committed**;
extract them from your own game install with S3PE.

From `Game\Bin` in your TS3 install, open each package in S3PE, select the
`S3SA` entries and export the assembly (Grid > Assembly > Export):

| Package            | Assemblies                                                               |
|--------------------|--------------------------------------------------------------------------|
| `simcore.package`  | `mscorlib.dll`, `System.dll`, `System.Xml.dll`                           |
| `scripts.package`  | `ScriptCore.dll`, `SimIFace.dll`, `Sims3Metadata.dll`                    |
| `gameplay.package` | `Sims3GameplaySystems.dll`, `Sims3GameplayObjects.dll`, `Sims3StoreObjects.dll`, `UI.dll` |

Put all ten DLLs directly in this folder.
'@

# --- Done ---------------------------------------------------------------------
Write-Host ""
Write-Host "Done. New layout is in:" -ForegroundColor Green
Write-Host "  $Destination"
Write-Host ""
Write-Host "Next:"
Write-Host "  1. Update .gitignore (Local.props, ref/* + !ref/README.md)."
Write-Host "  2. Open TS3CoOp.slnx from the new folder and Build Solution."
Write-Host "  3. Check bin\Debug only contains TS3CoOp.dll/.pdb (no EA DLLs)."
Write-Host "  4. If all good, swap the folders yourself; the original is untouched."
