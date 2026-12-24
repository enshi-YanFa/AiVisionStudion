# Windows x64 with HALCON cuda12_8 (cuBLAS + cuDNN): add the two missing ONNX Runtime libraries.
# Run once before building. No system install, admin rights or PATH changes.
# Source: https://developer.download.nvidia.com/compute/cuda/redist/redistrib_12.8.1.json
param([string]$CacheDirectory = (Join-Path $env:TEMP 'AiVisionStudio-CUDA-12.8.1'))

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$target = Join-Path $PSScriptRoot '..\artifacts\onnx-cuda'
New-Item -ItemType Directory -Force -Path $CacheDirectory, $target | Out-Null

function Install-OnnxRuntimeLibrary($Component, $Version, $Dll, $Sha256) {
    $archive = "$Component-windows-x86_64-$Version-archive"
    $file = Join-Path $CacheDirectory "$archive.zip"
    if (-not (Test-Path -LiteralPath $file) -or (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $Sha256) {
        $uri = "https://developer.download.nvidia.com/compute/cuda/redist/$Component/windows-x86_64/$archive.zip"
        Invoke-WebRequest -Uri $uri -OutFile $file -UseBasicParsing
    }
    if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $Sha256) {
        throw "SHA-256 mismatch: $file"
    }
    $zip = [System.IO.Compression.ZipFile]::OpenRead($file)
    try {
        [System.IO.Compression.ZipFileExtensions]::ExtractToFile(
            $zip.GetEntry("$archive/bin/$Dll"), (Join-Path $target $Dll), $true)
        [System.IO.Compression.ZipFileExtensions]::ExtractToFile(
            $zip.GetEntry("$archive/LICENSE"), (Join-Path $target "$Component-LICENSE.txt"), $true)
    } finally {
        $zip.Dispose()
    }
}

Install-OnnxRuntimeLibrary cuda_cudart 12.8.90 cudart64_12.dll '4a39058fd8519444a81cfc7ae055d136f48d1a31ffa41ae255b35b2edd61e13b'
Install-OnnxRuntimeLibrary libcufft 11.3.3.83 cufft64_11.dll 'cc6e0ba958cf23387b462017a24464c72bd901549046133f3d1ebcc3d7444c90'
Get-ChildItem -LiteralPath $target -File
