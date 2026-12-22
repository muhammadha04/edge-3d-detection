# Cuts an APK into 10 MB parts + manifest.json (sha256, size, build time) for transfer to the publishing machine.
param([string]$Apk, [string]$OutDir, [int]$PartMB = 10)
$ErrorActionPreference = 'Stop'
if (Test-Path $OutDir) { Remove-Item -Recurse -Force $OutDir }
New-Item -ItemType Directory -Path $OutDir | Out-Null
$bytes = [System.IO.File]::ReadAllBytes($Apk)
$part = $PartMB * 1024 * 1024
$n = [math]::Ceiling($bytes.Length / $part)
for ($i = 0; $i -lt $n; $i++) {
    $len = [math]::Min($part, $bytes.Length - $i * $part)
    $buf = New-Object byte[] $len
    [Array]::Copy($bytes, $i * $part, $buf, 0, $len)
    [System.IO.File]::WriteAllBytes((Join-Path $OutDir ('apk.part{0:D3}' -f $i)), $buf)
}
$sha = (Get-FileHash -Algorithm SHA256 $Apk).Hash.ToLower()
$info = Join-Path (Split-Path $Apk -Parent) '..\Assets\QuestDetect3D\Resources\qd3d_buildinfo.json'
$build = if (Test-Path $info) { Get-Content $info -Raw | ConvertFrom-Json } else { $null }
@{ sha256 = $sha; bytes = $bytes.Length; parts = $n; built = (Get-Item $Apk).LastWriteTimeUtc.ToString('o'); buildinfo = $build } |
    ConvertTo-Json -Depth 4 | Set-Content -Encoding utf8 (Join-Path $OutDir 'manifest.json')
Write-Host "  $n parts, sha256 $sha"
