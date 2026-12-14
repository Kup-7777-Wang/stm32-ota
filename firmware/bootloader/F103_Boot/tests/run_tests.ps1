# Compiles the Bootloader modules against the simulated Flash and runs the tests.
# Usage: .\run_tests.ps1 [-Tcc <path to a C compiler>]
# Any compiler accepting -I / -D / -o works (tcc, gcc, clang). The default looks
# for tcc.exe on PATH.
param(
    [string]$Tcc = "tcc"
)

$ErrorActionPreference = "Stop"
$tests = $PSScriptRoot
$boot = Split-Path -Parent $tests
$output = Join-Path $tests "boot_tests.exe"

$sources = @(
    (Join-Path $tests "mock_hal.c"),
    (Join-Path $tests "test_boot_flow.c"),
    (Join-Path $boot "Core\Src\boot_flash.c"),
    (Join-Path $boot "Core\Src\boot_record.c"),
    (Join-Path $boot "Core\Src\boot_upgrade.c"),
    (Join-Path $boot "Core\Src\boot_app.c"),
    (Join-Path $boot "Core\Src\boot_info.c")
)

& $Tcc -std=c99 -Wall -DBOOT_HOST_TEST `
    -I (Join-Path $tests "stubs") -I (Join-Path $boot "Core\Inc") `
    -o $output @sources
if ($LASTEXITCODE -ne 0) {
    throw "compilation failed with exit code $LASTEXITCODE"
}

& $output
exit $LASTEXITCODE
