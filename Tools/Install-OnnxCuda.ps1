# Windows x64 ONNX Runtime dependencies. No installation or PATH changes.
# Archive names and SHA-256 values from NVIDIA's redistribution manifests:
# https://developer.download.nvidia.com/compute/cuda/redist/redistrib_12.8.1.json
# https://developer.download.nvidia.com/compute/cudnn/redist/redistrib_9.10.2.json
param(
    [string]$CacheDirectory = (Join-Path $env:LOCALAPPDATA 'AiVisionStudio\OnnxCuda'),
    [string]$TargetDirectory = (Join-Path $PSScriptRoot '..\artifacts\onnx-cuda')
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$TargetDirectory = [IO.Path]::GetFullPath($TargetDirectory)
$CacheDirectory = [IO.Path]::GetFullPath($CacheDirectory)

# Keep in sync with CudaDependencies.SearchDirectories. Installed libraries stay in
# place. A multi-file component (cuDNN, cuBLAS, NVRTC) must be complete in ONE dir.
$search = @($env:ENS_CUDA_DLL_DIR -split ';')
foreach ($dir in ($env:CUDA_PATH -split ';')) {
    if ($dir.Trim()) { $search += [IO.Path]::Combine($dir.Trim(), 'bin') }
}
$search += $env:PATH -split ';'
foreach ($dir in ($env:HALCONROOT -split ';')) {
    if ($dir.Trim()) { $search += [IO.Path]::Combine($dir.Trim(), 'bin\x64-win64\thirdparty\cuda12_8') }
}
# Keep the target in the list even if a concurrent build has not created it yet.
$search = @($TargetDirectory) + @($search | ForEach-Object { $_.Trim() } |
    Where-Object { [IO.Path]::IsPathRooted($_) -and [IO.Directory]::Exists($_) } | Select-Object -Unique)

function Test-OnnxLibrary([string]$Path) {
    if (![IO.File]::Exists($Path)) { return $false }
    # Reject empty files and 32-bit DLLs without loading native code at build time.
    $reader = [IO.BinaryReader]::new([IO.File]::OpenRead($Path))
    try {
        if ($reader.BaseStream.Length -lt 4096 -or $reader.ReadUInt16() -ne 0x5A4D) { return $false }
        $reader.BaseStream.Position = 0x3C
        $offset = $reader.ReadUInt32()
        if ($offset + 6 -gt $reader.BaseStream.Length) { return $false }
        $reader.BaseStream.Position = $offset
        return $reader.ReadUInt32() -eq 0x4550 -and $reader.ReadUInt16() -eq 0x8664
    } finally { $reader.Dispose() }
}

function Get-OnnxArchiveHash([string]$Path) {
    $stream = [IO.File]::OpenRead($Path)
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '') }
    finally { $sha.Dispose(); $stream.Dispose() }
}

