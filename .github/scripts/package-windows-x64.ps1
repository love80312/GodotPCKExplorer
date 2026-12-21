[CmdletBinding()]
param(
    [string]$Version
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$versionFile = Join-Path $repoRoot 'version.txt'
$repositoryVersion = (Get-Content -LiteralPath $versionFile -Raw).Trim()
if ([string]::IsNullOrWhiteSpace($repositoryVersion)) {
    throw 'version.txt 不可為空。'
}
if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = $repositoryVersion
}
if ($Version -ne $repositoryVersion) {
    throw "指定版本 $Version 與 version.txt 的 $repositoryVersion 不一致。"
}
if ($Version.IndexOfAny([System.IO.Path]::GetInvalidFileNameChars()) -ge 0) {
    throw "版本字串含有不允許的路徑字元：$Version"
}

$packageRoot = Join-Path $repoRoot 'publish\windows-x64-packages'
if (Test-Path -LiteralPath $packageRoot) {
    Remove-Item -LiteralPath $packageRoot -Recurse -Force
}
New-Item -ItemType Directory -Path $packageRoot -Force | Out-Null

$tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) "GodotPCKExplorer-Runtime-$PID"
if (Test-Path -LiteralPath $tempRoot) {
    Remove-Item -LiteralPath $tempRoot -Recurse -Force
}
New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null

$runtimeInstaller = Join-Path $tempRoot 'dotnet-install.ps1'
Invoke-WebRequest -Uri 'https://dot.net/v1/dotnet-install.ps1' -OutFile $runtimeInstaller

function Invoke-RuntimeInstaller {
    param(
        [Parameter(Mandatory = $true)][string]$RuntimeName,
        [Parameter(Mandatory = $true)][string]$InstallDirectory,
        [string]$RuntimeVersion
    )

    New-Item -ItemType Directory -Path $InstallDirectory -Force | Out-Null
    $arguments = @(
        '-NoLogo',
        '-NoProfile',
        '-ExecutionPolicy', 'Bypass',
        '-File', $runtimeInstaller,
        '-Architecture', 'x64',
        '-Runtime', $RuntimeName,
        '-InstallDir', $InstallDirectory,
        '-NoPath'
    )

    if ([string]::IsNullOrWhiteSpace($RuntimeVersion)) {
        $arguments += @('-Channel', '10.0')
    }
    else {
        $arguments += @('-Version', $RuntimeVersion)
    }

    & pwsh @arguments
    if ($LASTEXITCODE -ne 0) {
        throw ".NET $RuntimeName Runtime 安裝失敗，結束碼：$LASTEXITCODE"
    }
}

function Get-CoreRuntimeVersion {
    param([Parameter(Mandatory = $true)][string]$RuntimeDirectory)

    $dotnetHost = Join-Path $RuntimeDirectory 'dotnet.exe'
    if (!(Test-Path -LiteralPath $dotnetHost)) {
        throw "找不到 .NET host：$dotnetHost"
    }

    $runtimeOutput = (& $dotnetHost --list-runtimes 2>&1 | Out-String)
    if ($LASTEXITCODE -ne 0) {
        throw "無法讀取 Runtime 版本：$runtimeOutput"
    }

    $match = [regex]::Match($runtimeOutput, '(?m)^Microsoft\.NETCore\.App\s+(10\.\d+\.\d+)\s+')
    if (!$match.Success) {
        throw "Runtime 目錄沒有可用的 .NET 10 Core Runtime：$runtimeOutput"
    }

    return $match.Groups[1].Value
}

function Copy-RuntimeTree {
    param(
        [Parameter(Mandatory = $true)][string]$Source,
        [Parameter(Mandatory = $true)][string]$Destination
    )

    New-Item -ItemType Directory -Path $Destination -Force | Out-Null
    Get-ChildItem -LiteralPath $Source -Force | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination $Destination -Recurse -Force
    }
}

