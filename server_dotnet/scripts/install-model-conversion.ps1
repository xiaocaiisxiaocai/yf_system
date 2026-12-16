<#
.SYNOPSIS
Installs the 3D preview converter's runtime next to a built or published API: npm dependencies (occt-import-js), a private
node.exe and a smoke test. Called by restart-dev.ps1 and publish-iis.ps1; the .NET build never runs npm.

.DESCRIPTION
-Target is the API output's ModelConversion folder (convert.cjs, package.json and package-lock.json are already there).
The installed result is cached by the lock file's hash under .artifacts\cache\model-conversion so a restart does not
download or unpack the ~100 MB again.
#>
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Target)

$ErrorActionPreference = 'Stop'
$scriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Split-Path -Parent (Split-Path -Parent $scriptRoot)
$Target = [IO.Path]::GetFullPath($Target)
foreach ($name in 'convert.cjs', 'package.json', 'package-lock.json') {
    if (!(Test-Path -LiteralPath (Join-Path $Target $name) -PathType Leaf)) { throw "$name is missing from $Target." }
}

$lockHash = (Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $Target 'package-lock.json')).Hash.Substring(0, 16)
$cacheRoot = Join-Path $repoRoot ".artifacts\cache\model-conversion\$lockHash"
$cachedModules = Join-Path $cacheRoot 'node_modules'
$cachedNode = Join-Path $cacheRoot 'node.exe'

function Invoke-Npm([string[]]$Arguments, [string]$WorkingDirectory) {
    Push-Location $WorkingDirectory
    try {
        & npm @Arguments
        if ($LASTEXITCODE -ne 0) { throw "npm $($Arguments -join ' ') exited with code $LASTEXITCODE." }
    } finally { Pop-Location }
}

if (!(Test-Path -LiteralPath $cachedNode -PathType Leaf)) {
    $work = Join-Path $cacheRoot 'work'
    if (Test-Path -LiteralPath $cacheRoot) { Remove-Item -LiteralPath $cacheRoot -Recurse -Force }
    New-Item -ItemType Directory -Path $work | Out-Null
    Copy-Item -LiteralPath (Join-Path $Target 'package.json'), (Join-Path $Target 'package-lock.json') -Destination $work
    # --ignore-scripts: no package may run code at install time. Only what the converter needs at run time is kept.
    Invoke-Npm @('ci', '--omit=dev', '--ignore-scripts', '--no-audit', '--no-fund') $work
    $modules = Join-Path $work 'node_modules'
    $nodeSource = Join-Path $modules 'node-win-x64\bin\node.exe'
    if (!(Test-Path -LiteralPath $nodeSource -PathType Leaf)) { throw 'node-win-x64 did not install node.exe (is this a win-x64 machine?).' }
    Move-Item -LiteralPath $nodeSource -Destination $cachedNode
    Remove-Item -LiteralPath (Join-Path $modules 'node-win-x64'), (Join-Path $modules '.bin') -Recurse -Force
    $occt = Join-Path $modules 'occt-import-js'
    foreach ($extra in 'examples', 'test', 'occt-import-js', '.github', 'CMakeLists.txt', '.gitmodules') {
        $path = Join-Path $occt $extra
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force }
    }
    Move-Item -LiteralPath $modules -Destination $cachedModules
    Remove-Item -LiteralPath $work -Recurse -Force
}

$targetModules = Join-Path $Target 'node_modules'
if (Test-Path -LiteralPath $targetModules) { Remove-Item -LiteralPath $targetModules -Recurse -Force }
Copy-Item -LiteralPath $cachedModules -Destination $targetModules -Recurse
Copy-Item -LiteralPath $cachedNode -Destination (Join-Path $Target 'node.exe') -Force

# Smoke test: the converter must turn a one-triangle ASCII STL into a mesh using the node.exe that will run in production.
$scratch = Join-Path ([IO.Path]::GetTempPath()) ("yf-model-smoke-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $scratch | Out-Null
try {
    $stl = Join-Path $scratch 'triangle.stl'
    [IO.File]::WriteAllText($stl, "solid t`nfacet normal 0 0 1`nouter loop`nvertex 0 0 0`nvertex 1 0 0`nvertex 0 1 0`nendloop`nendfacet`nendsolid t`n")
    $mesh = Join-Path $scratch 'out.mesh'
    & (Join-Path $Target 'node.exe') (Join-Path $Target 'convert.cjs') $stl 'stl' $mesh
    if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $mesh -PathType Leaf)) {
        throw "The 3D model converter smoke test failed (exit code $LASTEXITCODE)."
    }
} finally { Remove-Item -LiteralPath $scratch -Recurse -Force -ErrorAction SilentlyContinue }
Write-Host "3D model converter ready in $Target"
