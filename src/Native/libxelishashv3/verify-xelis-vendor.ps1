# Verify the reviewed Xelis HashV3 vendor snapshot without requiring Bash on Windows.
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$ExpectedUpstreamCommit = '148d3e946075eb6a43c082bc9766699248f55f5a'
$ExpectedUpstreamCoreSha256 = 'c6003e07ca123a863a87543443640534847f10434b01e4d11bdf140a6953490e'
$ExpectedBuildInputsSha256 = '568cdaa8565d42a15dc6359f43d1b8904965aea6e481f163b72d37c79f3c4140'
$SourceDir = (Resolve-Path -LiteralPath $PSScriptRoot).Path.TrimEnd('\', '/')
$Core = Join-Path $SourceDir 'xelis_hash_v3.c'

$CoreSha256 = (Get-FileHash -LiteralPath $Core -Algorithm SHA256).Hash.ToLowerInvariant()
if($CoreSha256 -ne $ExpectedUpstreamCoreSha256) {
    throw "Xelis HashV3 core drifted from xelis-project/xelis-hash commit $ExpectedUpstreamCommit (expected $ExpectedUpstreamCoreSha256, got $CoreSha256)"
}

$RelativeFiles = [System.Collections.Generic.List[string]]::new()
foreach($File in Get-ChildItem -LiteralPath $SourceDir -Recurse -File) {
    $Relative = $File.FullName.Substring($SourceDir.Length).TrimStart('\', '/').Replace('\', '/')
    if($Relative.Split('/') -contains 'build') {
        continue
    }

    $Name = $File.Name
    $Extension = $File.Extension.ToLowerInvariant()
    if($Name -eq 'CMakeLists.txt' -or $Extension -in @('.c', '.h', '.s', '.asm')) {
        $RelativeFiles.Add($Relative)
    }
}

$Files = $RelativeFiles.ToArray()
[Array]::Sort($Files, [StringComparer]::Ordinal)
$Hasher = [Security.Cryptography.IncrementalHash]::CreateHash([Security.Cryptography.HashAlgorithmName]::SHA256)
try {
    foreach($Relative in $Files) {
        $Path = Join-Path $SourceDir ($Relative.Replace('/', [IO.Path]::DirectorySeparatorChar))
        $Digest = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
        $Record = [Text.Encoding]::UTF8.GetBytes("$Relative`0$Digest`n")
        $Hasher.AppendData($Record)
    }

    $BuildInputsSha256 = ([BitConverter]::ToString($Hasher.GetHashAndReset())).Replace('-', '').ToLowerInvariant()
}
finally {
    $Hasher.Dispose()
}

if($BuildInputsSha256 -ne $ExpectedBuildInputsSha256) {
    throw "Xelis HashV3 build-input manifest drifted (expected $ExpectedBuildInputsSha256, got $BuildInputsSha256)"
}

Write-Host "Verified Xelis HashV3 vendor commit $ExpectedUpstreamCommit and reviewed build inputs."
