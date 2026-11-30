param(
    [Parameter(Mandatory=$true)][string]$Executable,
    [Parameter(Mandatory=$true)][string]$ResultDirectory
)
$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path -LiteralPath $Executable).Path
$result = [IO.Path]::GetFullPath($ResultDirectory)
if (Test-Path -LiteralPath $result) { throw 'Use a new desktop test directory.' }

# The verification host is framework-dependent and is launched directly here, so
# it needs DOTNET_ROOT. Derive it from the resolved dotnet executable and restore
# the previous value afterwards.
function Get-DotNetRootFromPath {
    $command = Get-Command dotnet -ErrorAction SilentlyContinue
    if (!$command -or !$command.Source) { return $null }
    $root = Split-Path -Parent $command.Source
    if (!(Test-Path -LiteralPath (Join-Path $root 'shared'))) { return $null }
    return $root
}

$config = Join-Path $PSScriptRoot 'NuGet.Config'
$appTestProj = Join-Path $PSScriptRoot 'Tests\FileDock.Verification\FileDock.Verification.csproj'
$runnerDir = Join-Path ([IO.Path]::GetDirectoryName($result)) ([IO.Path]::GetFileName($result) + '-runner')
if (Test-Path -LiteralPath $runnerDir) { Remove-Item -LiteralPath $runnerDir -Recurse -Force }
& dotnet restore $appTestProj -r win-x64 --configfile $config
if ($LASTEXITCODE -ne 0) { throw 'Desktop verification restore failed.' }
& dotnet build $appTestProj -c Release -r win-x64 --no-restore --self-contained false -o $runnerDir -p:UseSharedCompilation=false
if ($LASTEXITCODE -ne 0) { throw 'Desktop verification build failed.' }
$runner = Join-Path $runnerDir 'FileDock.Verification.exe'

# Requires an unlocked interactive desktop. Uses isolated settings and singleton
# names, and restores the cursor/focus after its external fixture closes.
$cancel = [Threading.EventWaitHandle]::new($false,[Threading.EventResetMode]::AutoReset,'Local\FileDockDemo.DesktopTest.Cancel')
$previousReleaseExe = $env:FILEDOCK_RELEASE_EXE
$previousDotNetRoot = $env:DOTNET_ROOT
$env:FILEDOCK_RELEASE_EXE = $exe
if (!$env:DOTNET_ROOT) { $env:DOTNET_ROOT = Get-DotNetRootFromPath }
$process = Start-Process -FilePath $runner -ArgumentList @('--desktop-test', ('"' + $result + '"')) -WindowStyle Hidden -PassThru
try {
    if (!$process.WaitForExit(180000)) {
        [void]$cancel.Set()
        if (!$process.WaitForExit(15000)) { throw 'Desktop test did not finish recovery; process was left running to preserve recovery state.' }
        throw 'Interactive desktop test timed out and requested window recovery.'
    }
    if ($process.ExitCode -ne 0) { throw "Interactive desktop test failed. Inspect $result/failure.txt." }
    $report = Join-Path $result 'desktop-verification.txt'
    $checks = @(Get-Content -LiteralPath $report | Where-Object { $_ -like 'PASS:*' })
    if ($checks.Count -lt 71) { throw 'Interactive desktop test did not finish its scenarios.' }
    Write-Host "Interactive desktop: $($checks.Count) checks passed using production mouse/window hooks. See report for real-client passes/skips. Drag/capture checks remain separate."
    Get-Content -LiteralPath $report | Where-Object { $_ -like 'SKIP:*' } | Write-Host
} finally {
    $env:FILEDOCK_RELEASE_EXE = $previousReleaseExe
    $env:DOTNET_ROOT = $previousDotNetRoot
    $process.Dispose()
    $cancel.Dispose()
}
