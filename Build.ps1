param([ValidateSet('win-x64','win-arm64')][string]$Runtime = 'win-x64')
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
function Compare-Payload($source, $target) {
    $files = @(Get-ChildItem -LiteralPath $source -Recurse -File)
    $root = (Resolve-Path -LiteralPath $source).Path
    if (!$files.Count -or $files.Count -ne @(Get-ChildItem -LiteralPath $target -Recurse -File).Count) { throw "Incomplete package: $target" }
    foreach ($file in $files) {
        $path = Join-Path $target $file.FullName.Substring($root.Length + 1)
        if ((Get-FileHash -LiteralPath $path).Hash -ne (Get-FileHash -LiteralPath $file.FullName).Hash) { throw "Mismatch: $path" }
    }
    Write-Host "Verified $target ($($files.Count) files)"
}
try {
    foreach ($name in 'Android.sh','CaptureModem.sh','Flash.sh','Inspect.sh','Windows.ps1','Rec.ps1','RecIdentity.ps1','RecSession.cs','Bcd.ps1','BindDrivers.ps1','Drivers.ps1','Partition.cs','Console.cs','ConsoleOutput.cs','Tool.cs','回安卓.cmd') {
        if (!(Test-Path -LiteralPath "scripts\$name" -PathType Leaf)) { throw "Missing script: $name" }
    }
    $previous = $null
    $apps = 'battery','emulation','scr-off','telephony','usb'
    $woa = '..\..\WoA\out'
    if (Test-Path "$woa\drv") {
        Compare-Payload "$woa\drv" drv
        if (Test-Path "$woa\jfp-adapter") {
            foreach ($file in 'JfpPanel.dll','JfpEngine.dll') {
                if ((Get-FileHash "$woa\jfp-adapter\$file").Hash -ne (Get-FileHash "drv\jiiov-fp\$file").Hash) { throw "Stale adapter: $file" }
            }
        }
    }
    if (Test-Path "$woa\app") {
        foreach ($package in $apps) {
            Compare-Payload "$woa\app\$package" "app\$package"
        }
    }
    $out = "publish\$Runtime"
    $stage = "$out-$([Guid]::NewGuid().ToString('N'))"
    dotnet publish src\Flash.App -c Release -r $Runtime --self-contained true -o $stage -p:NuGetAudit=false
    if ($LASTEXITCODE -or !(Test-Path "$stage\Flash.exe" -PathType Leaf)) { throw 'Publish failed' }
    if ((Get-FileHash config.json).Hash -ne (Get-FileHash "$stage\config.json").Hash) { throw 'Configuration mismatch' }
    foreach ($name in 'fw','drv','adb') { Compare-Payload $name "$stage\$name" }
    foreach ($package in $apps) { Compare-Payload "app\$package" "$stage\app\$package" }
    if (Test-Path $out) {
        $previous = "$stage-old"
        Move-Item -LiteralPath $out -Destination $previous
    }
    try { Move-Item -LiteralPath $stage -Destination $out }
    catch {
        if ($previous) { Move-Item -LiteralPath $previous -Destination $out }
        throw
    }
    if ($previous) { Remove-Item -LiteralPath $previous -Force -Recurse -ErrorAction Continue }
    Write-Host "Published: $PSScriptRoot\$out\Flash.exe"
} finally { Pop-Location }
