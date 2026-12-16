# Kasmilos — сборка автономного установщика.
# Публикует Core, Guard и UiAgent во временную папку, упаковывает их в
# src\Kasmilos.Setup\Assets\payload.zip, собирает KasmilosSetup.exe одним файлом
# (или KasmilosSetup-dev.exe при -DevMode) в dist\ и удаляет все временные артефакты.
# Релизный установщик получает имя с версией: KasmilosSetup-0.9.1.exe.
#
# -DevMode сохраняет установщик под отдельным именем; отладочная кнопка остановки
# служб доступна только в Debug-сборках и в Release-установщик не попадает.

[CmdletBinding()]
param(
    [switch]$DevMode
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$setupProject = Join-Path $repoRoot 'src\Kasmilos.Setup\Kasmilos.Setup.csproj'
$payloadPath = Join-Path $repoRoot 'src\Kasmilos.Setup\Assets\payload.zip'
$distDir = Join-Path $repoRoot 'dist'
$tempDir = Join-Path $env:TEMP ('kasmilos-payload-' + [Guid]::NewGuid().ToString('N'))
$payloadRoot = Join-Path $tempDir 'payload'

$projects = @(
    (Join-Path $repoRoot 'src\Kasmilos.Core\Kasmilos.Core.csproj'),
    (Join-Path $repoRoot 'src\Kasmilos.Guard\Kasmilos.Guard.csproj'),
    (Join-Path $repoRoot 'src\Kasmilos.UiAgent\Kasmilos.UiAgent.csproj')
)

function Invoke-DotNet {
    param([string[]]$Arguments)

    Write-Host "  dotnet $($Arguments -join ' ')" -ForegroundColor DarkGray
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet $($Arguments[0]) завершился с кодом $LASTEXITCODE"
    }
}

Write-Host '==> Сборка установщика Kasmilos' -ForegroundColor Cyan

try {
    New-Item -ItemType Directory -Path $payloadRoot -Force | Out-Null

    Write-Host '==> Публикация Core, Guard и UiAgent (self-contained, общий рантайм)' -ForegroundColor Cyan
    foreach ($project in $projects) {
        Invoke-DotNet -Arguments @(
            'publish', $project,
            '-c', 'Release',
            '-r', 'win-x64',
            '--self-contained', 'true',
            '-o', $payloadRoot,
            '-p:DebugType=none',
            '-p:DebugSymbols=false',
            '-p:SatelliteResourceLanguages=en%3Bru'
        )
    }

    $forbiddenExtensions = @('.key', '.pem', '.pfx', '.snk')
    $forbiddenNames = @('launchSettings.json', 'appsettings.Development.json')

    Write-Host '==> Очистка payload (pdb/xml, секреты/dev-конфиги, лишние платформы runtimes)' -ForegroundColor Cyan
    Get-ChildItem -LiteralPath $payloadRoot -Recurse -File -ErrorAction SilentlyContinue |
        Where-Object {
            $_.Extension -in '.pdb', '.xml' -or
            $_.Extension -in $forbiddenExtensions -or
            $_.Name -in $forbiddenNames
        } |
        Remove-Item -Force
    $runtimesDir = Join-Path $payloadRoot 'runtimes'
    if (Test-Path -LiteralPath $runtimesDir) {
        Get-ChildItem -LiteralPath $runtimesDir -Directory -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -notin @('win', 'win-x64') } |
            Remove-Item -Recurse -Force
    }

    $leakedFiles = @(
        Get-ChildItem -LiteralPath $payloadRoot -Recurse -File -ErrorAction SilentlyContinue |
            Where-Object {
                $_.Extension -in $forbiddenExtensions -or
                $_.Name -in $forbiddenNames
            }
    )
    if ($leakedFiles.Count -gt 0) {
        $leakedList = ($leakedFiles | ForEach-Object { $_.FullName }) -join ', '
        throw "Обнаружены запрещённые файлы в payload staging: $leakedList"
    }

    Write-Host '==> Упаковка payload.zip' -ForegroundColor Cyan
    New-Item -ItemType Directory -Path (Split-Path -Parent $payloadPath) -Force | Out-Null
    if (Test-Path -LiteralPath $payloadPath) {
        Remove-Item -LiteralPath $payloadPath -Force
    }

    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    # SmallestSize есть только в .NET Core / PowerShell 7; в Windows PowerShell 5.1 остаётся Optimal.
    $compressionLevel = [System.IO.Compression.CompressionLevel]::Optimal
    if ([Enum]::GetNames([System.IO.Compression.CompressionLevel]) -contains 'SmallestSize') {
        $compressionLevel = [System.IO.Compression.CompressionLevel]::SmallestSize
    }
    $zip = [System.IO.Compression.ZipFile]::Open($payloadPath, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        Get-ChildItem -LiteralPath $payloadRoot -Recurse -File | ForEach-Object {
            $entryName = $_.FullName.Substring($payloadRoot.Length + 1).Replace('\', '/')
            [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $zip,
                $_.FullName,
                $entryName,
                $compressionLevel) | Out-Null
        }
    }
    finally {
        $zip.Dispose()
    }

    $installerName = if ($DevMode) { 'KasmilosSetup-dev.exe' } else { 'KasmilosSetup-0.9.1.exe' }
    Write-Host "==> Публикация установщика ($installerName)" -ForegroundColor Cyan
    if (Test-Path -LiteralPath $distDir) {
        Remove-Item -LiteralPath $distDir -Recurse -Force
    }

    New-Item -ItemType Directory -Path $distDir -Force | Out-Null
    Invoke-DotNet -Arguments @(
        'publish', $setupProject,
        '-c', 'Release',
        '-r', 'win-x64',
        '--self-contained', 'true',
        '-p:PublishSingleFile=true',
        '-p:IncludeNativeLibrariesForSelfExtract=true',
        '-p:EnableCompressionInSingleFile=true',
        '-p:DebugType=none',
        '-p:DebugSymbols=false',
        '-p:SatelliteResourceLanguages=en%3Bru',
        '-o', $distDir
    )

    $publishedExe = Join-Path $distDir 'Kasmilos.Setup.exe'
    if (-not (Test-Path -LiteralPath $publishedExe)) {
        throw "Ожидался $publishedExe, но файл не создан"
    }

    $exePath = Join-Path $distDir $installerName
    Move-Item -LiteralPath $publishedExe -Destination $exePath -Force

    # В dist остаётся только готовый установщик.
    Get-ChildItem -LiteralPath $distDir -Filter '*.pdb' -File -ErrorAction SilentlyContinue |
        Remove-Item -Force

    $payloadSizeMb = [math]::Round((Get-Item -LiteralPath $payloadPath).Length / 1MB, 1)
    $sizeMb = [math]::Round((Get-Item -LiteralPath $exePath).Length / 1MB, 1)
    Write-Host "==> Размер payload.zip: $payloadSizeMb МБ" -ForegroundColor Cyan
    Write-Host "==> Размер установщика: $sizeMb МБ" -ForegroundColor Cyan
    Write-Host "==> Готово: $exePath ($sizeMb МБ)" -ForegroundColor Green
}
finally {
    if (Test-Path -LiteralPath $tempDir) {
        Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }

    if (Test-Path -LiteralPath $payloadPath) {
        Remove-Item -LiteralPath $payloadPath -Force -ErrorAction SilentlyContinue
    }
}
