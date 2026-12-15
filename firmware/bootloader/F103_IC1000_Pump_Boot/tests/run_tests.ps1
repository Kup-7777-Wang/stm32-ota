# Compiles the Bootloader modules against the simulated Flash and runs the tests.
# Usage: .\run_tests.ps1 [-Target F103_Boot|F107_Boot] [-Tcc <compiler path>]
# Any compiler accepting -I / -D / -o works (tcc, gcc, clang). The default looks
# for tcc.exe on PATH.
param(
    [string]$Tcc = "tcc",
    [ValidateSet("F103_Boot", "F107_Boot")]
    [string]$Target = "F103_Boot"
)

$ErrorActionPreference = "Stop"
$tests = $PSScriptRoot
$boot = Split-Path -Parent $tests
$common = Join-Path (Split-Path -Parent $boot) "common"
$board = Join-Path (Split-Path -Parent $boot) $Target
$output = Join-Path $tests "boot_tests.exe"

$sources = @(
    (Join-Path $tests "mock_hal.c"),
    (Join-Path $tests "test_boot_flow.c"),
    (Join-Path $common "boot_flash.c"),
    (Join-Path $common "boot_record.c"),
    (Join-Path $common "boot_upgrade.c"),
    (Join-Path $common "boot_app.c"),
    (Join-Path $common "boot_info.c")
)

& $Tcc -std=c99 -Wall -DBOOT_HOST_TEST `
    -I (Join-Path $tests "stubs") -I (Join-Path $board "Core\Inc") -I $common `
    -o $output @sources
if ($LASTEXITCODE -ne 0) {
    throw "compilation failed with exit code $LASTEXITCODE"
}

& $output
exit $LASTEXITCODE
