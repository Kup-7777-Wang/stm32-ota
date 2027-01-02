# Runs offline on a desktop. No device connection or STM32 programmer is used.
# From Developer PowerShell: .\run_tests.ps1
# Or specify a C compiler: .\run_tests.ps1 -Compiler 'C:\mingw64\bin\gcc.exe'
param([string]$Compiler)

$ErrorActionPreference = 'Stop'
if (!$Compiler) {
    foreach ($candidate in 'cl.exe','gcc','clang') {
        if (Get-Command $candidate -ErrorAction SilentlyContinue) { $Compiler = $candidate; break }
    }
    if (!$Compiler) {
        $tool = Get-ChildItem 'D:\VisualStudio\VC\Tools\MSVC\*\bin\Hostx64\x64\cl.exe' -ErrorAction SilentlyContinue |
            Sort-Object FullName -Descending | Select-Object -First 1
        if ($tool) { $Compiler = $tool.FullName }
    }
}
if (!$Compiler) { throw 'Select an MSVC, GCC or Clang compiler with -Compiler.' }
$cc = (Get-Command $Compiler -CommandType Application).Source
$common = (Resolve-Path "$PSScriptRoot/../../../common").Path
$headers = @("$PSScriptRoot/stubs", (Resolve-Path "$PSScriptRoot/../../Core/Inc").Path, $common)
$sources = @("$PSScriptRoot/test_app_tcp.c", "$common/ota_app.c")
$work = Join-Path ([IO.Path]::GetTempPath()) ("f429-net-" + [guid]::NewGuid())
$null = New-Item -ItemType Directory -Path $work
Push-Location -LiteralPath $work
try {
    if ((Split-Path -Leaf $cc) -eq 'cl.exe') {
        $flags = @('/nologo','/W4','/Od') + @($headers | ForEach-Object { "/I$_" })
        if ($env:INCLUDE) {
            & $cc @flags @sources /Fe:tcp_test.exe
        } else {
            # Some installations contain the x64 compiler but no Windows SDK.
            # This test needs only two memory functions and fixed-width types.
            @'
#pragma once
typedef unsigned char uint8_t;
typedef unsigned short uint16_t;
typedef unsigned int uint32_t;
typedef int int32_t;
typedef unsigned __int64 uintptr_t;
'@ | Set-Content -Encoding Ascii -LiteralPath 'stdint.h'
            @'
#pragma once
#define NULL ((void *)0)
typedef unsigned __int64 size_t;
'@ | Set-Content -Encoding Ascii -LiteralPath 'stddef.h'
            @'
#pragma once
#include <stddef.h>
void *memset(void *, int, size_t);
void *memcpy(void *, const void *, size_t);
'@ | Set-Content -Encoding Ascii -LiteralPath 'string.h'
            @'
#include <string.h>
void *memset(void *d, int v, size_t n) {
    unsigned char *dst = d;
    while (n--) *dst++ = (unsigned char)v;
    return d;
}
void *memcpy(void *d, const void *s, size_t n) {
    unsigned char *dst = d;
    const unsigned char *src = s;
    while (n--) *dst++ = *src++;
    return d;
}
'@ | Set-Content -Encoding Ascii -LiteralPath 'runtime.c'
            @'
#pragma once
#define bool unsigned char
#define false 0
#define true 1
'@ | Set-Content -Encoding Ascii -LiteralPath 'stdbool.h'
            & $cc @flags /I. /GS- /Zl /c @sources runtime.c
            if ($LASTEXITCODE) { throw 'MSVC compilation failed.' }
            $linker = Join-Path (Split-Path -Parent $cc) 'link.exe'
            & $linker /nologo /nodefaultlib /subsystem:console /entry:main /out:tcp_test.exe test_app_tcp.obj ota_app.obj runtime.obj
        }
    } else {
        $flags = @($headers | ForEach-Object { "-I$_" })
        & $cc -std=c99 -Wall -Wextra @flags @sources -o tcp_test.exe
    }
    if ($LASTEXITCODE) { throw 'Network test build failed.' }
    & (Join-Path $work 'tcp_test.exe')
    if ($LASTEXITCODE) { throw "Check failed in test_app_tcp.c at line $LASTEXITCODE" }
    Write-Output 'PASS: F429 APP identity, framing, target filtering and Boot handoff.'
} finally {
    Pop-Location
    foreach ($file in 'stdint.h','string.h','stdbool.h','stddef.h','runtime.c','test_app_tcp.obj','ota_app.obj','runtime.obj','tcp_test.exe') {
        $path = Join-Path $work $file
        if (Test-Path -LiteralPath $path -PathType Leaf) { Remove-Item -LiteralPath $path }
    }
    [IO.Directory]::Delete($work, $false)
}
