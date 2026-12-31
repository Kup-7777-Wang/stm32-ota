# Compiles the Bootloader modules against the simulated Flash and runs the tests.
# Usage: .\run_tests.ps1 [-Target <project directory name>|All] [-Tcc <compiler path>]
# Any compiler accepting -I / -D / -o works (tcc, gcc, clang). The default looks
# for tcc.exe on PATH.
param(
    [string]$Tcc = "tcc",
    [string]$Target = "All"
)

$ErrorActionPreference = "Stop"
$tests = $PSScriptRoot
$boot = Split-Path -Parent $tests
$bootloader = Split-Path -Parent $boot
$common = Join-Path $bootloader "common"
$route = Join-Path (Split-Path -Parent $bootloader) "common"
$targets = @(
    "F103_IC1000_Pump_Boot", "F107_IC1000_Main_Boot", "F103_IC1000_EG_Boot",
    "F103_IC1000_AS160_Boot", "F103_IC1000_AS160_Tigger_Boot"
)
if ($Target -eq "F103_Boot") { $Target = "F103_IC1000_Pump_Boot" }
if ($Target -eq "F107_Boot") { $Target = "F107_IC1000_Main_Boot" }
if ($Target -ne "All") {
    if ($Target -notin $targets) { throw "Unknown bootloader target: $Target" }
    $targets = @($Target)
}

$sources = @(
    (Join-Path $tests "mock_hal.c"),
    (Join-Path $tests "test_boot_flow.c"),
    (Join-Path $common "boot_flash.c"),
    (Join-Path $common "boot_record.c"),
    (Join-Path $common "boot_upgrade.c"),
    (Join-Path $common "boot_app.c"),
    (Join-Path $common "boot_info.c"),
    (Join-Path $route "ota_route.c")
)

foreach ($name in $targets) {
    Write-Output "Testing $name"
    $board = Join-Path $bootloader $name
    $output = Join-Path $env:TEMP ("boot_tests_" + [guid]::NewGuid().ToString("N") + ".exe")
    try {
        & $Tcc -std=c99 -Wall -DBOOT_HOST_TEST `
            -I (Join-Path $tests "stubs") -I (Join-Path $board "Core\Inc") -I $common -I $route `
            -o $output @sources
        if ($LASTEXITCODE -ne 0) { throw "$name compilation failed with exit code $LASTEXITCODE" }
        & $output
        if ($LASTEXITCODE -ne 0) { throw "$name tests failed with exit code $LASTEXITCODE" }
    } finally {
        if (Test-Path -LiteralPath $output) { Remove-Item -LiteralPath $output }
    }
}
