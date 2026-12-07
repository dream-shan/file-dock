param(
    [string]$SourceDirectory = (Join-Path $PSScriptRoot '..\..\重建输出\TemperatureService'),
    [string]$ClientExecutable,
    [string]$ResultPath
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Assert-NoReparsePoint {
    param([Parameter(Mandatory=$true)][string]$Path)
    $current = [IO.Path]::GetFullPath($Path)
    while ($current) {
        if (Test-Path -LiteralPath $current) {
            $item = Get-Item -LiteralPath $current -Force
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw "路径包含符号链接或目录联接，已停止操作：$current"
            }
        }
        $parent = Split-Path -Path $current -Parent
        if (!$parent -or $parent -eq $current) { break }
        $current = $parent
    }
}

function Write-InstallResult {
    param([string]$Path, [hashtable]$Payload)
    if (!$Path) { return }
    Assert-NoReparsePoint -Path $Path
    if ((Test-Path -LiteralPath $Path) -and (Get-Item -LiteralPath $Path -Force).PSIsContainer) {
        throw '结果输出路径不能是目录。'
    }
    $utf8 = [Text.UTF8Encoding]::new($false)
    [IO.File]::WriteAllText([IO.Path]::GetFullPath($Path), ($Payload | ConvertTo-Json), $utf8)
}

$allowedFiles = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($name in @(
    'FileDockTemperature.exe',
    'FileDockTemperature.exe.config',
    'LibreHardwareMonitorLib.dll',
    'BlackSharp.Core.dll',
    'DiskInfoToolkit.dll',
    'HidSharp.dll',
    'RAMSPDToolkit-NDD.dll',
    'System.Buffers.dll',
    'System.CodeDom.dll',
    'System.Memory.dll',
    'System.Numerics.Vectors.dll',
    'System.Runtime.CompilerServices.Unsafe.dll',
    'System.Security.AccessControl.dll',
    'System.Security.Principal.Windows.dll',
    'System.Threading.AccessControl.dll',
    '第三方许可.txt'
)) { [void]$allowedFiles.Add($name) }

$requiredFiles = @('FileDockTemperature.exe', 'FileDockTemperature.exe.config', 'LibreHardwareMonitorLib.dll')
$serviceDisplayName = '文件坞温度与硬件服务'
$serviceDescription = '按本机已授权文件坞请求读取 CPU 温度并执行受控硬件性能调节；无请求时不采样。'

$backupDir = $null
$target = $null
$wasRunning = $false
$serviceName = 'FileDockTemperature'
$filesModified = $false
$serviceCreated = $false