function Publish-Application {
    param(
        [Parameter(Mandatory = $true)][string]$ProjectRelativePath,
        [Parameter(Mandatory = $true)][string]$OutputDirectory
    )

    New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
    $projectPath = Join-Path $repoRoot $ProjectRelativePath
    $publishArguments = @(
        'publish', $projectPath,
        '-c', 'Release',
        '-r', 'win-x64',
        '-p:SelfContained=false',
        '-p:PlatformTarget=x64',
        '-p:UseAppHost=true',
        '-p:PublishSingleFile=true',
        '-p:PublishTrimmed=false',
        '-p:PublishReadyToRun=false',
        '-p:IncludeNativeLibrariesForSelfExtract=false',
        '-p:IncludeAllContentForSelfExtract=false',
        '-p:AppHostDotNetSearch=AppRelative',
        '-p:AppHostRelativeDotNet=./Runtime/dotnet',
        '-p:DebugSymbols=false',
        '-p:DebugType=None',
        '-o', $OutputDirectory
    )

    Write-Host "發佈：$ProjectRelativePath -> $OutputDirectory"
    & dotnet @publishArguments
    if ($LASTEXITCODE -ne 0) {
        throw "發佈失敗：$ProjectRelativePath，結束碼：$LASTEXITCODE"
    }
}

function Write-PackageReadme {
    param(
        [Parameter(Mandatory = $true)][string]$PackageDirectory,
        [Parameter(Mandatory = $true)][string]$PackageTitle,
        [Parameter(Mandatory = $true)][string[]]$Executables,
        [Parameter(Mandatory = $true)][string]$RuntimeDescription
    )

    $lines = @(
        "Godot PCK Explorer $Version - Windows x64",
        $PackageTitle,
        '',
        '執行方式：直接執行下列 EXE。',
        ($Executables | ForEach-Object { "  - $_" }),
        '',
        "Runtime：$RuntimeDescription",
        '本套件使用與 EXE 相對位置的 Runtime，不依賴系統全域 .NET 安裝。',
        '請勿單獨移動 EXE；Runtime 與 mbedTLS 資料夾必須保留在原位置。',
        '',
        '原生 AES 程式庫：mbedTLS\win_x64\mbedTLS_AES.dll',
        'Godot PCK Explorer 專案授權：MIT。',
        ''
    )

    $readmePath = Join-Path $PackageDirectory 'README.txt'
    [System.IO.File]::WriteAllText(
        $readmePath,
        ($lines -join [Environment]::NewLine),
        [System.Text.UTF8Encoding]::new($false)
    )

    $licenseSource = Join-Path $repoRoot 'LICENSE'
    if (Test-Path -LiteralPath $licenseSource) {
        Copy-Item -LiteralPath $licenseSource -Destination (Join-Path $PackageDirectory 'LICENSE') -Force
    }
}

function Assert-PackageLayout {
    param(
        [Parameter(Mandatory = $true)][string]$PackageDirectory,
        [Parameter(Mandatory = $true)][string[]]$ExpectedExecutables,
        [Parameter(Mandatory = $true)][bool]$RequiresDesktopRuntime
    )

    foreach ($executable in $ExpectedExecutables) {
        $path = Join-Path $PackageDirectory $executable
        if (!(Test-Path -LiteralPath $path -PathType Leaf)) {
            throw "套件缺少執行檔：$path"
        }
    }

    $rootDlls = @(Get-ChildItem -LiteralPath $PackageDirectory -File -Filter '*.dll')
    if ($rootDlls.Count -gt 0) {
        throw "套件第一層仍有 DLL，未達到單檔 EXE 目錄規格：$($rootDlls.Name -join ', ')"
    }

    $runtimeDirectory = Join-Path $PackageDirectory 'Runtime\dotnet'
    $dotnetHost = Join-Path $runtimeDirectory 'dotnet.exe'
    $hostFxrDirectory = Join-Path $runtimeDirectory 'host\fxr'
    if (!(Test-Path -LiteralPath $dotnetHost -PathType Leaf) -or !(Test-Path -LiteralPath $hostFxrDirectory -PathType Container)) {
        throw "套件缺少完整的共用 Runtime host：$runtimeDirectory"
    }
    if (Test-Path -LiteralPath (Join-Path $runtimeDirectory 'sdk')) {
        throw "可攜式 Runtime 不應包含 .NET SDK：$runtimeDirectory"
    }

    $runtimeOutput = (& $dotnetHost --list-runtimes 2>&1 | Out-String)
    if ($LASTEXITCODE -ne 0 -or $runtimeOutput -notmatch '(?m)^Microsoft\.NETCore\.App\s+10\.') {
        throw "套件內的 .NET Core Runtime 驗證失敗：$runtimeOutput"
    }
    if ($RequiresDesktopRuntime -and $runtimeOutput -notmatch '(?m)^Microsoft\.WindowsDesktop\.App\s+10\.') {
        throw "UI 套件缺少 .NET Windows Desktop Runtime：$runtimeOutput"
    }
    if (!$RequiresDesktopRuntime -and $runtimeOutput -match '(?m)^Microsoft\.WindowsDesktop\.App\s+') {
        throw "純 Console 套件不應額外攜帶 Windows Desktop Runtime：$runtimeOutput"
    }

    $nativeLibrary = Join-Path $PackageDirectory 'mbedTLS\win_x64\mbedTLS_AES.dll'
    if (!(Test-Path -LiteralPath $nativeLibrary -PathType Leaf)) {
        throw "套件缺少原生 AES 程式庫：$nativeLibrary"
    }

    $sourceNativeLibrary = Join-Path $repoRoot 'Core\GodotPCKExplorer\mbedTLS\win_x64\mbedTLS_AES.dll'
    $sourceHash = (Get-FileHash -LiteralPath $sourceNativeLibrary -Algorithm SHA256).Hash
    $packageHash = (Get-FileHash -LiteralPath $nativeLibrary -Algorithm SHA256).Hash
    if ($sourceHash -ne $packageHash) {
        throw "套件中的 AES DLL 與原始檔不同：$nativeLibrary"
    }
}

