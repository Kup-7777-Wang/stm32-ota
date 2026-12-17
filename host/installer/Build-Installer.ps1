[CmdletBinding()]
param(
    [ValidatePattern('\A(?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})\z')]
    [string]$Version = '1.0.1',

    [string]$IsccPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (@($Version.Split('.') | Where-Object { [int]$_ -gt 65535 }).Count -ne 0) {
    throw 'Each version component must be at most 65535.'
}

$dotnet = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
if (-not $IsccPath) {
    $iscc = Get-Command ISCC.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($iscc) {
        $IsccPath = $iscc.Source
    } else {
        $installRoots = @(${env:ProgramFiles(x86)}, $env:ProgramFiles, (Join-Path $env:LOCALAPPDATA 'Programs'))
        $IsccPath = $installRoots | Where-Object { $_ } | ForEach-Object {
            Join-Path $_ 'Inno Setup 7\ISCC.exe'
        } | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
    }
}
if (-not $IsccPath -or -not (Test-Path -LiteralPath $IsccPath -PathType Leaf)) {
    throw 'Inno Setup 7.1+ is required. Install it or pass -IsccPath with the full path to ISCC.exe.'
}
$IsccPath = (Resolve-Path -LiteralPath $IsccPath).ProviderPath
if (-not (Test-Path -LiteralPath (Join-Path (Split-Path -Parent $IsccPath) 'Languages\ChineseSimplified.isl') -PathType Leaf)) {
    throw 'The selected Inno Setup installation is missing Languages\ChineseSimplified.isl. Use Inno Setup 7.1 or newer.'
}

$hostDir = Split-Path -Parent $PSScriptRoot
$project = Join-Path $hostDir 'gui\Stm32Ota.Gui.csproj'
$script = Join-Path $PSScriptRoot 'STM32-OTA.iss'
$versionDir = Join-Path $hostDir "artifacts\installer\$Version"
$buildId = (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [guid]::NewGuid().ToString('N').Substring(0, 8)
$stageDir = (New-Item -ItemType Directory -Path (Join-Path $versionDir ".build-$buildId")).FullName
$outputDir = Join-Path $versionDir $buildId
$publishDir = Join-Path $stageDir 'publish'

try {
    & $dotnet publish $project -c Release -r win-x64 --self-contained true -o $publishDir `
        "-p:Version=$Version" -p:PublishSingleFile=false -p:PublishTrimmed=false -p:DebugType=None
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE."
    }

    foreach ($required in @('Stm32Ota.Gui.exe', 'Stm32Ota.Core.dll', 'hostfxr.dll', 'coreclr.dll', 'PresentationFramework.dll', 'System.IO.Ports.dll')) {
        if (-not (Test-Path -LiteralPath (Join-Path $publishDir $required) -PathType Leaf)) {
            throw "Published file is missing: $required"
        }
    }

    & $IsccPath '/Qp' "/DAppVersion=$Version" "/DPublishDir=$publishDir" "/O$stageDir" $script
    if ($LASTEXITCODE -ne 0) {
        throw "ISCC failed with exit code $LASTEXITCODE."
    }
    if (-not (Test-Path -LiteralPath (Join-Path $stageDir 'STM32-OTA-Setup.exe') -PathType Leaf)) {
        throw 'ISCC did not produce STM32-OTA-Setup.exe.'
    }

    # Publish the directory only after both tools have succeeded.
    [IO.Directory]::Move($stageDir, $outputDir)
} finally {
    if (Test-Path -LiteralPath $stageDir -PathType Container) {
        Remove-Item -LiteralPath $stageDir -Recurse -Force
    }
}

Write-Host "Publish: $(Join-Path $outputDir 'publish')"
Write-Host "Installer: $(Join-Path $outputDir 'STM32-OTA-Setup.exe')"
