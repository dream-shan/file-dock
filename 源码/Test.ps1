param(
    [Parameter(Mandatory=$true)][string]$Executable,
    [Parameter(Mandatory=$true)][string]$ResultDirectory
)
$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path -LiteralPath $Executable).Path
$result = [IO.Path]::GetFullPath($ResultDirectory)
if (Test-Path -LiteralPath $result) { throw 'Use a new test directory; existing data will not be overwritten.' }
New-Item -ItemType Directory -Path $result | Out-Null

# The verification host is framework-dependent, so it needs DOTNET_ROOT when it
# is launched directly instead of through the dotnet muxer. Derive it from the
# resolved dotnet executable and put it back afterwards.
function Get-DotNetRootFromPath {
    $command = Get-Command dotnet -ErrorAction SilentlyContinue
    if (!$command -or !$command.Source) { return $null }
    $root = Split-Path -Parent $command.Source
    # A shim (scoop/chocolatey) sits next to no runtime layout, so only accept a
    # directory that actually carries a shared framework.
    if (!(Test-Path -LiteralPath (Join-Path $root 'shared'))) { return $null }
    return $root
}

function Assert-PublishedExecutable([string]$Path) {
    if (!(Test-Path -LiteralPath $Path -PathType Leaf)) { throw "Published executable is missing: $Path" }
    $file = Get-Item -LiteralPath $Path
    if ($file.Length -lt 64KB) { throw "Published executable looks truncated ($($file.Length) bytes): $Path" }
    $header = [byte[]]::new(2)
    $stream = [IO.File]::OpenRead($Path)
    try { [void]$stream.Read($header, 0, 2) } finally { $stream.Dispose() }
    if ($header[0] -ne 0x4D -or $header[1] -ne 0x5A) { throw "Published executable is not a Windows PE image: $Path" }
    $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($Path)
    if ($info.ProductName -and $info.ProductName -notmatch '(?i)file\s*-?\s*dock|文件坞') {
        throw "Published executable reports unexpected product name '$($info.ProductName)'."
    }
    Write-Host "Published executable smoke check passed: version $($info.FileVersion), $([Math]::Round($file.Length / 1MB, 1)) MB."
}

Assert-PublishedExecutable $exe

$service = Join-Path (Split-Path $exe -Parent) 'TemperatureService\FileDockTemperature.exe'
if (!(Test-Path -LiteralPath $service)) { throw 'Temperature service executable is missing.' }

$config = Join-Path $PSScriptRoot 'NuGet.Config'
$svcTestProj = Join-Path $PSScriptRoot 'Tests\FileDockTemperature.Verification\FileDockTemperature.Verification.csproj'
$appTestProj = Join-Path $PSScriptRoot 'Tests\FileDock.Verification\FileDock.Verification.csproj'
$svcRunnerDir = Join-Path $result 'runner\temperature'
$appRunnerDir = Join-Path $result 'runner\app'

# Both verification projects restore unconditionally and then build with
# --no-restore: reusing a stale project.assets.json silently built against an
# older package graph.
& dotnet restore $svcTestProj --configfile $config
if ($LASTEXITCODE -ne 0) { throw 'Temperature verification restore failed.' }
& dotnet build $svcTestProj -c Release --no-restore -o $svcRunnerDir -p:UseSharedCompilation=false
if ($LASTEXITCODE -ne 0) { throw 'Temperature verification build failed.' }

& dotnet restore $appTestProj -r win-x64 --configfile $config
if ($LASTEXITCODE -ne 0) { throw 'Application verification restore failed.' }
& dotnet build $appTestProj -c Release -r win-x64 --no-restore --self-contained false -o $appRunnerDir -p:UseSharedCompilation=false
if ($LASTEXITCODE -ne 0) { throw 'Application verification build failed.' }

$svcRunner = Join-Path $svcRunnerDir 'FileDockTemperature.Verification.exe'
& $svcRunner --self-test $result
if ($LASTEXITCODE -ne 0) { throw 'Temperature service recovery self-test failed.' }

$appRunner = Join-Path $appRunnerDir 'FileDock.Verification.exe'
$previousReleaseExe = $env:FILEDOCK_RELEASE_EXE
$previousDotNetRoot = $env:DOTNET_ROOT
$env:FILEDOCK_RELEASE_EXE = $exe
if (!$env:DOTNET_ROOT) { $env:DOTNET_ROOT = Get-DotNetRootFromPath }
$process = Start-Process -FilePath $appRunner -ArgumentList @('--self-test', ('"' + $result + '"')) -WindowStyle Hidden -PassThru
try {
    if (!$process.WaitForExit(180000)) {
        $process.Kill()
        throw 'Self-test timed out after 180 seconds.'
    }
    if ($process.ExitCode -ne 0) {
        $failure = Join-Path $result 'failure.txt'
        if ($env:GITHUB_ACTIONS -eq 'true' -and (Test-Path -LiteralPath $failure)) {
            # Hosted CI uses generated fixtures. Redact runner paths and omit samples/screenshots.
            $diagnostic = [IO.File]::ReadAllText($failure)
            foreach ($path in @($result,$env:GITHUB_WORKSPACE,$env:USERPROFILE)) {
                if ($path) { $diagnostic = $diagnostic.Replace($path,'<test-path>') }
            }
            Write-Host $diagnostic.Substring(0,[Math]::Min(6000,$diagnostic.Length))
        }
        throw "Self-test failed (exit $($process.ExitCode)). Inspect $result/failure.txt locally."
    }
    $report = Join-Path $result 'verification.txt'
    if (!(Test-Path -LiteralPath $report)) { throw 'Self-test returned no verification report.' }
    $checks = @(Get-Content -LiteralPath $report | Where-Object { $_ -like 'PASS:*' })
    if ($checks.Count -lt 543) { throw 'Self-test did not complete the expected checks, including temperature isolation and asynchronous persistence.' }
    $diagnostics = Join-Path $result 'data\Diagnostics\current.jsonl'
    $events = @(Get-Content -LiteralPath $diagnostics | ForEach-Object { ($_ | ConvertFrom-Json).eventName })
    foreach ($required in @('startup','window-ready','application-exit','message-loop-return','process-exit')) {
        if ($events -notcontains $required) { throw "Missing diagnostic lifecycle event: $required" }
    }
    Write-Host 'Diagnostic process lifecycle checks passed.'
    Write-Host "Self-test: $($checks.Count) checks passed (isolated verification host). Desktop capture/drag tests require a separate interactive session."
} finally {
    $env:FILEDOCK_RELEASE_EXE = $previousReleaseExe
    $env:DOTNET_ROOT = $previousDotNetRoot
    $process.Dispose()
}
