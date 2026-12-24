# Adds a tiny mod-loader hook to GamesByMalcs.Melvor2.dll (Melvor Idle 2).
#
#   pwsh -File patch.ps1            # patch (safe to re-run; also re-run after every game update)
#   pwsh -File patch.ps1 -Restore   # put the original DLL back
#
# What the patch does: it adds one static method to GamesByMalcs.Melvor2.Main and calls it at the
# start of Main._Ready(). That method loads "<game>\Mods\ModLoader.dll" into the game's own
# AssemblyLoadContext and calls MelvorModLoader.Loader.Init(main). If the file is missing, or anything
# throws, it does nothing and the game starts normally. The original DLL is kept as *.dll.orig.

param([switch]$Restore, [string]$DllPath)

$ErrorActionPreference = 'Stop'
$GameRoot = Split-Path $PSScriptRoot -Parent
$Dll      = if ($DllPath) { $DllPath } else { Join-Path $GameRoot 'data_GamesByMalcs.Melvor2_windows_x86_64\GamesByMalcs.Melvor2.dll' }
$Backup   = "$Dll.orig"
$HookName = '__MelvorModLoaderBoot'

if (-not $DllPath -and (Get-Process -Name 'Melvor2' -ErrorAction SilentlyContinue)) { throw 'Close Melvor Idle 2 first.' }
if (-not (Test-Path $Dll)) { throw "Not found: $Dll" }

# Mono.Cecil (MIT) is fetched from NuGet on first use and checked against a pinned hash.
$Cecil = Join-Path $PSScriptRoot 'tools\Mono.Cecil.dll'
$CecilSha256 = '831DCA77470D85CB6FFBEA3072DAA7A3DF5B7C9FCFD9C3F43674A9BE99D4BFCF' # Mono.Cecil 0.11.6, lib/netstandard2.0
if (-not (Test-Path $Cecil)) {
    Write-Host 'Downloading Mono.Cecil 0.11.6 from nuget.org...'
    New-Item -ItemType Directory -Force (Split-Path $Cecil) | Out-Null
    $pkg = Join-Path ([IO.Path]::GetTempPath()) 'mono.cecil.0.11.6.nupkg'
    Invoke-WebRequest 'https://www.nuget.org/api/v2/package/Mono.Cecil/0.11.6' -OutFile $pkg
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($pkg)
    try { [IO.Compression.ZipFileExtensions]::ExtractToFile($zip.GetEntry('lib/netstandard2.0/Mono.Cecil.dll'), $Cecil, $true) }
    finally { $zip.Dispose(); Remove-Item $pkg -ErrorAction SilentlyContinue }
}
if ((Get-FileHash $Cecil -Algorithm SHA256).Hash -ne $CecilSha256) {
    Remove-Item $Cecil
    throw 'Mono.Cecil.dll did not match the expected hash; deleted it. Run patch.ps1 again.'
}
Add-Type -Path $Cecil

function Test-Patched([string]$path) {
    $asm = [Mono.Cecil.AssemblyDefinition]::ReadAssembly($path)
    try {
        $main = $asm.MainModule.GetType('GamesByMalcs.Melvor2.Main')
        return [bool]($main.Methods | Where-Object Name -eq $HookName)
    } finally { $asm.Dispose() }
}

if ($Restore) {
    if (-not (Test-Path $Backup)) { throw "No backup found at $Backup" }
    Copy-Item $Backup $Dll -Force
    Write-Host 'Original game DLL restored.' -ForegroundColor Green
    return
}

# Keep a pristine copy. If the current DLL is unpatched it is the newest original (e.g. after a game
# update), so refresh the backup from it.
if (-not (Test-Patched $Dll)) {
    Copy-Item $Dll $Backup -Force
    Write-Host "Backed up original to $(Split-Path $Backup -Leaf)"
} elseif (-not (Test-Path $Backup)) {
    throw 'DLL is already patched but no backup exists; verify game files in Steam and run again.'
}

