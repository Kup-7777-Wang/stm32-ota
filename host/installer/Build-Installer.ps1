[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateNotNullOrEmpty()]
    [string]$FirmwarePackage,

    [ValidatePattern('\A(?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})\z')]
    [string]$Version = '1.0.5',

    [string]$IsccPath,
    [switch]$InternalTest
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (@($Version.Split('.') | Where-Object { [int]$_ -gt 65535 }).Count -ne 0) {
    throw 'Each version component must be at most 65535.'
}
if ([IO.Path]::GetExtension($FirmwarePackage) -ine '.otapkg' -or
    -not (Test-Path -LiteralPath $FirmwarePackage -PathType Leaf)) {
    throw 'Specify a signed .otapkg file using -FirmwarePackage.'
}
$FirmwarePackage = (Resolve-Path -LiteralPath $FirmwarePackage).ProviderPath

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
$packProject = Join-Path $hostDir 'pack\Stm32Ota.Pack.csproj'
$keyName = if ($InternalTest) { 'FirmwareTestPublic.pem' } else { 'FirmwarePublic.pem' }
$publicKey = Join-Path $hostDir "gui\$keyName"
if (-not (Test-Path -LiteralPath $publicKey -PathType Leaf)) {
    throw "Firmware verification key is missing: $publicKey"
}
$script = Join-Path $PSScriptRoot 'STM32-OTA.iss'
$installerName = if ($InternalTest) { 'STM32-OTA-InternalTest-Setup.exe' } else { 'STM32-OTA-Setup.exe' }
$versionDir = Join-Path $hostDir "artifacts\installer\$Version"
$buildId = (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [guid]::NewGuid().ToString('N').Substring(0, 8)
$stageDir = (New-Item -ItemType Directory -Path (Join-Path $versionDir ".build-$buildId")).FullName
$outputDir = Join-Path $versionDir $buildId
if ((Split-Path -Parent $stageDir) -ne $versionDir -or
    (Split-Path -Leaf $stageDir) -ne ".build-$buildId" -or
    (Split-Path -Parent $outputDir) -ne $versionDir) {
    throw 'Unexpected installer staging path.'
}
$publishDir = Join-Path $stageDir 'publish'
$stagedPackage = Join-Path $stageDir 'Bundled.otapkg'

try {
    # Verify the exact snapshot being shipped, not a mutable source file.
    Copy-Item -LiteralPath $FirmwarePackage -Destination $stagedPackage
    & $dotnet run --project $packProject -c Release -- verify $publicKey $stagedPackage
    if ($LASTEXITCODE -ne 0) {
        throw "Bundled firmware verification failed with exit code $LASTEXITCODE."
    }

    & $dotnet publish $project -c Release -r win-x64 --self-contained true -o $publishDir `
        "-p:Version=$Version" "-p:OtaInternalTest=$($InternalTest.IsPresent.ToString().ToLowerInvariant())" `
        -p:PublishSingleFile=false -p:PublishTrimmed=false -p:DebugType=None
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE."
    }

    $firmwareDir = Join-Path $publishDir 'Firmware'
    [void][IO.Directory]::CreateDirectory($firmwareDir)
    [IO.File]::Move($stagedPackage, (Join-Path $firmwareDir 'Bundled.otapkg'))
    foreach ($required in @('Stm32Ota.Gui.exe', 'Stm32Ota.Core.dll', 'hostfxr.dll', 'coreclr.dll', 'PresentationFramework.dll', 'System.IO.Ports.dll', 'Firmware\Bundled.otapkg')) {
        if (-not (Test-Path -LiteralPath (Join-Path $publishDir $required) -PathType Leaf)) {
            throw "Published file is missing: $required"
        }
    }

    $isccOptions = @('/Qp', "/DAppVersion=$Version", "/DPublishDir=$publishDir", "/O$stageDir")
    if ($InternalTest) { $isccOptions += '/DInternalTest' }
    & $IsccPath @isccOptions $script
    if ($LASTEXITCODE -ne 0) {
        throw "ISCC failed with exit code $LASTEXITCODE."
    }
    if (-not (Test-Path -LiteralPath (Join-Path $stageDir $installerName) -PathType Leaf)) {
        throw "ISCC did not produce $installerName."
    }

    # Expose only complete builds.
    [IO.Directory]::Move($stageDir, $outputDir)
} finally {
    if (Test-Path -LiteralPath $stageDir -PathType Container) {
        Remove-Item -LiteralPath $stageDir -Recurse -Force
    }
}

Write-Host "Publish: $(Join-Path $outputDir 'publish')"
Write-Host "Installer: $(Join-Path $outputDir $installerName)"
