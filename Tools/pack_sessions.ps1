# Bundles each session folder that has depth into an uncompressed tar (tar.exe ships with Windows 10+) and splits it
# into 9 MB parts: Data\QD3D\packs\<session>.tar.000, .001, ... plus a manifest with sizes. Sessions are only read.
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$sessions = Join-Path $root "Data\QD3D\sessions"
$packs = Join-Path $root "Data\QD3D\packs"
New-Item -ItemType Directory -Force -Path $packs | Out-Null
$partSize = 9MB
$manifest = @()
foreach ($s in Get-ChildItem -Directory $sessions) {
    $depth = Join-Path $s.FullName "depth"
    if (-not (Test-Path $depth) -or -not (Get-ChildItem $depth -File | Select-Object -First 1)) { continue }
    $tar = Join-Path $packs ($s.Name + ".tar")
    if (Test-Path ($tar + ".000")) { Write-Host "skip (already packed) $($s.Name)"; continue }
    Write-Host "packing $($s.Name)"
    & tar.exe -cf $tar -C $sessions $s.Name
    $in = [System.IO.File]::OpenRead($tar)
    $buf = New-Object byte[] $partSize
    $i = 0
    while (($n = $in.Read($buf, 0, $buf.Length)) -gt 0) {
        $part = "{0}.{1:D3}" -f $tar, $i
        $out = [System.IO.File]::Create($part)
        $out.Write($buf, 0, $n)
        $out.Close()
        $i++
    }
    $len = $in.Length
    $in.Close()
    Remove-Item $tar
    $manifest += "{0}`t{1}`t{2}" -f $s.Name, $len, $i
}
$manifest | Add-Content (Join-Path $packs "manifest.tsv")
Write-Host "packs in $packs"
