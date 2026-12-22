param(
    [Parameter(Mandatory=$true)][string]$RequestPath,
    [Parameter(Mandatory=$true)][string]$ResultPath
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$OutputEncoding = [Console]::OutputEncoding
Add-Type -Path (Join-Path $PSScriptRoot 'Partition.cs') -ReferencedAssemblies @([ComponentModel.Win32Exception].Assembly.Location, [Collections.Generic.HashSet[Guid]].Assembly.Location)
Add-Type -Path @((Join-Path $PSScriptRoot 'Tool.cs'), (Join-Path $PSScriptRoot 'Console.cs'), (Join-Path $PSScriptRoot 'ConsoleOutput.cs')) -ReferencedAssemblies @([Diagnostics.Process].Assembly.Location, [Text.RegularExpressions.Regex].Assembly.Location)
. (Join-Path $PSScriptRoot 'RecIdentity.ps1')
. (Join-Path $PSScriptRoot 'Bcd.ps1')
. (Join-Path $PSScriptRoot 'Drivers.ps1')

function Invoke-Tool([string]$Name, [string[]]$Arguments) {
    $exe = Join-Path ([Environment]::GetFolderPath('System')) $Name
    Write-Host ('> ' + $Name + ' ' + (($Arguments | ForEach-Object { [FlashTool]::Display($_) }) -join ' '))
    return [FlashTool]::Run($exe, $Arguments)
}
function Disk-Info($d, [byte[]]$layout) {
    $id = [FlashDisk]::GuidAt($layout,8).ToString()
    $parts = @([FlashDisk]::Rows($layout) | ForEach-Object {
        [pscustomobject]@{Name=$_.Name;BlockPath='';Number=$_.Number;Offset=$_.Offset;Size=$_.Size;Guid=$_.Id.ToString()}
    })
    $start = [BitConverter]::ToInt64($layout,24)
    [pscustomobject]@{Number=[int]$d.Number;Serial=[string]$d.SerialNumber;UniqueId=[string]$d.UniqueId;
        GptId=$id;FriendlyName=[string]$d.FriendlyName;Size=[long]$d.Size;
        Layout=[pscustomobject]@{BlockPath='';Size=[long]$d.Size;SectorSize=[int]$d.LogicalSectorSize;
            GptId=$id;Partitions=$parts;UsableStart=$start;UsableEnd=($start+[BitConverter]::ToInt64($layout,32))}}
}
function Test-Disk($d, $plan = $null) {
    if ($d.IsBoot -or $d.IsSystem -or $d.IsOffline -or $d.IsReadOnly -or $d.PartitionStyle -ne 'GPT' -or $d.LogicalSectorSize -ne 4096) { return $false }
    if ($d.BusType -eq 'iSCSI') {
        if (([string]$d.SerialNumber).Trim() -ne 'ACE5PRO000000001') { return $false }
        $rec = Get-Rec
        if (!$rec -or $rec.Number -ne $d.Number -or $rec.ReadOnly -or $rec.Offline) { return $false }
    }
    return !$plan -or ($d.Size -eq $plan.DiskSize -and $d.SerialNumber -eq $plan.Serial -and $d.UniqueId -eq $plan.UniqueId -and
        $d.FriendlyName -eq $plan.FriendlyName -and $d.LogicalSectorSize -eq $plan.SectorSize)
}
function Assert-Layout($plan, [byte[]]$layout) {
    if (!(Test-Disk (Get-Disk -Number $plan.DiskNumber) $plan)) { throw '目标磁盘身份或状态已变化' }
    [FlashDisk]::Verify($plan.DiskNumber,$layout)
}
function New-Plan($d, $settings) {
    $before = [FlashDisk]::ReadLayout($d.Number)
    $after = [FlashDisk]::Plan($before,$d.LogicalSectorSize,$d.Size,([long]$settings.UserdataBytes),([long]$settings.EspBytes),$settings.InstallMode)
    [pscustomobject]@{DiskNumber=[int]$d.Number;DiskSize=[long]$d.Size;SectorSize=[int]$d.LogicalSectorSize;
        Serial=[string]$d.SerialNumber;UniqueId=[string]$d.UniqueId;FriendlyName=[string]$d.FriendlyName;
        Before=$before;After=$after;InstallMode=$settings.InstallMode}
}
function Write-Layout($plan) {
    Assert-Layout $plan $plan.Before
    $offline = $false
    try {
        Set-Disk -Number $plan.DiskNumber -IsOffline $true
        $offline = $true
        if ([FlashDisk]::Apply($plan.DiskNumber,$plan.Before,$plan.After,$plan.DiskSize)) {
            Write-Host '已核对备份 GPT 和全部分区，主表头已修正为指向 LBA 2。'
        }
    } finally { if ($offline) { Set-Disk -Number $plan.DiskNumber -IsOffline $false } }
    Update-Disk -Number $plan.DiskNumber
    Assert-Layout $plan $plan.After
    [FlashDisk]::VerifyGpt($plan.DiskNumber,$plan.After,$plan.DiskSize)
}
function Find-Partition($plan, $entry) {
    $parts = @(Get-Partition -DiskNumber $plan.DiskNumber | Where-Object { $_.Guid -and [Guid]$_.Guid -eq $entry.Id })
    if ($parts.Count -ne 1 -or $parts[0].Offset -ne $entry.Offset -or $parts[0].Size -ne $entry.Size -or
        $parts[0].PartitionNumber -ne $entry.Number) { throw "目标分区与 GPT 不一致：$($entry.Name)" }
    return $parts[0]
}
function Prepare-Targets($plan) {
    if ($plan.InstallMode -ne 'Repartition') { throw '安装方式无效' }
    Write-Layout $plan
    Find-Partition $plan ([FlashDisk]::Find($plan.After,'esp')) | Format-Volume -FileSystem FAT32 -NewFileSystemLabel esp -Force -Confirm:$false | Out-Host
    Assert-Layout $plan $plan.After
}
function Assert-Disk($expected) {
    $d = Get-Disk -Number $expected.Number
    if (!(Test-Disk $d) -or $d.Size -ne $expected.Size -or $d.SerialNumber -ne $expected.Serial -or $d.UniqueId -ne $expected.UniqueId -or
        $d.FriendlyName -ne $expected.FriendlyName) { throw '目标磁盘身份或状态不符' }
    $layout = [FlashDisk]::ReadLayout($d.Number)
    if ([FlashDisk]::GuidAt($layout,8).ToString() -ne $expected.GptId) { throw '目标 GPT 磁盘 GUID 已发生变化' }
    return $d
}
function Load-Plan($request) {
    $plan = [Management.Automation.PSSerializer]::Deserialize($request.PlanXml)
    if ($plan.InstallMode -ne $request.Settings.InstallMode) { throw '安装方式变化，请重新预览' }
    $found = @()
    foreach ($d in @(Get-Disk)) {
        if (!(Test-Disk $d $plan)) { continue }
        $layout = [FlashDisk]::ReadLayout($d.Number)
        if ([FlashDisk]::GuidAt($layout,8) -eq [FlashDisk]::GuidAt($plan.Before,8)) { $found += $d }
    }
    if ($found.Count -ne 1) { throw '无法按唯一身份找到原来的目标磁盘；请重新连接手机磁盘' }
    $plan.DiskNumber = $found[0].Number
    return $plan
}
function Assert-Sources($number, $q) {
    foreach ($source in @($q.PackageRoot,$q.RunDirectory,$q.Settings.DriverRoot,$q.Settings.FirmwareRoot,$q.Settings.WimPath)) {
        if (!$source) { continue }
        $drive = [IO.Path]::GetPathRoot($source)
        if ($drive -match '^([A-Za-z]):' -and (Get-Partition -DriveLetter $Matches[1]).DiskNumber -eq $number) { throw '安装源或备份不能位于目标磁盘上' }
    }
}
function Get-Targets($plan, [bool]$Assign, [bool]$RequireLetters = $true) {
    Assert-Layout $plan $plan.After
    $result = @{}
    foreach ($name in @('als','esp')) {
        $entry = [FlashDisk]::Find($plan.After,$name)
        $p = Find-Partition $plan $entry
        if ($Assign -and -not $p.DriveLetter) {
            $used = @([IO.DriveInfo]::GetDrives() | ForEach-Object { $_.Name.Substring(0,1).ToUpperInvariant() })
            $letters = @(90..68 | ForEach-Object { ([char]$_).ToString() } | Where-Object { $_ -notin $used })
            if ($letters.Count -eq 0) { throw '没有可用盘符，请释放盘符后重试' }
            Add-PartitionAccessPath -DiskNumber $plan.DiskNumber -PartitionNumber $p.PartitionNumber -AccessPath ($letters[0]+':\')
            $p = Find-Partition $plan $entry
        }
        $v = @($p | Get-Volume)
        if ($v.Count -ne 1 -or ($name -eq 'esp' -and $v[0].FileSystem -ne 'FAT32') -or ($RequireLetters -and -not $p.DriveLetter)) { throw "$name 卷状态或盘符无效；esp 必须为 FAT32" }
        $key = if ($name -eq 'esp') { 'Esp' } else { 'Windows' }
        $result[$key+'Root'] = "$($p.DriveLetter):\"
        $result[$key+'Guid'] = $entry.Id.ToString()
        if (-not $p.DriveLetter) { continue }
        $mounted = @(Get-Partition -DriveLetter $p.DriveLetter)
        if ($mounted.Count -ne 1 -or $mounted[0].DiskNumber -ne $plan.DiskNumber -or [Guid]$mounted[0].Guid -ne $entry.Id) { throw '盘符与目标分区身份不符' }
    }
    return [pscustomobject]$result
}
function Assert-Target($plan, $expected) {
    $actual = Get-Targets $plan $false
    foreach ($property in @('WindowsRoot','EspRoot','WindowsGuid','EspGuid')) {
        if ($actual.$property -ne $expected.$property) { throw '目标卷身份或盘符已变化，请重新读取目标卷' }
    }
    return $actual
}
function Check-Wim($settings, [long]$capacity = 0) {
    $text = Invoke-Tool 'dism.exe' @('/English','/Get-WimInfo',('/WimFile:'+$settings.WimPath),('/Index:'+$settings.ImageIndex))
    if ($text -notmatch '(?im)^Architecture\s*:\s*arm64\s*$') { throw '所选 WIM 索引不是 ARM64 系统' }
    $m = [regex]::Match($text, '(?im)^Size\s*:\s*([\d,]+)\s+bytes\s*$')
    if (-not $m.Success) { throw '无法读取镜像展开后的容量，不会猜测容量' }
    $size = [long]::Parse($m.Groups[1].Value.Replace(',',''))
    if ($size -le 0) { throw '镜像展开大小无效' }
    if ($capacity -and $capacity -lt [Math]::Max(20GB,[long][Math]::Ceiling($size*1.15))) { throw '目标卷容量不足，请为 Windows 预留至少 20 GiB 和镜像展开大小的 115%' }
    return $size
}
function Assert-Arm64([string]$windows) {
    $s = [IO.File]::OpenRead((Join-Path $windows 'System32\ntoskrnl.exe'))
    $r = [IO.BinaryReader]::new($s)
    try {
        if ($r.ReadUInt16() -ne 0x5a4d) { throw '目标 Windows 内核无效' }
        $s.Position = 0x3c; $offset = $r.ReadInt32()
        if ($offset -lt 0x40 -or $offset -gt $s.Length-6) { throw '目标 Windows PE 头无效' }
        $s.Position = $offset
        if ($r.ReadUInt32() -ne 0x4550 -or $r.ReadUInt16() -ne 0xaa64) { throw '目标 Windows 不是 ARM64' }
    } finally { $r.Dispose() }
}

function Install-Drivers([string]$directory, [string]$image) {
    $infs = @{}
    foreach ($inf in Get-ChildItem -LiteralPath $directory -Filter '*.inf' -Recurse -File) {
        if ($infs.ContainsKey($inf.BaseName)) { throw "驱动包重复：$($inf.Name)" }
        $infs[$inf.BaseName] = $inf
    }
    foreach ($required in 'qcom_gh','jiiov_fp') {
        if (!$infs[$required]) { throw "缺少驱动包：$required" }
    }
    if ($infs['qcom_npu'] -and !$infs['qcom_npu_mcdm']) { throw '缺少 NPU 计算驱动包' }
    [void](Invoke-Tool 'dism.exe' @('/English',('/Image:'+$image),'/Add-Driver',('/Driver:'+$directory),'/Recurse','/ForceUnsigned'))
    $listing = Invoke-Tool 'dism.exe' @('/English',('/Image:'+$image),'/Get-Drivers','/Format:List')
    $installed = @([regex]::Matches($listing,'(?im)^Original File Name\s*:\s*([^\r\n]+)\s*$') | ForEach-Object { [IO.Path]::GetFileName($_.Groups[1].Value.Trim()) })
    foreach ($inf in $infs.Values) { if ($inf.Name -notin $installed) { throw "驱动安装后未找到：$($inf.Name)" } }
    Set-FlashBinding $infs $image
    Write-Host "已核验 $($infs.Count) 个 INF 驱动包"
    if ($infs['qcom_gpu']) { Register-FlashDriver $infs['qcom_gpu'] $image 'Qualcomm Adreno 830' @('gen80000_zap.mbn') -Group Video -ErrorControl 0 }
    if ($infs['qcom_cpupwr']) { Register-FlashDriver $infs['qcom_cpupwr'] $image 'Qualcomm SM8750 CPU Power Management' -Start 0 -Group 'Boot Bus Extender' }
    foreach ($dsp in @(@('qcom_npu','CDSP','cdsp','Qualcomm Hexagon NPU'),@('sia9177','ADSP','adsp','Qualcomm Audio'))) {
        $package = $infs[$dsp[0]]
        if (!$package) { continue }
        $folder = $dsp[1]; $prefix = $dsp[2]
        $firmware = @("$folder\$prefix.mdt","$folder\${prefix}_dtb.mdt") + @(Get-ChildItem -LiteralPath (Join-Path $package.DirectoryName $folder) -File | ForEach-Object { $folder+'\'+$_.Name })
        Register-FlashDriver $package $image $dsp[3] $firmware
    }
}

try {
    if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw '需要管理员权限' }
    $q = Get-Content -LiteralPath $RequestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($q.Action -in 'ApplyImage','PrepareAls','ConfigureBoot','Drivers') {
        $plan = Load-Plan $q
        $target = Assert-Target $plan $q.Targets
    }
    $result = switch ($q.Action) {
        'Preflight' {
            $size = Check-Wim $q.Settings
            [pscustomobject]@{ImageBytes=$size}
        }
        'ListDisks' {
            $items = @()
            foreach ($d in @(Get-Disk)) {
                if (!(Test-Disk $d)) { continue }
                try {
                    $layout = [FlashDisk]::ReadLayout($d.Number)
                    [FlashDisk]::Validate($layout,$d.LogicalSectorSize,$d.Size)
                    $items += Disk-Info $d $layout
                } catch { Write-Host "跳过磁盘 $($d.Number)：$($_.Exception.Message)" }
            }
            [pscustomobject]@{Disks=@($items)}
        }
        'Preview' {
            $d = Assert-Disk $q.Disk
            $plan = New-Plan $d $q.Settings
            $remove = $plan.InstallMode -eq 'Remove'
            $windowsBytes = if ($remove) { 0 } else { [FlashDisk]::Find($plan.After,'als').Size }
            $espBytes = if ($remove) { 0 } else { [FlashDisk]::Find($plan.After,'esp').Size }
            $imageBytes = 0
            if ($plan.InstallMode -eq 'Existing') { [void](Get-Targets $plan $false -RequireLetters $false) }
            if (-not $remove -and -not [string]::IsNullOrWhiteSpace($q.Settings.WimPath)) {
                $imageBytes = Check-Wim $q.Settings $windowsBytes
            }
            [pscustomobject]@{Disk=(Disk-Info $d $plan.Before);UserdataBytes=([FlashDisk]::Find($plan.After,'userdata').Size);
                EspBytes=$espBytes;WindowsBytes=$windowsBytes;ImageBytes=$imageBytes;PlanXml=[Management.Automation.PSSerializer]::Serialize($plan,5);InstallMode=$plan.InstallMode}
        }
        'Remove' {
            if ($q.Settings.InstallMode -ne 'Remove') { throw '删除操作与当前选择不符' }
            $d = Assert-Disk $q.Disk
            $preview = Load-Plan $q
            if ($preview.InstallMode -ne 'Remove' -or $preview.DiskNumber -ne $d.Number) { throw '请重新预览删除方案' }
            Assert-Sources $d.Number $q
            $plan = New-Plan $d $q.Settings
            if ([FlashDisk]::Describe($preview.Before) -ne [FlashDisk]::Describe($plan.Before) -or
                [FlashDisk]::Describe($preview.After) -ne [FlashDisk]::Describe($plan.After)) { throw '分区方案已变化' }
            Write-Layout $plan
            Disk-Info (Assert-Disk $q.Disk) ([FlashDisk]::ReadLayout($d.Number))
        }
        'Partition' {
            $plan = Load-Plan $q
            Assert-Sources $plan.DiskNumber $q
            Prepare-Targets $plan
            Get-Targets $plan $true
        }
        'InstalledDisk' {
            $plan = Load-Plan $q
            [void](Assert-Target $plan $q.Targets)
            $disk = Get-Disk -Number $plan.DiskNumber
            if ($disk.BusType -eq 'iSCSI') {
                $current = Get-Rec
                if (!$current -or $current.Number -ne $plan.DiskNumber) { throw '安装目标与无线会话不符' }
                $current
            } else {
                [pscustomobject]@{Number=-1}
            }
        }
        'ReadTargets' {
            $plan = Load-Plan $q
            [FlashDisk]::VerifyGpt($plan.DiskNumber,$plan.After,$plan.DiskSize)
            Get-Targets $plan $true
        }
        { $_ -in 'ApplyImage','PrepareAls' } {
            $als = [FlashDisk]::Find($plan.After,'als')
            $imageBytes = Check-Wim $q.Settings $als.Size
            $volume = Get-Volume -DriveLetter $target.WindowsRoot[0]
            foreach ($source in @($q.Settings.WimPath,$q.Settings.FirmwareRoot,$q.Settings.DriverRoot,$q.RunDirectory,$q.PackageRoot)) {
                if ((Get-Volume -FilePath $source).Path -eq $volume.Path) { throw '安装源不能位于将要格式化的 als 分区' }
            }
            [void](Assert-Target $plan $target)
            if ($q.Action -eq 'ApplyImage') {
                Write-Host "正在格式化 als：$($target.WindowsRoot)"
                Find-Partition $plan $als | Format-Volume -FileSystem NTFS -NewFileSystemLabel als -Force -Confirm:$false | Out-Host
                [void](Assert-Target $plan $target)
                if ([IO.DriveInfo]::new($target.WindowsRoot).AvailableFreeSpace -lt $imageBytes) { throw '格式化后目标卷可用空间不足' }
                [void](Invoke-Tool 'dism.exe' @('/Apply-Image',('/ImageFile:'+$q.Settings.WimPath),('/Index:'+$q.Settings.ImageIndex),('/ApplyDir:'+$target.WindowsRoot)))
                [void](Assert-Target $plan $target)
                $windows = Join-Path $target.WindowsRoot 'Windows'
                Assert-Arm64 $windows
                if (-not (Test-Path -LiteralPath (Join-Path $windows 'System32\config\SOFTWARE') -PathType Leaf)) { throw '部署后缺少 SOFTWARE 注册表文件' }
            }
            $target
        }
        'ConfigureBoot' {
            $windows = Join-Path $target.WindowsRoot 'Windows'
            Assert-Arm64 $windows
            Use-Hive $target.WindowsRoot SOFTWARE { param($hive)
                $key = "HKLM\$hive\Policies\Microsoft\Windows NT\SystemRestore"
                [void](Invoke-Tool 'reg.exe' @('add',$key,'/v','DisableSR','/t','REG_DWORD','/d','1','/f'))
                $check = Invoke-Tool 'reg.exe' @('query',$key,'/v','DisableSR')
                if ($check -notmatch '(?im)\bDisableSR\s+REG_DWORD\s+0x1\s*$') { throw 'DisableSR 写入后验证失败' }
            }
            [void](Assert-Target $plan $target)
            [void](Invoke-Tool 'bcdboot.exe' @($windows,'/s',$target.EspRoot.TrimEnd('\'),'/f','UEFI'))
            $bcd = Join-Path $target.EspRoot 'EFI\Microsoft\Boot\BCD'
            if (-not (Test-Path -LiteralPath $bcd -PathType Leaf) -or -not (Test-Path -LiteralPath (Join-Path $target.EspRoot 'EFI\Microsoft\Boot\bootmgfw.efi') -PathType Leaf)) { throw 'EFI 启动文件缺失' }
            $enum = Invoke-Tool 'bcdedit.exe' @('/store',$bcd,'/enum','osloader','/v')
            $loader = Get-FlashLoaderGuid $enum $target.WindowsRoot
            foreach ($setting in $FlashBcdSettings) {
                [void](Assert-Target $plan $target)
                [void](Invoke-Tool 'bcdedit.exe' @('/store',$bcd,'/set',$loader,$setting[0],$setting[1]))
            }
            $verified = Invoke-Tool 'bcdedit.exe' @('/store',$bcd,'/enum',$loader,'/v')
            Assert-FlashBcd $verified $loader $target.WindowsRoot
            [void](Assert-Target $plan $target)
            $target
        }
        'Drivers' {
            Assert-Arm64 (Join-Path $target.WindowsRoot 'Windows')
            Install-FlashCertificate $target.WindowsRoot $q.Settings.FirmwareRoot
            [void](Assert-Target $plan $target)
            Install-Drivers $q.Settings.DriverRoot $target.WindowsRoot
            [void](Assert-Target $plan $target)
            Install-FlashCalibration $q.Settings.FirmwareRoot $q.CalibrationId $target.WindowsRoot
            [void](Assert-Target $plan $target)
            $target
        }
        default { throw '未知操作，已停止' }
    }
    [IO.File]::WriteAllText($ResultPath, (ConvertTo-Json -InputObject $result -Depth 10), [Text.UTF8Encoding]::new($false))
    exit 0
} catch {
    Write-Host ('失败：' + $_.Exception.Message)
    exit 1
}
