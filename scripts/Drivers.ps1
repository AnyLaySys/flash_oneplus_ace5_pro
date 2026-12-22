function Use-Hive([string]$image, [string]$hiveName, [scriptblock]$action) {
    $mount = 'FLASH_' + [Guid]::NewGuid().ToString('N')
    [void](Invoke-Tool 'reg.exe' @('load',"HKLM\$mount",(Join-Path $image "Windows\System32\config\$hiveName")))
    try { & $action $mount }
    finally { [void](Invoke-Tool 'reg.exe' @('unload',"HKLM\$mount")) }
}
function Install-FlashCertificate([string]$image, [string]$firmware) {
    $path = Join-Path $firmware 'AnyLaySys.cer'
    $bytes = [IO.File]::ReadAllBytes($path)
    $hash = [Security.Cryptography.SHA256]::Create()
    try {
        if ([BitConverter]::ToString($hash.ComputeHash($bytes)).Replace('-','') -ne 'DA0C15C47F8511CE1D49CE3891D7760BF39AA68356E2ADD3E2C9C7043A7A56CC') { throw '驱动证书校验失败' }
    } finally { $hash.Dispose() }
    $cert = [Security.Cryptography.X509Certificates.X509Certificate2]::new($bytes)
    try {
        $blob = $cert.Export([Security.Cryptography.X509Certificates.X509ContentType]::SerializedCert)
        Use-Hive $image SOFTWARE { param($mount)
            foreach ($store in 'ROOT','TrustedPublisher') {
                $key = [Microsoft.Win32.Registry]::LocalMachine.CreateSubKey("$mount\Microsoft\SystemCertificates\$store\Certificates\$($cert.Thumbprint)")
                try {
                    $key.SetValue('Blob',$blob,[Microsoft.Win32.RegistryValueKind]::Binary)
                    if ([Convert]::ToBase64String($key.GetValue('Blob')) -cne [Convert]::ToBase64String($blob)) { throw "驱动证书回读失败：$store" }
                } finally { $key.Dispose() }
            }
        }
    } finally { $cert.Dispose() }
}
function Get-FlashPackage([IO.FileInfo]$inf, [string]$image, [string[]]$firmware = @()) {
    $name = $inf.BaseName
    $hashes = @{}
    foreach ($file in (@("$name.inf","$name.sys","$name.cat") + $firmware | Select-Object -Unique)) {
        $source = Join-Path $inf.DirectoryName $file
        if (-not (Test-Path -LiteralPath $source -PathType Leaf)) { throw "驱动包缺少：$source" }
        $hashes[$file] = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash
    }
    $repository = Join-Path $image 'Windows\System32\DriverStore\FileRepository'
    $packages = @(Get-ChildItem -LiteralPath $repository -Filter "$name.inf_arm64_*" -Directory | Where-Object {
        if ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) { return $false }
        foreach ($file in $hashes.Keys) {
            $target = Join-Path $_.FullName $file
            if (-not (Test-Path -LiteralPath $target -PathType Leaf) -or
                (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ne $hashes[$file]) { return $false }
        }
        return $true
    })
    if ($packages.Count -ne 1) { throw "无法唯一定位本次入库的驱动包：$name" }
    if ($packages[0].Name -notmatch '^\w+\.inf_arm64_[a-f0-9]+$') { throw "驱动目录名异常：$name" }
    return $packages[0].Name
}
function Register-FlashDriver([IO.FileInfo]$inf, [string]$image, [string]$display, [string[]]$firmware = @(), [string]$group = '', [int]$start = 3, [int]$errorControl = 1) {
    $name = $inf.BaseName
    $package = Get-FlashPackage $inf $image $firmware
    $driver = '\SystemRoot\System32\DriverStore\FileRepository\' + $package + "\$name.sys"
    Use-Hive $image SYSTEM { param($hive)
        $system = "HKLM\$hive"
        $select = Invoke-Tool 'reg.exe' @('query',($system+'\Select'))
        $default = [regex]::Match($select,'(?im)^\s*Default\s+REG_DWORD\s+0x([0-9a-f]+)\s*$')
        if (-not $default.Success) { $default = [regex]::Match($select,'(?im)^\s*Current\s+REG_DWORD\s+0x([0-9a-f]+)\s*$') }
        if (-not $default.Success) { throw '无法读取目标 SYSTEM 的启动 ControlSet' }
        $control = [Convert]::ToInt32($default.Groups[1].Value,16)
        if ($control -lt 1 -or $control -gt 999) { throw '目标 SYSTEM 的启动 ControlSet 无效' }
        $key = $system + ('\ControlSet{0:D3}\Services\' -f $control) + $name
        $values = @(
            @('Type','REG_DWORD','1'),
            @('Start','REG_DWORD',[string]$start),
            @('ErrorControl','REG_DWORD',[string]$errorControl),
            @('DisplayName','REG_SZ',$display),
            @('ImagePath','REG_EXPAND_SZ',$driver)
        )
        if ($group) { $values += ,@('Group','REG_SZ',$group) }
        foreach ($value in $values) {
            [void](Invoke-Tool 'reg.exe' @('add',$key,'/v',$value[0],'/t',$value[1],'/d',$value[2],'/f'))
        }
        $check = Invoke-Tool 'reg.exe' @('query',$key)
        foreach ($value in $values) {
            $expected = if ($value[1] -eq 'REG_DWORD') { '0x'+([int]$value[2]).ToString('x') } else { $value[2] }
            if ($check -notmatch ('(?im)^\s*'+[regex]::Escape($value[0])+'\s+'+$value[1]+'\s+'+[regex]::Escape($expected)+'\s*$')) { throw "驱动服务登记后验证失败：$($value[0])" }
        }
        Write-Host "已登记驱动路径：$driver"
    }
}

function Set-FlashBinding([hashtable]$infs, [string]$image) {
    $script = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'BindDrivers.ps1'))
    $dlls = 'JfpPanel.dll','JfpEngine.dll'
    $fp = $infs['jiiov_fp']
    $script = $script.Replace('@FP@',(Get-FlashPackage $fp $image $dlls)).Replace('@GH@',(Get-FlashPackage $infs['qcom_gh'] $image))
    $plugins = Join-Path $image 'Windows\System32\WinBioPlugIns'
    [void][IO.Directory]::CreateDirectory($plugins)
    foreach ($dll in $dlls) {
        $source = Join-Path $fp.DirectoryName $dll
        $target = Join-Path $plugins $dll
        if (!(Test-Path -LiteralPath $target)) { [IO.File]::Copy($source,$target) }
        if ((Get-FileHash -LiteralPath $target).Hash -ne (Get-FileHash -LiteralPath $source).Hash) { throw "WinBio 插件版本不一致：$dll" }
    }
    $path = Join-Path $image 'Windows\Panther\unattend.xml'
    $answer = [xml]::new()
    $answer.Load($path)
    $ns = [Xml.XmlNamespaceManager]::new($answer.NameTable)
    $ns.AddNamespace('u','urn:schemas-microsoft-com:unattend')
    $commands = $answer.SelectSingleNode('/u:unattend/u:settings[@pass="oobeSystem"]/u:component[@name="Microsoft-Windows-Shell-Setup"]/u:FirstLogonCommands',$ns)
    if (!$commands -or !$commands.SelectSingleNode('u:SynchronousCommand',$ns)) { throw '目标镜像缺少首次登录配置' }
    $line = 'cmd.exe /d /c powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "%SystemRoot%\System32\FlashBindDrivers.ps1"'
    $file = Join-Path $image 'Windows\System32\FlashBindDrivers.ps1'
    [IO.File]::WriteAllText($file,$script,[Text.Encoding]::UTF8)
    if ($line -notin $commands.SynchronousCommand.CommandLine) {
        $order = 1 + [int]($commands.SynchronousCommand.Order | Measure-Object -Maximum).Maximum
        $node = $commands.SynchronousCommand | Select-Object -First 1
        $item = $node.CloneNode($true)
        $item.Order = [string]$order
        $item.CommandLine = $line
        [void]$commands.AppendChild($item)
        $answer.Save($path)
    }
}