function Test-ConsoleApplication {
    param(
        [Parameter(Mandatory = $true)][string]$PackageDirectory,
        [Parameter(Mandatory = $true)][string]$Executable
    )

    $exePath = Join-Path $PackageDirectory $Executable
    Push-Location $PackageDirectory
    try {
        & $exePath '-h' *> $null
        if ($LASTEXITCODE -ne 0) {
            throw "命令列啟動測試失敗：$exePath，結束碼：$LASTEXITCODE"
        }
    }
    finally {
        Pop-Location
    }
}

function Test-GuiApplication {
    param(
        [Parameter(Mandatory = $true)][string]$PackageDirectory,
        [Parameter(Mandatory = $true)][string]$Executable
    )

    $exePath = Join-Path $PackageDirectory $Executable
    $process = Start-Process -FilePath $exePath -WorkingDirectory $PackageDirectory -WindowStyle Hidden -PassThru
    try {
        Start-Sleep -Seconds 3
        $process.Refresh()
        if ($process.HasExited) {
            throw "GUI 啟動後立即結束：$exePath，結束碼：$($process.ExitCode)"
        }
    }
    finally {
        $process.Refresh()
        if (!$process.HasExited) {
            Stop-Process -Id $process.Id -Force
            $process.WaitForExit()
        }
    }
}

# Install one .NET 10 Core Runtime template, then add the matching Desktop Runtime.
$coreRuntimeTemplate = Join-Path $tempRoot 'runtime-core'
$desktopRuntimeTemplate = Join-Path $tempRoot 'runtime-desktop'
Invoke-RuntimeInstaller -RuntimeName 'dotnet' -InstallDirectory $coreRuntimeTemplate
$runtimeVersion = Get-CoreRuntimeVersion -RuntimeDirectory $coreRuntimeTemplate
Copy-RuntimeTree -Source $coreRuntimeTemplate -Destination $desktopRuntimeTemplate
Invoke-RuntimeInstaller -RuntimeName 'windowsdesktop' -InstallDirectory $desktopRuntimeTemplate -RuntimeVersion $runtimeVersion

