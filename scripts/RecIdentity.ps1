function Get-Rec {
    if (-not ('RecSession' -as [type])) { Add-Type -Path (Join-Path $PSScriptRoot 'RecSession.cs') }
    $sessions = @(Get-IscsiSession | Where-Object { $_.TargetNodeAddress -eq [RecSession]::Target })
    if (!$sessions.Count) { return }
    if ($sessions.Count -ne 1) { throw '检测到多个易刷会话，请先在 iSCSI 发起程序中核对。' }
    $s = $sessions[0]
    $connections = @(Get-IscsiConnection -IscsiSession $s)
    if ($connections.Count -ne 1 -or $connections[0].TargetPortNumber -ne 3260) { throw '易刷会话的连接状态异常，请检查网络。' }
    $number = [RecSession]::DiskNumber($s.SessionIdentifier)
    if ($number -lt 0) { return }
    $disk = Get-Disk -Number $number
    if ($disk.BusType -ne 'iSCSI' -or $disk.IsSystem -or $disk.IsBoot -or
        ([string]$disk.SerialNumber).Trim() -ne 'ACE5PRO000000001' -or $disk.LogicalSectorSize -ne 4096) {
        throw '目标与易刷 REC 的 UFS LUN 0 不符，已停止。'
    }
    [pscustomobject]@{
        Id=[string]$s.SessionIdentifier; Address=[string]$connections[0].TargetAddress
        Number=[int]$number; ReadOnly=[bool]$disk.IsReadOnly; Offline=[bool]$disk.IsOffline
    }
}