function Install-FlashCalibration([string]$firmware, [string]$id, [string]$image) {
    if ($id -notmatch '^[0-9A-F]{64}$') { throw '指纹校准设备标识无效' }
    $path = Join-Path $firmware "jv0301\$id.bin"
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) {
        Write-Host '未找到本机指纹校准文件，跳过恢复。使用 Windows Hello 指纹前需要校准。'
        return
    }
    $bytes = [IO.File]::ReadAllBytes($path)
    if ($bytes.Length -ne 141140 -or [BitConverter]::ToUInt32($bytes,0) -ne 0x3143564a -or
        [BitConverter]::ToUInt32($bytes,4) -ne 2048 -or [BitConverter]::ToUInt32($bytes,8) -ne 100 -or
        [BitConverter]::ToUInt32($bytes,12) -ne 0x5446) { throw 'JV0301 校准文件格式错误' }
    $hash = 2166136261L
    for ($i=0; $i -lt $bytes.Length-4; $i++) { $hash = (($hash -bxor $bytes[$i]) * 16777619L) -band 4294967295L }
    if ($hash -ne [BitConverter]::ToUInt32($bytes,$bytes.Length-4)) { throw 'JV0301 校准文件校验失败' }
    Use-Hive $image SOFTWARE { param($mount)
        $key = [Microsoft.Win32.Registry]::LocalMachine.CreateSubKey("$mount\HummerJfp\Native31")
        try {
            $key.SetValue('Calibration',$bytes,[Microsoft.Win32.RegistryValueKind]::Binary)
            $key.Flush()
            if ([Convert]::ToBase64String($key.GetValue('Calibration')) -cne [Convert]::ToBase64String($bytes)) { throw '指纹校准回读失败' }
        } finally { $key.Dispose() }
    }
    Write-Host '已恢复本机 JV0301 指纹校准并通过回读校验。'
}
