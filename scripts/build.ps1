param(
    [string]$OutDir = (Join-Path (Split-Path $PSScriptRoot -Parent) 'dist'),
    [string]$ExeName = '自助喝水&关机管家.exe',
    [switch]$SkipVerify
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) {
    throw "未找到 .NET Framework C# 编译器: $csc"
}

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$outExe = Join-Path $OutDir $ExeName
$resDir = Join-Path $root 'assets\resources'
$icoPath = Join-Path $root 'assets\AgentGuard.ico'
$srcCs = Join-Path $root 'src\AgentGuard.cs'

$cscArgs = @(
    '/nologo',
    '/optimize+',
    '/target:winexe',
    "/out:$outExe",
    "/win32icon:$icoPath",
    '/reference:System.Windows.Forms.dll',
    '/reference:System.Drawing.dll',
    '/reference:System.Web.Extensions.dll',
    '/reference:Microsoft.CSharp.dll',
    '/reference:System.Core.dll'
)

foreach ($file in Get-ChildItem $resDir -File) {
    $cscArgs += "/resource:$($file.FullName),$($file.Name)"
}
$cscArgs += $srcCs

& $csc @cscArgs
if ($LASTEXITCODE -ne 0) { throw "编译失败，退出码: $LASTEXITCODE" }

Copy-Item (Join-Path $root 'src\detect.js') (Join-Path $OutDir 'detect.js') -Force
Copy-Item (Join-Path $root 'config.example.json') (Join-Path $OutDir 'config.example.json') -Force
if (-not (Test-Path (Join-Path $OutDir 'config.json'))) {
    Copy-Item (Join-Path $root 'config.example.json') (Join-Path $OutDir 'config.json')
}

if (-not $SkipVerify) {
    & $outExe --verify
    if ($LASTEXITCODE -ne 0) { throw "内置自检失败，退出码: $LASTEXITCODE" }
}

Write-Host "构建完成: $outExe"
