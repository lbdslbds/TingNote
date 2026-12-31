param([switch]$LocalRuntime)
$ErrorActionPreference = 'Stop'
# Keep local self-contained builds separate from the Native AOT release.
$suffix = if ($LocalRuntime) { '-local' } else { '' }
$folder = Join-Path $PSScriptRoot "..\artifacts\portable$suffix"
$zip = Join-Path $PSScriptRoot "..\artifacts\TingNote-win-x64$suffix.zip"
foreach ($file in @('TingNote.exe','Microsoft.UI.Xaml.dll','sherpa-onnx-c-api.dll','onnxruntime.dll','Assets\AppIcon.ico',
    'openvino.dll','openvino_c.dll','openvino_onnx_frontend.dll','openvino_intel_npu_plugin.dll',
    'openvino_intel_gpu_plugin.dll','openvino_intel_cpu_plugin.dll','tbb12.dll','notices\OpenVINO\docs\licensing\LICENSE')) {
    if (!(Test-Path -LiteralPath (Join-Path $folder $file))) { throw "Missing $file" }
}
$resources = Get-ChildItem $folder -File | Where-Object { $_.Extension -in '.pri', '.xbf' }
$resources | ForEach-Object { Write-Output "$($_.Name) $($_.Length)" }
if (!($resources | Where-Object { $_.Name -in 'TingNote.pri','resources.pri' -and $_.Length -gt 0 })) {
    Get-ChildItem "$PSScriptRoot\..\bin","$PSScriptRoot\..\obj" -Recurse -File -Include '*.pri','*.xbf' |
        ForEach-Object { Write-Output $_.FullName }
    throw "Application resource index missing"
}
$exe = Get-Item (Join-Path $folder TingNote.exe)
if ($LocalRuntime) {
    foreach ($file in @('coreclr.dll','TingNote.dll','TingNote.Core.dll','TingNote.runtimeconfig.json')) {
        if (!(Test-Path -LiteralPath (Join-Path $folder $file))) { throw "Missing $file" }
    }
} elseif ($exe.Length -lt 1MB -or (Test-Path (Join-Path $folder 'coreclr.dll'))) { throw 'Expected a Native AOT executable.' }
Copy-Item -LiteralPath "$PSScriptRoot\..\README.md" -Destination $folder
Copy-Item -LiteralPath "$PSScriptRoot\..\THIRD-PARTY-NOTICES.md" -Destination $folder
Copy-Item -Path "$PSScriptRoot\..\notices\*" -Destination (Join-Path $folder 'notices') -Recurse -Force
$packages = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $HOME '.nuget\packages' }
$assets = Get-Content "$PSScriptRoot\..\obj\project.assets.json" -Raw | ConvertFrom-Json -AsHashtable
foreach ($package in $assets.libraries.Keys) {
    if ($package -notmatch '^Microsoft\.(WindowsAppSDK\.|Web\.WebView2)') { continue }
    $path = Join-Path $packages $assets.libraries[$package].path
    foreach ($name in 'license.txt','NOTICE.txt','LICENSE.md') {
        $notice = Join-Path $path $name
        if (Test-Path -LiteralPath $notice) {
            $target = ($package.Replace('/','-')) + '-' + $name
            Copy-Item -LiteralPath $notice -Destination (Join-Path $folder "notices\$target")
        }
    }
}
$unexpected = Get-ChildItem $folder -Recurse -File -Force | Where-Object {
    $_.Extension -in @('.onnx','.model','.blob','.cl_cache','.wav','.bz2','.pfx','.key','.jsonl',
        '.safetensors','.pt','.pth','.ckpt','.bin') -or $_.Name -like '*.onnx.data' -or
    $_.Name -like '*.safetensors.*' -or $_.Name -in @('tokens.txt','settings.json') -or
    $_.FullName -match '[\\/](Models|ReuseCache)[\\/]'
}
if ($unexpected) { throw "Private data or models found in publish folder: $unexpected" }
[IO.Compression.ZipFile]::CreateFromDirectory((Resolve-Path -LiteralPath $folder).Path, $zip, 'Optimal', $false)
$hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash
"$hash  $([IO.Path]::GetFileName($zip))" | Set-Content -LiteralPath "$zip.sha256" -Encoding ascii
Write-Output "SHA256 $hash"
Write-Output "Executable $($exe.Length) bytes. ZIP $((Get-Item $zip).Length) bytes. No model or recording files."
