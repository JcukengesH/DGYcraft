<#
.SYNOPSIS
    Builds both MinecraftTunnel components and runs every automated test suite.
.DESCRIPTION
    1. Java server plugin  -> gradle build (unit + JVM contract tests, jar)
    2. test vectors        -> gradle generateTestVectors (protocol/test-vectors.json)
    3. .NET client         -> dotnet build + dotnet test (unit + cross-language vectors)
    Exits non-zero on the first failure. Nothing is faked: if a step cannot run,
    the script fails loudly.
.PARAMETER Configuration
    Release (default) or Debug for the .NET side.
.PARAMETER SkipJava / SkipDotNet
    Run only one half.
#>
[CmdletBinding()]
param(
    [ValidateSet("Release", "Debug")] [string] $Configuration = "Release",
    [switch] $SkipJava,
    [switch] $SkipDotNet
)

$ErrorActionPreference = "Stop"
# Toolchains differ in console encoding (java UTF-8, gradle OEM on Windows);
# force UTF-8 so build output stays readable when redirected to a file.
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch { }
$root = Split-Path -Parent $MyInvocation.MyCommand.Path

function Step($name, $body) {
    Write-Host ""
    Write-Host "==> $name" -ForegroundColor Cyan
    & $body
    if ($LASTEXITCODE -ne 0) {
        Write-Host "!!! $name FAILED (exit $LASTEXITCODE)" -ForegroundColor Red
        exit $LASTEXITCODE
    }
}

# ---------- Java server plugin ----------
if (-not $SkipJava) {
    $gradle = $null
    foreach ($c in @(
        "$env:TEMP\opencode\tools\gradle\gradle-8.10.2\bin\gradle.bat",
        "$env:ProgramFiles\Gradle\bin\gradle.bat"
    )) {
        if (Test-Path $c) { $gradle = $c; break }
    }
    if (-not $gradle) {
        $cmd = Get-Command gradle -ErrorAction SilentlyContinue
        if ($cmd) { $gradle = $cmd.Source }
    }
    if (-not $gradle) {
        Write-Host "gradle not found - install Gradle 8.5+ or pass its path" -ForegroundColor Red
        exit 1
    }
    Write-Host "using $gradle"

    Push-Location "$root\server\MinecraftTunnel"
    # --no-daemon: a background Gradle daemon would outlive this script and keep
    # the console/stdout handle open, which makes redirected runs look frozen.
    Step "Java: build + tests" { & $gradle --no-daemon --console=plain build }
    Step "Java: regenerate shared test vectors" { & $gradle --no-daemon --console=plain generateTestVectors }
    & $gradle --stop *> $null   # clean up any daemon a previous run left behind
    Pop-Location

    $jar = Get-Item "$root\server\MinecraftTunnel\build\libs\MinecraftTunnel-*.jar" |
        Sort-Object LastWriteTime | Select-Object -Last 1
    Write-Host "plugin jar: $($jar.FullName) ($([math]::Round($jar.Length/1KB)) KiB)" -ForegroundColor Green
}

# ---------- .NET client ----------
if (-not $SkipDotNet) {
    $dotnet = "dotnet"
    if (-not (Get-Command $dotnet -ErrorAction SilentlyContinue)) {
        if (Test-Path "$env:ProgramFiles\dotnet\dotnet.exe") {
            $dotnet = "$env:ProgramFiles\dotnet\dotnet.exe"
        } else {
            Write-Host ".NET SDK 8 not found" -ForegroundColor Red; exit 1
        }
    }
    Push-Location $root
    Step ".NET: build ($Configuration)" {
        & $dotnet build "client\MinecraftTunnel.sln" -c $Configuration
    }
    Step ".NET: test" {
        & $dotnet test "client\MinecraftTunnel.Client.Tests" -c $Configuration --no-build
    }
    Pop-Location
}

Write-Host ""
Write-Host "ALL BUILD STEPS PASSED" -ForegroundColor Green
