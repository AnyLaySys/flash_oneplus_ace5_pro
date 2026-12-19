@echo off
setlocal
if not "%~1"=="" exit /b 1
set "RA_SCRIPT=%~f0"
powershell.exe -NoProfile -ExecutionPolicy Bypass -Command "$s=[IO.File]::ReadAllText($env:RA_SCRIPT,[Text.Encoding]::UTF8); & ([scriptblock]::Create(($s -split '(?m)^# POWERSHELL\r?$',2)[1])) -ScriptPath $env:RA_SCRIPT"
exit /b %errorlevel%
# POWERSHELL
param([string]$ScriptPath)
$ErrorActionPreference='Stop'
$admin=([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if(-not $admin){
 $child=Start-Process -Wait -PassThru -FilePath $env:ComSpec -Verb RunAs -ArgumentList ('/d /c ""{0}""' -f $ScriptPath)
 exit $child.ExitCode
}
$disk=$image=$null;$writing=$false;$exitCode=0
function Read-At($stream,[long]$offset,[int]$length){
 $b=New-Object byte[] $length;[void]$stream.Seek($offset,0);$n=0
 while($n -lt $length){$r=$stream.Read($b,$n,$length-$n);if(!$r){throw '读取长度不足，已停止'};$n+=$r}
 return ,$b
}
function Hash-Range($stream,[long]$offset,[long]$length,$copy=$null){
 $sha=[Security.Cryptography.SHA256]::Create();$buf=New-Object byte[] 1MB;[void]$stream.Seek($offset,0)
 try{
  while($length -gt 0){$n=$stream.Read($buf,0,[int][Math]::Min($buf.Length,$length));if(!$n){throw '读取长度不足，已停止'}
   if($copy){$copy.Write($buf,0,$n)};[void]$sha.TransformBlock($buf,0,$n,$buf,0);$length-=$n}
  [void]$sha.TransformFinalBlock($buf,0,0);return ([BitConverter]::ToString($sha.Hash).Replace('-',''))
 }finally{$sha.Dispose()}
}
try{
 Add-Type -TypeDefinition @'
public static class ReturnAndroidCrc {
 public static uint Sum(byte[] b,int n){uint c=0xffffffff;
  for(int i=0;i<n;i++){c^=b[i];for(int j=0;j<8;j++)c=(c>>1)^((c&1)!=0?0xedb88320u:0u);}return ~c;}
}
'@
 function Read-Gpt($stream,[long]$lba,[int]$sector,[long]$bytes){
  $h=Read-At $stream ($lba*$sector) $sector
  if([Text.Encoding]::ASCII.GetString($h,0,8) -ne 'EFI PART'){throw 'GPT 签名错误'}
  $size=[BitConverter]::ToUInt32($h,12);$crc=[BitConverter]::ToUInt32($h,16)
  if($size -lt 92 -or $size -gt $sector -or [BitConverter]::ToUInt64($h,24) -ne $lba){throw 'GPT 头错误'}
  [Array]::Clear($h,16,4);if([ReturnAndroidCrc]::Sum($h,$size) -ne $crc){throw 'GPT 头校验失败'}
  $n=[BitConverter]::ToUInt32($h,80);$e=[BitConverter]::ToUInt32($h,84);$at=[BitConverter]::ToUInt64($h,72)
  $length=[long]$n*$e
  if($n -lt 1 -or $n -gt 4096 -or $e -lt 128 -or $e -gt 4096 -or $at -ge ($bytes/$sector) -or ($at*$sector+$length) -gt $bytes){throw 'GPT 分区表范围错误'}
  $b=Read-At $stream ([long]$at*$sector) ([int]([Math]::Ceiling($length/[double]$sector)*$sector))
  $entryCrc=[BitConverter]::ToUInt32($h,88)
  if([ReturnAndroidCrc]::Sum($b,$length) -ne $entryCrc){throw 'GPT 分区表校验失败'}
  $first=[BitConverter]::ToUInt64($h,40);$last=[BitConverter]::ToUInt64($h,48)
  if($first -lt 2 -or $last -lt $first -or $last -ge ($bytes/$sector-1)){throw 'GPT 可用范围错误'}
  $boots=@()
  for($i=0;$i -lt $n;$i++){
   $o=[int]($i*$e);$name=[Text.Encoding]::Unicode.GetString($b,$o+56,72).TrimEnd([char]0)
   if($name -notmatch '^boot_([ab])$'){continue}
   $attr=[BitConverter]::ToUInt64($b,$o+48);$start=[BitConverter]::ToUInt64($b,$o+32);$end=[BitConverter]::ToUInt64($b,$o+40)
   if($start -lt $first -or $end -lt $start -or $end -gt $last){throw 'boot 分区范围错误'}
   $id=[Guid]::new([byte[]]$b[($o+16)..($o+31)])
   $boots += [pscustomobject]@{Name=$name;Guid=$id;Offset=([long]$start*$sector);Size=([long]($end-$start+1)*$sector);Active=[bool]($attr -band [uint64]0x0004000000000000)}
  }
  return [pscustomobject]@{Boots=$boots;First=$first;Last=$last;Count=$n;Stride=$e;EntriesCrc=$entryCrc;OtherLba=[BitConverter]::ToUInt64($h,32);DiskGuid=[Guid]::new([byte[]]$h[56..71])}
 }
 function Assert-Gpt($stream){
  $lastLba=[long]($d.Size/$sector)-1
  $main=Read-Gpt $stream 1 $sector $d.Size
  $backup=Read-Gpt $stream $lastLba $sector $d.Size
  if($main.OtherLba -ne $lastLba -or $backup.OtherLba -ne 1){throw 'GPT 主备位置错误'}
  foreach($key in 'DiskGuid','EntriesCrc','First','Last','Count','Stride'){
   if($main.$key -ne $primary.$key -or $backup.$key -ne $primary.$key){throw '分区信息或主备 GPT 不一致'}
  }
 }
 $expected='@IMAGE_SHA256@'
 $bootId=[Guid]'@BOOT_GUID@'
 $windowsId=[Guid]'@WINDOWS_PARTITION_GUID@'
 $diskId=[Guid]'@SYSTEM_DISK_GUID@'
 if($expected -notmatch '^[A-F0-9]{64}$'){throw '缺少安装生成的 Android 回刷记录'}
 $windowsRoot=[IO.Path]::GetPathRoot($env:SystemRoot)
 $windows=@(Get-Partition -DriveLetter $windowsRoot[0])
 if($windows.Count -ne 1 -or [Guid]$windows[0].Guid -ne $windowsId){throw '当前 Windows 分区与安装记录不符'}
 $osDisk=Get-Disk -Number $windows[0].DiskNumber
 if("$($osDisk.BusType)" -ne 'UFS' -or [Guid]$osDisk.Guid -ne $diskId -or
     [string]::IsNullOrWhiteSpace($osDisk.SerialNumber)){throw '当前系统盘与安装记录不符'}

 $targets=@(
  foreach($d in (Get-Disk | Where-Object {"$($_.BusType)" -eq 'UFS' -and ([string]$_.SerialNumber).Trim() -eq $osDisk.SerialNumber.Trim()})){
   if($d.IsOffline){throw '存在离线 UFS 磁盘，无法完整识别槽位'}
   if($d.PartitionStyle -ne 'GPT'){continue}
   $probe=[IO.FileStream]::new(('\\.\PhysicalDrive'+$d.Number),[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::ReadWrite)
   try{
    $g=Read-Gpt $probe 1 $d.LogicalSectorSize $d.Size
    foreach($b in @($g.Boots | Where-Object Active)){[pscustomobject]@{Disk=$d;Boot=$b;Gpt=$g}}
   }finally{$probe.Dispose()}
  }
 )
 if($targets.Count -ne 1){throw '无法识别唯一活动 boot 槽位'}
 $d=$targets[0].Disk;$a=$targets[0].Boot;$primary=$targets[0].Gpt
 if($a.Name -ne '@BOOT_NAME@' -or $a.Guid -ne $bootId){throw '当前活动 boot 分区与安装记录不符'}
 if($d.IsBoot -or $d.IsSystem -or $d.IsReadOnly){throw '目标磁盘状态不符'}
 $sector=[int]$d.LogicalSectorSize;$device='\\.\PhysicalDrive'+$d.Number
 $parts=@(Get-Partition -DiskNumber $d.Number | Where-Object {$_.Guid -and [Guid]$_.Guid -eq $a.Guid})
 if($parts.Count -ne 1){throw 'GPT 与 Windows 分区信息无法唯一对应'};$p=$parts[0]
 $disk=[IO.FileStream]::new($device,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::ReadWrite)
 if($a.Offset -ne $p.Offset -or $a.Size -ne $p.Size -or $p.DriveLetter -or $a.Offset%$sector){throw '分区信息不一致'}
 Assert-Gpt $disk
 $path=Join-Path $windowsRoot 'boot.img';$image=[IO.File]::Open($path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
 if($image.Length -ne $a.Size -or $image.Length%$sector){throw '镜像长度与目标分区不匹配'}
 $head=Read-At $image 0 $sector
 if([Text.Encoding]::ASCII.GetString($head,0,8) -ne 'ANDROID!' -or [BitConverter]::ToUInt32($head,40) -ne 4 -or (Hash-Range $image 0 $image.Length) -ne $expected){throw '镜像头或 SHA-256 不匹配，禁止写入'}
 $old=Hash-Range $disk $a.Offset $a.Size
 if($old -ne $expected){
  $head=Read-At $disk $a.Offset $sector
  if([Text.Encoding]::ASCII.GetString($head,0,8) -ne 'ANDROID!'){throw '当前 boot 镜像头异常，禁止覆盖'}
  $disk.Dispose();$disk=[IO.FileStream]::new($device,[IO.FileMode]::Open,[IO.FileAccess]::ReadWrite,[IO.FileShare]::ReadWrite,4096,[IO.FileOptions]::WriteThrough)
  Assert-Gpt $disk
  if((Hash-Range $disk $a.Offset $a.Size) -ne $old){throw '写前复查发现变化，已停止'}
  $writing=$true;[void]$disk.Seek($a.Offset,0)
  if((Hash-Range $image 0 $image.Length $disk) -ne $expected){throw '写入来源校验失败'}
  $disk.Flush($true);$disk.Dispose();$disk=[IO.FileStream]::new($device,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::ReadWrite)
  if((Hash-Range $disk $a.Offset $a.Size) -ne $expected){throw '写后读回校验失败'}
  Assert-Gpt $disk
  $writing=$false
 }
}catch{
 $exitCode=1;Write-Host ('失败：'+$_.Exception.Message.TrimEnd([char[]]'。.!！?？…')) -ForegroundColor Red
 if($writing){Write-Host '刷写未完成，请勿重启' -ForegroundColor Red}
}finally{
 foreach($f in @($image,$disk)){if($f){$f.Dispose()}}
}
if($exitCode){exit $exitCode}
& "$env:SystemRoot\System32\shutdown.exe" /r /t 0
exit $LASTEXITCODE