try {
    $principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
    if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw '请以管理员身份运行本安装脚本。主程序不需要管理员权限。'
    }
    if ($ResultPath) { Assert-NoReparsePoint -Path $ResultPath }

    Assert-NoReparsePoint -Path $SourceDirectory
    $source = (Resolve-Path -LiteralPath $SourceDirectory).Path
    foreach ($req in $requiredFiles) {
        if (!(Test-Path -LiteralPath (Join-Path $source $req))) {
            throw "未找到必需的服务组件：$req"
        }
    }

    $sourceFiles = @()
    foreach ($file in Get-ChildItem -LiteralPath $source -File) {
        if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "源文件不能是链接：$($file.Name)"
        }
        if ($file.Extension -in @('.exe', '.dll', '.config')) {
            if (!$allowedFiles.Contains($file.Name)) {
                throw "源目录包含未在白名单中的可执行或配置组件，已中止安装：$($file.Name)"
            }
            $sourceFiles += $file
        } elseif ($allowedFiles.Contains($file.Name)) {
            $sourceFiles += $file
        }
    }

    $resolvedClient = $null
    if ($ClientExecutable) {
        Assert-NoReparsePoint -Path $ClientExecutable
        if (!(Test-Path -LiteralPath $ClientExecutable -PathType Leaf)) {
            throw "未找到指定的主程序文件：$ClientExecutable"
        }
        $resolvedClient = (Resolve-Path -LiteralPath $ClientExecutable).Path
    } else {
        $autoClient = Join-Path (Split-Path -Path $source -Parent) 'FileDock.exe'
        if (Test-Path -LiteralPath $autoClient -PathType Leaf) {
            Assert-NoReparsePoint -Path $autoClient
            $resolvedClient = (Resolve-Path -LiteralPath $autoClient).Path
        }
    }
    if ($resolvedClient -and ([IO.Path]::GetFileName($resolvedClient) -ine 'FileDock.exe')) {
        throw '授权绑定的主程序文件名必须为 FileDock.exe。'
    }

    # The service trusts the recorded path plus SHA-256. Assert-NoReparsePoint above already
    # blocks symlinked/junctioned files and ancestor directories. Surface a warning when the
    # bound directory is writable by non-admin principals so users know how to harden it.
    if ($resolvedClient) {
        $clientDirectory = Split-Path -Path $resolvedClient -Parent
        try {
            $clientAcl = Get-Acl -LiteralPath $clientDirectory
            $nonAdminSids = @('S-1-5-32-545', 'S-1-1-0', 'S-1-5-11')
            $writeMask = [Security.AccessControl.FileSystemRights]::Write -bor
                         [Security.AccessControl.FileSystemRights]::Modify -bor
                         [Security.AccessControl.FileSystemRights]::FullControl -bor
                         [Security.AccessControl.FileSystemRights]::TakeOwnership -bor
                         [Security.AccessControl.FileSystemRights]::ChangePermissions
            $writableByNonAdmin = $false
            foreach ($rule in $clientAcl.Access) {
                if ($rule.AccessControlType -ne [Security.AccessControl.AccessControlType]::Allow) { continue }
                try {
                    $sid = $rule.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value
                    if ($nonAdminSids -contains $sid -and (($rule.FileSystemRights -band $writeMask) -ne 0)) {
                        $writableByNonAdmin = $true
                        break
                    }
                } catch { }
            }
            if ($writableByNonAdmin) {
                Write-Warning "主程序所在目录允许普通用户写入：$clientDirectory。建议将 FileDock.exe 部署到仅管理员可写的目录以进一步加固硬件控制边界。"
            }
        } catch { }
    }

    $target = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'FileDockTemperature'
    $exe = Join-Path $target 'FileDockTemperature.exe'
    $existing = Get-CimInstance Win32_Service -Filter "Name='FileDockTemperature'"
    if ($existing -and $existing.PathName.Trim('"') -ine $exe) {
        throw '同名服务指向其他程序，已停止安装。'
    }

    Assert-NoReparsePoint -Path $target
    if (Test-Path -LiteralPath $target) {
        foreach ($entry in Get-ChildItem -LiteralPath $target -Recurse -Force) {
            if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw '安装目录包含链接，已停止安装。'
            }
        }
    } else {
        New-Item -ItemType Directory -Path $target | Out-Null
    }

    # Do not grant write access to ordinary users: this directory contains
    # executable code and client-binding metadata trusted by the SYSTEM service.
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true, $false)
    $acl.SetOwner([Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))
    foreach ($sid in @('S-1-5-18', 'S-1-5-32-544')) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            [Security.Principal.SecurityIdentifier]::new($sid), 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
    }
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
        [Security.Principal.SecurityIdentifier]::new('S-1-5-32-545'), 'ReadAndExecute', 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
    Set-Acl -LiteralPath $target -AclObject $acl

    if ($existing) {
        $wasRunning = ($existing.State -eq 'Running')
        $oldPid = [int]$existing.ProcessId
        $oldProcess = if ($oldPid -gt 0) { Get-Process -Id $oldPid -ErrorAction SilentlyContinue } else { $null }
        if ((Get-Service $serviceName).Status -ne 'Stopped') {
            Stop-Service $serviceName -ErrorAction Stop
        }
        if ($oldProcess -and !$oldProcess.WaitForExit(10000)) {
            throw '旧服务进程尚未退出，已停止覆盖。'
        }

        $backupDir = Join-Path $target '.upgrade-backup'
        if (Test-Path -LiteralPath $backupDir) {
            Remove-Item -LiteralPath $backupDir -Recurse -Force
        }
        New-Item -ItemType Directory -Path $backupDir | Out-Null
        foreach ($oldFile in Get-ChildItem -LiteralPath $target -File) {
            Copy-Item -LiteralPath $oldFile.FullName -Destination (Join-Path $backupDir $oldFile.Name) -Force
        }
    }

    $filesModified = $true
    foreach ($existingFile in Get-ChildItem -LiteralPath $target -File) {
        if ($existingFile.Extension -in @('.exe', '.dll', '.config') -and !$allowedFiles.Contains($existingFile.Name)) {
            Remove-Item -LiteralPath $existingFile.FullName -Force
        }
    }

    foreach ($file in $sourceFiles) {
        $destination = Join-Path $target $file.Name
        Copy-Item -LiteralPath $file.FullName -Destination $destination -Force
        if ((Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash) {
            throw "安装文件校验失败：$($file.Name)"
        }
    }

    $bindingPath = Join-Path $target 'allowed-client.json'
    if ($resolvedClient) {
        $clientHash = (Get-FileHash -LiteralPath $resolvedClient -Algorithm SHA256).Hash.ToLowerInvariant()
        $bindingJson = [ordered]@{ path = $resolvedClient; sha256 = $clientHash } | ConvertTo-Json -Compress
        [IO.File]::WriteAllText($bindingPath, $bindingJson, [Text.UTF8Encoding]::new($false))
    } else {
        if (Test-Path -LiteralPath $bindingPath) {
            Remove-Item -LiteralPath $bindingPath -Force
        }
        Write-Warning '未检测到同级 FileDock.exe，本次安装仅启用只读 CPU 温度服务；如需硬件性能控制请通过 -ClientExecutable 指定 FileDock.exe 后重新运行。'
    }

    if (!$existing) {
        New-Service -Name $serviceName -BinaryPathName ('"' + $exe + '"') -DisplayName $serviceDisplayName -StartupType Automatic -Description $serviceDescription | Out-Null
        $serviceCreated = $true
    } else {
        Set-Service $serviceName -StartupType Automatic -DisplayName $serviceDisplayName
        & sc.exe description $serviceName $serviceDescription | Out-Null
    }

    Start-Service $serviceName
    (Get-Service $serviceName).WaitForStatus('Running', [TimeSpan]::FromSeconds(15))

    if ($backupDir -and (Test-Path -LiteralPath $backupDir)) {
        Remove-Item -LiteralPath $backupDir -Recurse -Force
    }
    Write-InstallResult -Path $ResultPath -Payload @{
        Success = $true
        Path = $target
        ClientBound = [bool]$resolvedClient
    }
} catch {
    $failure = $_
    $rollbackError = $null
    if ($serviceCreated) {
        try {
            $createdSvc = Get-Service $serviceName -ErrorAction SilentlyContinue
            if ($createdSvc -and $createdSvc.Status -ne 'Stopped') {
                Stop-Service $serviceName -ErrorAction SilentlyContinue
                $createdSvc.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(10))
            }
            & sc.exe delete $serviceName | Out-Null
        } catch {
            $rollbackError = $_
        }
    } elseif ($filesModified -and $backupDir -and $target -and (Test-Path -LiteralPath $backupDir)) {
        try {
            $rollbackService = Get-CimInstance Win32_Service -Filter "Name='FileDockTemperature'" -ErrorAction SilentlyContinue
            if ($rollbackService -and $rollbackService.State -ne 'Stopped') {
                Stop-Service $serviceName -ErrorAction Stop
                (Get-Service $serviceName).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(15))
            }
            # A service that reports Stopped may still have a worker process running;
            # copying over a live executable leaves a half-restored directory.
            if ($rollbackService -and [int]$rollbackService.ProcessId -gt 0) {
                $rollbackProcess = Get-Process -Id ([int]$rollbackService.ProcessId) -ErrorAction SilentlyContinue
                if ($rollbackProcess -and !$rollbackProcess.WaitForExit(10000)) {
                    throw "服务进程（PID $($rollbackProcess.Id)）尚未退出，无法还原安装文件。"
                }
            }
            foreach ($item in Get-ChildItem -LiteralPath $target -File) {
                Remove-Item -LiteralPath $item.FullName -Force
            }
            foreach ($bak in Get-ChildItem -LiteralPath $backupDir -File) {
                Copy-Item -LiteralPath $bak.FullName -Destination (Join-Path $target $bak.Name) -Force
            }
            Remove-Item -LiteralPath $backupDir -Recurse -Force -ErrorAction SilentlyContinue
            if ($wasRunning) {
                Start-Service $serviceName -ErrorAction Stop
            }
        } catch {
            $rollbackError = $_
        }
    }
    $message = $failure.Exception.Message
    if ($rollbackError) {
        $message = $message + '；自动回滚未完成：' + $rollbackError.Exception.Message +
            '。安装目录可能处于不一致状态，请以管理员身份重新运行本脚本修复。'
        [Console]::Error.WriteLine($message)
    }
    try {
        Write-InstallResult -Path $ResultPath -Payload @{
            Success = $false
            Error = $message
        }
    } catch { }
    if ($rollbackError) {
        throw [System.InvalidOperationException]::new($message)
    }
    throw
}
