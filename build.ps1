# Builds ModLoader.dll and ActionQueue.dll into "<game>\Mods".
# Needs no .NET SDK: it uses the Roslyn compiler that ships with PowerShell 7 and compiles
# against the exact runtime/game assemblies bundled with Melvor Idle 2.
#
#   pwsh -File build.ps1
#   pwsh -File build.ps1 -OutDir <folder>   # build elsewhere (e.g. while the game has the DLLs locked)
#   pwsh -File build.ps1 -NoLaunch          # install without starting the game
#
# After installing into "<game>\Mods" it starts the game through Steam (not with -OutDir).

param([string]$OutDir, [switch]$NoLaunch)

$ErrorActionPreference = 'Stop'
$GameRoot = Split-Path $PSScriptRoot -Parent
$DataDir  = Join-Path $GameRoot 'data_GamesByMalcs.Melvor2_windows_x86_64'
$ModsDir  = if ($OutDir) { $OutDir } else { Join-Path $GameRoot 'Mods' }

if (-not (Test-Path (Join-Path $DataDir 'GamesByMalcs.Melvor2.dll'))) { throw "Game assemblies not found in $DataDir" }
if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'Run this with PowerShell 7+ (pwsh).' }

$pwshDir = Split-Path ([System.Management.Automation.PSObject].Assembly.Location)
Add-Type -Path (Join-Path $pwshDir 'Microsoft.CodeAnalysis.dll'), (Join-Path $pwshDir 'Microsoft.CodeAnalysis.CSharp.dll') -ErrorAction SilentlyContinue

function Get-ManagedReferences([string[]]$dirs) {
    $list = [System.Collections.Generic.List[Microsoft.CodeAnalysis.MetadataReference]]::new()
    foreach ($d in $dirs) {
        foreach ($f in Get-ChildItem $d -Filter *.dll) {
            try {
                $fs = [IO.File]::OpenRead($f.FullName)
                $pe = [System.Reflection.PortableExecutable.PEReader]::new($fs)
                $managed = $pe.HasMetadata
                $pe.Dispose(); $fs.Dispose()
                if ($managed) { $list.Add([Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($f.FullName)) }
            } catch { }
        }
    }
    return ,$list
}

function Invoke-Compile([string]$name, [string]$srcDir, [string]$outFile, $refs) {
    $parse = [Microsoft.CodeAnalysis.CSharp.CSharpParseOptions]::new([Microsoft.CodeAnalysis.CSharp.LanguageVersion]::Latest)
    $trees = [System.Collections.Generic.List[Microsoft.CodeAnalysis.SyntaxTree]]::new()
    foreach ($f in Get-ChildItem $srcDir -Filter *.cs -Recurse) {
        $trees.Add([Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText($f.FullName), $parse, $f.FullName, [Text.Encoding]::UTF8))
    }
    $opts = [Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions]::new([Microsoft.CodeAnalysis.OutputKind]::DynamicallyLinkedLibrary).
        WithNullableContextOptions([Microsoft.CodeAnalysis.NullableContextOptions]::Enable).
        WithOptimizationLevel([Microsoft.CodeAnalysis.OptimizationLevel]::Release)
    $comp = [Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create($name, $trees, $refs, $opts)
    $ms = [IO.MemoryStream]::new()
    $result = $comp.Emit($ms)
    $diag = $result.Diagnostics | Where-Object { $_.Severity -ge [Microsoft.CodeAnalysis.DiagnosticSeverity]::Warning }
    foreach ($d in $diag) {
        $color = if ($d.Severity -eq [Microsoft.CodeAnalysis.DiagnosticSeverity]::Error) { 'Red' } else { 'DarkYellow' }
        Write-Host $d.ToString() -ForegroundColor $color
    }
    if (-not $result.Success) { throw "$name failed to compile." }
    New-Item -ItemType Directory -Force (Split-Path $outFile) | Out-Null
    try { [IO.File]::WriteAllBytes($outFile, $ms.ToArray()) }
    catch [System.IO.IOException] { throw "Can't overwrite $outFile; it's in use. Close Melvor Idle 2 and build again." }
    Write-Host "Built $outFile" -ForegroundColor Green
}

$refs = Get-ManagedReferences @($DataDir)

$loaderOut = Join-Path $ModsDir 'ModLoader.dll'
Invoke-Compile 'MelvorModLoader' (Join-Path $PSScriptRoot 'ModLoader') $loaderOut $refs

Invoke-Compile 'ActionQueue' (Join-Path $PSScriptRoot 'ActionQueue') (Join-Path $ModsDir 'ActionQueue\ActionQueue.dll') $refs

if (-not $OutDir -and -not $NoLaunch) {
    # Through Steam, so the game gets its Steam login (cloud saves, achievements) as usual.
    Write-Host 'Starting Melvor Idle 2...' -ForegroundColor Green
    Start-Process 'steam://rungameid/3218350'
}