$resolver = [Mono.Cecil.DefaultAssemblyResolver]::new()
$resolver.AddSearchDirectory((Split-Path $Dll))
$rp = [Mono.Cecil.ReaderParameters]::new()
$rp.AssemblyResolver = $resolver
$rp.InMemory = $true
$asm = [Mono.Cecil.AssemblyDefinition]::ReadAssembly($Backup, $rp)
$mod = $asm.MainModule
$main = $mod.GetType('GamesByMalcs.Melvor2.Main')
if (-not $main) { throw 'Main type not found; the game changed too much for this patcher.' }
$ready = $main.Methods | Where-Object { $_.Name -eq '_Ready' -and $_.Parameters.Count -eq 0 } | Select-Object -First 1
if (-not $ready) { throw 'Main._Ready not found.' }

# --- references -------------------------------------------------------------------------------
function Find-AsmRef([string]$name) {
    $r = $mod.AssemblyReferences | Where-Object Name -eq $name | Select-Object -First 1
    if (-not $r) { throw "Game no longer references $name" }
    return $r
}
$sysRuntime = Find-AsmRef 'System.Runtime'
$coreLib    = Find-AsmRef 'System.Private.CoreLib'
$sysConsole = Find-AsmRef 'System.Console'

function TRef([string]$ns, [string]$name, $scope) { [Mono.Cecil.TypeReference]::new($ns, $name, $mod, $scope) }
$T = @{
    Environment = TRef 'System' 'Environment' $sysRuntime
    Path        = TRef 'System.IO' 'Path' $sysRuntime
    File        = TRef 'System.IO' 'File' $sysRuntime
    Type        = TRef 'System' 'Type' $sysRuntime
    RTH         = TRef 'System' 'RuntimeTypeHandle' $sysRuntime
    Assembly    = TRef 'System.Reflection' 'Assembly' $sysRuntime
    MethodBase  = TRef 'System.Reflection' 'MethodBase' $sysRuntime
    MethodInfo  = TRef 'System.Reflection' 'MethodInfo' $sysRuntime
    Exception   = TRef 'System' 'Exception' $sysRuntime
    Console     = TRef 'System' 'Console' $sysConsole
    ALC         = TRef 'System.Runtime.Loader' 'AssemblyLoadContext' $coreLib
}
$T.RTH.IsValueType = $true
$ts = $mod.TypeSystem

function MRef($declType, [string]$name, $ret, [bool]$instance, [object[]]$params) {
    $m = [Mono.Cecil.MethodReference]::new($name, $ret, $declType)
    $m.HasThis = $instance
    foreach ($p in $params) { $m.Parameters.Add([Mono.Cecil.ParameterDefinition]::new($p)) }
    return $mod.ImportReference($m)
}
$objArr = [Mono.Cecil.ArrayType]::new($ts.Object)
$M = @{
    ProcessPath   = MRef $T.Environment 'get_ProcessPath' $ts.String $false @()
    GetDirName    = MRef $T.Path 'GetDirectoryName' $ts.String $false @($ts.String)
    Combine3      = MRef $T.Path 'Combine' $ts.String $false @($ts.String, $ts.String, $ts.String)
    Exists        = MRef $T.File 'Exists' $ts.Boolean $false @($ts.String)
    FromHandle    = MRef $T.Type 'GetTypeFromHandle' $T.Type $false @($T.RTH)
    GetAssembly   = MRef $T.Type 'get_Assembly' $T.Assembly $true @()
    GetContext    = MRef $T.ALC 'GetLoadContext' $T.ALC $false @($T.Assembly)
    LoadFromPath  = MRef $T.ALC 'LoadFromAssemblyPath' $T.Assembly $true @($ts.String)
    AsmGetType    = MRef $T.Assembly 'GetType' $T.Type $true @($ts.String, $ts.Boolean)
    GetMethod     = MRef $T.Type 'GetMethod' $T.MethodInfo $true @($ts.String)
    Invoke        = MRef $T.MethodBase 'Invoke' $ts.Object $true @($ts.Object, $objArr)
    WriteLine     = MRef $T.Console 'WriteLine' $ts.Void $false @($ts.Object)
}

