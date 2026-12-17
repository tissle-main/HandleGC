# Builds mimalloc.dll for the comparison measurement (HandleGC.Stress --measure compare).
# Clones a pinned release of https://github.com/microsoft/mimalloc into bench/mimalloc/src and compiles it with
# the MSVC compiler of Visual Studio (Build Tools with the C++ workload). Both folders are ignored by git.
param(
    [string]$Version = 'v3.7.2'
)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$source = Join-Path $root 'src'
$output = Join-Path $root 'bin'

if(-not (Test-Path $source))
{
    # git writes warnings to stderr (an annotated tag is "not a commit"): only the exit code tells a failure
    $ErrorActionPreference = 'Continue'
    git clone --quiet --depth 1 --branch $Version https://github.com/microsoft/mimalloc.git $source 2>&1 | Out-Null
    $ErrorActionPreference = 'Stop'
    if($LASTEXITCODE -ne 0) { throw 'git clone failed' }
}

$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if(-not $vs) { throw 'Visual Studio with the C++ tools is not installed' }
$vcvars = Join-Path $vs 'VC\Auxiliary\Build\vcvars64.bat'

New-Item -ItemType Directory -Force $output | Out-Null
# src/static.c includes every source file of the library. MI_SHARED_LIB + MI_SHARED_LIB_EXPORT export the mi_* API,
# MI_WIN_NOREDIRECT: no malloc override (mimalloc-redirect.dll), the measurement calls mi_malloc/mi_free directly
$command = "`"$vcvars`" >nul && cl /nologo /O2 /DNDEBUG /DMI_SHARED_LIB /DMI_SHARED_LIB_EXPORT /DMI_WIN_NOREDIRECT=1 /I`"$source\include`" " +
    "`"$source\src\static.c`" /LD /Fe:`"$output\mimalloc.dll`" /Fo:`"$output\\`" /link advapi32.lib bcrypt.lib psapi.lib"
# vcvars64.bat calls vswhere.exe itself and writes notes to stderr
$env:PATH = "$(Split-Path $vswhere);$env:PATH"
$ErrorActionPreference = 'Continue'
cmd /c $command 2>&1 | Where-Object { $_ -match 'error|warning' } | ForEach-Object { "$_" }
$ErrorActionPreference = 'Stop'
if($LASTEXITCODE -ne 0) { throw 'Build failed' }
Write-Output "Built $output\mimalloc.dll ($Version)"
