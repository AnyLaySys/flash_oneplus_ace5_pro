$FlashBcdSettings = @(@('recoveryenabled','No'),@('testsigning','Yes'),@('bootstatuspolicy','IgnoreAllFailures'))
function Get-FlashLoaderGuid([string]$Listing, [string]$WindowsRoot) {
    $loaders = @()
    foreach ($block in @($Listing -split '(?:\r?\n\s*){2,}')) {
        $guid = [regex]::Match($block, '\{[0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}\}')
        $path = [regex]::Match($block, '(?im)^\S+\s+\\Windows\\system32\\winload\.efi\s*$')
        $volume = [regex]::Match($block, '(?im)^\S+\s+partition='+[regex]::Escape($WindowsRoot.TrimEnd('\'))+'\s*$')
        if ($guid.Success -and $path.Success -and $volume.Success) { $loaders += $guid.Value }
    }
    if ($loaders.Count -ne 1) { throw '无法唯一定位新安装 Windows 的 BCD 启动项，不会修改其他启动项' }
    return $loaders[0]
}

function Assert-FlashBcd([string]$Listing, [string]$Loader, [string]$WindowsRoot) {
    if ((Get-FlashLoaderGuid $Listing $WindowsRoot) -ne $Loader) { throw 'BCD 验证启动项不符' }
    foreach ($check in $FlashBcdSettings) {
        $values = [regex]::Matches($Listing, '(?im)^[ \t]*'+$check[0]+'[ \t]+(\S+)[ \t]*\r?$')
        if ($values.Count -ne 1 -or $values[0].Groups[1].Value -ne $check[1]) { throw "BCD 配置验证失败：$($check[0]) 应为 $($check[1])" }
    }
}
