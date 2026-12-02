<#
.SYNOPSIS
    Arma el instalador propio: StrataUI.Setup.exe con la app comprimida (LZMA) pegada al final.
.DESCRIPTION
    Lo llama build-installer.ps1 con la app ya publicada. Los archivos se ordenan por extensión
    (los parecidos quedan juntos y comprimen mejor) y se reparten en bloques de tamaño parecido que
    el instalador descomprime en paralelo. Formato: ver installer\Strata.Setup\Payload.cs.
    Usa xz.exe (viene con Git para Windows) para comprimir.
.EXAMPLE
    .\scripts\pack-setup.ps1 -Source artifacts\publish -Version 1.63.0 -Output artifacts\StrataUI-Setup-1.63.0.exe
#>
param(
    [Parameter(Mandatory)] [string]$Source,
    [Parameter(Mandatory)] [string]$Version,
    [Parameter(Mandatory)] [string]$Output,
    [string[]]$Extra = @(),
    [int]$Blocks = 4,
    [int]$DictMiB = 16
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$Source = (Resolve-Path $Source).Path.TrimEnd('\')

$xz = @(
    (Get-Command xz.exe -ErrorAction SilentlyContinue).Source,
    "$env:ProgramFiles\Git\mingw64\bin\xz.exe",
    "$env:ProgramFiles\Git\usr\bin\xz.exe",
    "$env:LOCALAPPDATA\Programs\Git\mingw64\bin\xz.exe"
) | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
if (-not $xz) { throw 'Falta xz.exe (viene con Git para Windows: winget install Git.Git)' }

# El instalador en sí: .NET Framework 4.8 (ya viene en Windows), pesa unos cientos de KB.
$stubDir = Join-Path $root 'artifacts\setup-build'
if (Test-Path $stubDir) { Remove-Item $stubDir -Recurse -Force }
dotnet build (Join-Path $root 'installer\Strata.Setup\Strata.Setup.csproj') -c Release -o $stubDir -nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'La compilación del instalador falló.' }
$stub = Join-Path $stubDir 'StrataUI.Setup.exe'

# Archivos: los de la app y los extra (a la raíz), ordenados por extensión y ruta.
$files = @(Get-ChildItem $Source -Recurse -File | ForEach-Object {
    [pscustomobject]@{ Full = $_.FullName; Rel = $_.FullName.Substring($Source.Length + 1); Length = $_.Length }
})
foreach ($e in $Extra) {
    $item = Get-Item $e
    $files += [pscustomobject]@{ Full = $item.FullName; Rel = $item.Name; Length = $item.Length }
}
$files = $files | Sort-Object { [IO.Path]::GetExtension($_.Rel).ToLowerInvariant() }, { $_.Rel.ToLowerInvariant() }
$total = ($files | Measure-Object Length -Sum).Sum

# Reparto en bloques por tamaño, respetando el orden.
$work = Join-Path $root 'artifacts\setup-pack'
if (Test-Path $work) { Remove-Item $work -Recurse -Force }
New-Item -ItemType Directory $work | Out-Null
$target = [math]::Ceiling($total / $Blocks)
$groups = @(); $current = @(); $size = 0
foreach ($f in $files) {
    if ($size -ge $target -and $groups.Count -lt $Blocks - 1) { $groups += , $current; $current = @(); $size = 0 }
    $current += $f; $size += $f.Length
}
$groups += , $current

Write-Host ("Comprimiendo {0} archivos ({1:N1} MB) en {2} bloques..." -f $files.Count, ($total / 1MB), $groups.Count)
$jobs = @()
for ($i = 0; $i -lt $groups.Count; $i++) {
    $raw = Join-Path $work "block$i.raw"
    $out = [IO.File]::Create($raw)
    foreach ($f in $groups[$i]) {
        $in = [IO.File]::OpenRead($f.Full)
        $in.CopyTo($out)
        $in.Dispose()
    }
    $out.Dispose()
    $jobs += Start-Process $xz -ArgumentList "--format=raw --lzma1=preset=9e,dict=${DictMiB}MiB -k -f -T1 -S .lzma `"$raw`"" `
        -NoNewWindow -PassThru
}
$jobs | Wait-Process
foreach ($j in $jobs) { if ($j.ExitCode -ne 0) { throw "xz falló ($($j.ExitCode))" } }

# Índice (preset 9e: lc=3 lp=0 pb=2).
$index = [Text.StringBuilder]::new()
[void]$index.Append("version`t$Version`n")
[void]$index.Append("lzma`t3`t0`t2`t$($DictMiB * 1MB)`n")
for ($i = 0; $i -lt $groups.Count; $i++) {
    $raw = Join-Path $work "block$i.raw"
    $hash = (Get-FileHash $raw -Algorithm SHA256).Hash
    [void]$index.Append("block`t$((Get-Item $raw).Length)`t$((Get-Item "$raw.lzma").Length)`t$hash`n")
}
for ($i = 0; $i -lt $groups.Count; $i++) {
    foreach ($f in $groups[$i]) { [void]$index.Append("file`t$i`t$($f.Length)`t$($f.Rel)`n") }
}

$out = [IO.File]::Create($Output)
try {
    $in = [IO.File]::OpenRead($stub); $in.CopyTo($out); $in.Dispose()
    $stubLength = $out.Length
    for ($i = 0; $i -lt $groups.Count; $i++) {
        $in = [IO.File]::OpenRead((Join-Path $work "block$i.raw.lzma")); $in.CopyTo($out); $in.Dispose()
    }
    $bytes = [Text.Encoding]::UTF8.GetBytes($index.ToString())
    $out.Write($bytes, 0, $bytes.Length)
    $out.Write([BitConverter]::GetBytes([long]$stubLength), 0, 8)
    $out.Write([BitConverter]::GetBytes([int]$bytes.Length), 0, 4)
    $magic = [Text.Encoding]::ASCII.GetBytes('STRATAPK')
    $out.Write($magic, 0, 8)
}
finally { $out.Dispose() }
Remove-Item $work, $stubDir -Recurse -Force
