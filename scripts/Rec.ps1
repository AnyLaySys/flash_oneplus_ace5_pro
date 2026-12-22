param([ValidateSet('Status','Connect','Disconnect','Online')][string]$Action)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
Set-StrictMode -Version 2
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
. (Join-Path $PSScriptRoot 'RecIdentity.ps1')
try {
    $service = Get-Service MSiSCSI
    if ($service.Status -ne 'Running') {
        if ($Action -eq 'Status') { [Console]::WriteLine('{}'); exit 0 }
        Start-Service MSiSCSI
    }
    $current = Get-Rec
    if ($Action -eq 'Connect') {
        $address = [Console]::ReadLine()
        $secret = [Console]::ReadLine()
        if ($current) { throw '已有易刷会话，请刷新后核对。' }
        if ($address -notmatch '^([0-9]{1,3}\.){3}[0-9]{1,3}$' -or ([ipaddress]$address).ToString() -ne $address) { throw '请输入有效的手机 IPv4 地址。' }
        if ($secret -cnotmatch '^[A-HJ-NP-Z2-9]{16}$') { throw '请输入手机当前显示的 16 位连接密码。' }
        try { $id = [RecSession]::Login($address, $secret) }
        finally { $secret = $null }
        for ($i = 0; $i -lt 30; $i++) {
            Start-Sleep -Milliseconds 500
            try { $current = Get-Rec } catch { if ($i -eq 29) { throw }; continue }
            if ($current -and $current.Id -eq $id -and $current.Address -eq $address) { break }
        }
        if (!$current -or $current.Id -ne $id -or $current.Address -ne $address) {
            throw '已登录但未识别到唯一的 LUN 0，请刷新或在 iscsicpl 中检查会话。'
        }
    }
    if ($Action -in 'Online','Disconnect') {
        $id = [Console]::ReadLine()
        $number = [Console]::ReadLine()
        if (!$current -or $current.Id -ne $id -or [string]$current.Number -ne $number) { throw '会话已变化，请重新核对手机磁盘。' }
        $offline = $Action -eq 'Disconnect'
        if ($current.Offline -ne $offline) {
            Set-Disk -Number $current.Number -IsOffline $offline
        }
        $current = Get-Rec
        if (!$current -or $current.Id -ne $id -or [string]$current.Number -ne $number -or $current.Offline -ne $offline) { throw '磁盘状态未通过复核，已停止。' }
        if ($offline) {
            $started = Get-Date
            $watch = [Diagnostics.Stopwatch]::StartNew()
            $previous = ''
            while (![RecSession]::TryLogout($id)) {
                $owner = '任务管理器或其他磁盘工具'
                try {
                    $device = (Get-CimInstance Win32_DiskDrive -Filter "Index=$number").PNPDeviceID
                    $events = Get-WinEvent -FilterHashtable @{LogName='System';ProviderName='Microsoft-Windows-Kernel-PnP';Id=225;StartTime=$started} -MaxEvents 20 -ErrorAction SilentlyContinue
                    foreach ($event in $events) {
                        $fields = $event.Properties
                        if ($fields.Count -ge 5 -and $device -and $fields[4].Value -eq $device) {
                            $owner = "$([IO.Path]::GetFileName($fields[2].Value)) (PID $($fields[0].Value))"
                            break
                        }
                    }
                } catch {}
                $notice = "磁盘 $number 已脱机，请关闭 $owner，易刷将自动重试断开。"
                if ($notice -ne $previous) {
                    [Console]::Error.WriteLine($notice)
                    $previous = $notice
                }
                if ($watch.Elapsed.TotalSeconds -ge 120) { throw "磁盘 $number 仍被占用，请关闭 $owner 后在无线管理中重试断开。" }
                Start-Sleep -Seconds 2
                $current = Get-Rec
                if (!$current -or $current.Id -ne $id -or [string]$current.Number -ne $number -or !$current.Offline) { throw '会话或磁盘状态已变化，停止重试。' }
            }
            $current = $null
        }
    }
    if ($current) { [Console]::WriteLine(($current | ConvertTo-Json -Compress)) }
    else { [Console]::WriteLine('{}') }
} catch {
    $reason = $_.Exception.GetBaseException().Message
    $message = switch -Regex ($reason) {
        '^iSCSI login 0xEFFF0029$' { '未发现易刷 REC 目标，请核对手机 IP 并确认磁盘导出已开启。'; break }
        '^iSCSI login 0xEFFF0009$' { 'CHAP 认证失败，请使用手机当前显示的 16 位密码。'; break }
        '^iSCSI registration ' { 'Windows 无法登记临时 iSCSI 目标，请检查管理员权限和发起程序服务。'; break }
        '^iSCSI login 0xEFFF0012$' { 'iSCSI 登录返回目标端错误，请检查 EFR 的导出状态和已有会话。'; break }
        '^iSCSI login 0xEFFF0003$' { '无法连接手机，请检查网络和磁盘导出状态。'; break }
        '^iSCSI login ' { 'iSCSI 登录失败。'; break }
        '^iSCSI enumeration ' { '无法枚举易刷磁盘。'; break }
    }
    if ($message) { $reason = "$message ($reason)" }
    [Console]::WriteLine($reason)
    exit 1
}