function Get-OnnxArchive($Product, $Component, $Archive, $Sha256) {
    $file = Join-Path $CacheDirectory "$Archive.zip"
    # Reuse archives from the previous manual installer as well.
    $legacy = Join-Path $env:TEMP "AiVisionStudio-CUDA-12.8.1\$Archive.zip"
    foreach ($path in $file, $legacy) {
        if ([IO.File]::Exists($path) -and (Get-OnnxArchiveHash $path) -eq $Sha256) {
            Write-Host "ONNX CUDA: using cached $Archive.zip"
            return $path
        }
    }

    [IO.Directory]::CreateDirectory($CacheDirectory) | Out-Null
    $uri = "https://developer.download.nvidia.com/compute/$Product/redist/$Component/windows-x86_64/$Archive.zip"
    $part = "$file.$([guid]::NewGuid()).part"
    try {
        Write-Host "ONNX CUDA: downloading $Archive.zip from NVIDIA"
        [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
        Invoke-WebRequest -Uri $uri -OutFile $part -UseBasicParsing
        if ((Get-OnnxArchiveHash $part) -ne $Sha256) {
            throw "SHA-256 mismatch for $Archive.zip"
        }
        Move-Item -LiteralPath $part -Destination $file -Force
        return $file
    } finally { [IO.File]::Delete($part) }
}

function Install-OnnxComponent($Product, $Component, $Version, $Sha256, [string[]]$Libraries) {
    foreach ($directory in $search) {
        $complete = $true
        foreach ($library in $Libraries) {
            $name = $library
            # All CUDA 12.x releases use the same NVRTC DLL name, but the builtins are versioned.
            if ($library -eq 'nvrtc-builtins64_128.dll') {
                $nvrtc = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $directory $Libraries[0]))
                if ($nvrtc.FileDescription -match '\b12\.(\d+)\.') {
                    $name = "nvrtc-builtins64_12$($Matches[1]).dll"
                }
            }
            if (!(Test-OnnxLibrary (Join-Path $directory $name))) { $complete = $false; break }
        }
        if ($complete) { return }
    }

    $archive = "$Component-windows-x86_64-$Version-archive"
    $path = Get-OnnxArchive $Product $Component $archive $Sha256
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Directory]::CreateDirectory($TargetDirectory) | Out-Null
    $zip = [IO.Compression.ZipFile]::OpenRead($path)
    try {
        foreach ($name in (@('LICENSE') + $Libraries)) {
            if ($name -eq 'LICENSE') {
                $entry = $zip.GetEntry("$archive/LICENSE")
                $dest = Join-Path $TargetDirectory "$Component-LICENSE.txt"
            } else {
                $entry = $zip.GetEntry("$archive/bin/$name")
                $dest = Join-Path $TargetDirectory $name
            }
            if (!$entry) { throw "Missing $name in $archive.zip" }
            $part = "$dest.$([guid]::NewGuid()).part"
            try {
                [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $part)
                if ($entry.Length -ne (Get-Item -LiteralPath $part).Length) { throw "Incomplete $name" }
                Move-Item -LiteralPath $part -Destination $dest -Force
            } finally { [IO.File]::Delete($part) }
        }
    } finally { $zip.Dispose() }
}

# Parallel VS/MSBuild nodes may share both the output directory and the ZIP cache.
$mutex = [Threading.Mutex]::new($false, 'Local\AiVisionStudio-OnnxCuda')
try {
    try { $null = $mutex.WaitOne() } catch [Threading.AbandonedMutexException] { }
    try {
        Install-OnnxComponent cuda cuda_cudart 12.8.90 '4a39058fd8519444a81cfc7ae055d136f48d1a31ffa41ae255b35b2edd61e13b' 'cudart64_12.dll'
        Install-OnnxComponent cuda libcufft 11.3.3.83 'cc6e0ba958cf23387b462017a24464c72bd901549046133f3d1ebcc3d7444c90' 'cufft64_11.dll'
        Install-OnnxComponent cuda libcublas 12.8.4.1 '57a470112cec7e112c95253dde8b3c7184d795dbd92b0bde77a4cb7f8c94c8aa' @(
            'cublas64_12.dll', 'cublasLt64_12.dll')
        Install-OnnxComponent cuda cuda_nvrtc 12.8.93 'a63302a077f0248a743a1a7caa7dbd80d0fac56c6cfa9c41fa05fac9b7e5eda5' @(
            'nvrtc64_120_0.dll', 'nvrtc-builtins64_128.dll')
        Install-OnnxComponent cudnn cudnn '9.10.2.21_cuda12' 'c1a4567d822ebda7373fa1f19255dff4942302de741f830160b6c7d1fb31af23' @(
            'cudnn64_9.dll', 'cudnn_graph64_9.dll', 'cudnn_ops64_9.dll', 'cudnn_cnn64_9.dll',
            'cudnn_adv64_9.dll', 'cudnn_heuristic64_9.dll', 'cudnn_engines_precompiled64_9.dll',
            'cudnn_engines_runtime_compiled64_9.dll')
        Write-Host 'ONNX CUDA: all runtime components available.'
    } finally { $mutex.ReleaseMutex() }
} catch {
    throw "ONNX CUDA: $($_.Exception.Message) Check the connection or build without automatic downloads using -p:OnnxCudaAutoDownload=false."
} finally { $mutex.Dispose() }