# --- static void __MelvorModLoaderBoot(object main) ---------------------------------------------
$attrs = [Mono.Cecil.MethodAttributes]::Private -bor [Mono.Cecil.MethodAttributes]::Static -bor [Mono.Cecil.MethodAttributes]::HideBySig
$boot = [Mono.Cecil.MethodDefinition]::new($HookName, $attrs, $ts.Void)
$boot.Parameters.Add([Mono.Cecil.ParameterDefinition]::new('main', [Mono.Cecil.ParameterAttributes]::None, $ts.Object))
$boot.Body.InitLocals = $true
$boot.Body.Variables.Add([Mono.Cecil.Cil.VariableDefinition]::new($ts.String))
$il = $boot.Body.GetILProcessor()
$Op = [Mono.Cecil.Cil.OpCodes]

$ret = $il.Create($Op::Ret)
$tryStart = $il.Create($Op::Call, $M.ProcessPath)
$leaveTry = $il.Create($Op::Leave, $ret)

$il.Append($tryStart)                                   # Environment.ProcessPath
$il.Append($il.Create($Op::Call, $M.GetDirName))        # Path.GetDirectoryName(..)
$il.Append($il.Create($Op::Ldstr, 'Mods'))
$il.Append($il.Create($Op::Ldstr, 'ModLoader.dll'))
$il.Append($il.Create($Op::Call, $M.Combine3))
$il.Append($il.Create($Op::Stloc_0))
$il.Append($il.Create($Op::Ldloc_0))
$il.Append($il.Create($Op::Call, $M.Exists))
$il.Append($il.Create($Op::Brfalse, $leaveTry))         # no loader -> do nothing
$il.Append($il.Create($Op::Ldtoken, $main))
$il.Append($il.Create($Op::Call, $M.FromHandle))
$il.Append($il.Create($Op::Callvirt, $M.GetAssembly))
$il.Append($il.Create($Op::Call, $M.GetContext))        # ALC of the game assembly
$il.Append($il.Create($Op::Ldloc_0))
$il.Append($il.Create($Op::Callvirt, $M.LoadFromPath))
$il.Append($il.Create($Op::Ldstr, 'MelvorModLoader.Loader'))
$il.Append($il.Create($Op::Ldc_I4_1))
$il.Append($il.Create($Op::Callvirt, $M.AsmGetType))
$il.Append($il.Create($Op::Ldstr, 'Init'))
$il.Append($il.Create($Op::Callvirt, $M.GetMethod))
$il.Append($il.Create($Op::Ldnull))
$il.Append($il.Create($Op::Ldc_I4_1))
$il.Append($il.Create($Op::Newarr, $ts.Object))
$il.Append($il.Create($Op::Dup))
$il.Append($il.Create($Op::Ldc_I4_0))
$il.Append($il.Create($Op::Ldarg_0))
$il.Append($il.Create($Op::Stelem_Ref))
$il.Append($il.Create($Op::Callvirt, $M.Invoke))
$il.Append($il.Create($Op::Pop))
$il.Append($leaveTry)
$catchStart = $il.Create($Op::Call, $M.WriteLine)       # Console.WriteLine(exception)
$il.Append($catchStart)
$il.Append($il.Create($Op::Leave, $ret))
$il.Append($ret)

$handler = [Mono.Cecil.Cil.ExceptionHandler]::new([Mono.Cecil.Cil.ExceptionHandlerType]::Catch)
$handler.TryStart = $tryStart
$handler.TryEnd = $catchStart
$handler.HandlerStart = $catchStart
$handler.HandlerEnd = $ret
$handler.CatchType = $mod.ImportReference($T.Exception)
$boot.Body.ExceptionHandlers.Add($handler)
$main.Methods.Add($boot)

# --- call it first thing in Main._Ready() ----------------------------------------------------------
$rip = $ready.Body.GetILProcessor()
$first = $ready.Body.Instructions[0]
$rip.InsertBefore($first, $rip.Create($Op::Ldarg_0))
$rip.InsertBefore($first, $rip.Create($Op::Call, $boot))

$asm.Write($Dll)
$asm.Dispose()
Write-Host 'Patched GamesByMalcs.Melvor2.dll (mod loader hook installed).' -ForegroundColor Green