$artifactPrefix = "GodotPCKExplorer_${Version}_win-x64"
$packages = @(
    @{ Suffix = 'all'; Directory = "$artifactPrefix-all"; Projects = @(
        'Explorer\UI\GodotPCKExplorer.UI.csproj',
        'Explorer\Console\GodotPCKExplorer.Console.csproj',
        'Bruteforcer\UI\PCKBruteforcer.UI.csproj',
        'Bruteforcer\Console\PCKBruteforcer.Console.csproj'
    ); Executables = @(
        'GodotPCKExplorer.UI.exe',
        'GodotPCKExplorer.Console.exe',
        'PCKBruteforcer.UI.exe',
        'PCKBruteforcer.Console.exe'
    ); Desktop = $true; Title = '四合一版本：四個程式共用同一份 .NET Runtime。' },
    @{ Suffix = 'explorer-ui'; Directory = "$artifactPrefix-explorer-ui"; Projects = @('Explorer\UI\GodotPCKExplorer.UI.csproj'); Executables = @('GodotPCKExplorer.UI.exe'); Desktop = $true; Title = 'GodotPCKExplorer 圖形介面獨立版。' },
    @{ Suffix = 'explorer-console'; Directory = "$artifactPrefix-explorer-console"; Projects = @('Explorer\Console\GodotPCKExplorer.Console.csproj'); Executables = @('GodotPCKExplorer.Console.exe'); Desktop = $false; Title = 'GodotPCKExplorer 命令列獨立版。' },
    @{ Suffix = 'bruteforcer-ui'; Directory = "$artifactPrefix-bruteforcer-ui"; Projects = @('Bruteforcer\UI\PCKBruteforcer.UI.csproj'); Executables = @('PCKBruteforcer.UI.exe'); Desktop = $true; Title = 'PCKBruteforcer 圖形介面獨立版。' },
    @{ Suffix = 'bruteforcer-console'; Directory = "$artifactPrefix-bruteforcer-console"; Projects = @('Bruteforcer\Console\PCKBruteforcer.Console.csproj'); Executables = @('PCKBruteforcer.Console.exe'); Desktop = $false; Title = 'PCKBruteforcer 命令列獨立版。' }
)

foreach ($package in $packages) {
    $packageDirectory = Join-Path $packageRoot $package.Directory
    New-Item -ItemType Directory -Path $packageDirectory -Force | Out-Null

    foreach ($project in $package.Projects) {
        Publish-Application -ProjectRelativePath $project -OutputDirectory $packageDirectory
    }

    $runtimeTemplate = if ($package.Desktop) { $desktopRuntimeTemplate } else { $coreRuntimeTemplate }
    Copy-RuntimeTree -Source $runtimeTemplate -Destination (Join-Path $packageDirectory 'Runtime\dotnet')

    $runtimeDescription = if ($package.Desktop) {
        ".NET $runtimeVersion Core + Windows Desktop Runtime（x64）"
    }
    else {
        ".NET $runtimeVersion Core Runtime（x64；不含 Windows Desktop）"
    }

    Write-PackageReadme -PackageDirectory $packageDirectory -PackageTitle $package.Title -Executables $package.Executables -RuntimeDescription $runtimeDescription
    Assert-PackageLayout -PackageDirectory $packageDirectory -ExpectedExecutables $package.Executables -RequiresDesktopRuntime $package.Desktop
}

# Smoke-test every published apphost against its package-local Runtime.
$allPackage = Join-Path $packageRoot "$artifactPrefix-all"
Test-ConsoleApplication -PackageDirectory $allPackage -Executable 'GodotPCKExplorer.Console.exe'
Test-ConsoleApplication -PackageDirectory $allPackage -Executable 'PCKBruteforcer.Console.exe'
Test-GuiApplication -PackageDirectory $allPackage -Executable 'GodotPCKExplorer.UI.exe'
Test-GuiApplication -PackageDirectory $allPackage -Executable 'PCKBruteforcer.UI.exe'

Test-GuiApplication -PackageDirectory (Join-Path $packageRoot "$artifactPrefix-explorer-ui") -Executable 'GodotPCKExplorer.UI.exe'
Test-ConsoleApplication -PackageDirectory (Join-Path $packageRoot "$artifactPrefix-explorer-console") -Executable 'GodotPCKExplorer.Console.exe'
Test-GuiApplication -PackageDirectory (Join-Path $packageRoot "$artifactPrefix-bruteforcer-ui") -Executable 'PCKBruteforcer.UI.exe'
Test-ConsoleApplication -PackageDirectory (Join-Path $packageRoot "$artifactPrefix-bruteforcer-console") -Executable 'PCKBruteforcer.Console.exe'

Write-Host ''
Write-Host '五種 Windows x64 套件已完成發佈、目錄檢查及 apphost 啟動測試：'
foreach ($package in $packages) {
    Write-Host (Join-Path $packageRoot $package.Directory)
}
Write-Host "共用 Runtime 版本：$runtimeVersion"

Remove-Item -LiteralPath $tempRoot -Recurse -Force
