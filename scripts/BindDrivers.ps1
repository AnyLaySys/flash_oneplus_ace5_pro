$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
public static class FlashPnP {
    [StructLayout(LayoutKind.Sequential)]
    struct Device { public int Size; public Guid Class; public uint DevInst; public IntPtr Reserved; }
    [DllImport("setupapi.dll", SetLastError=true)]
    static extern IntPtr SetupDiCreateDeviceInfoList(ref Guid type, IntPtr parent);
    [DllImport("setupapi.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern bool SetupDiCreateDeviceInfo(IntPtr set, string name, ref Guid type, string description, IntPtr parent, uint flags, ref Device data);
    [DllImport("setupapi.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern bool SetupDiSetDeviceRegistryProperty(IntPtr set, ref Device data, uint key, byte[] value, int size);
    [DllImport("setupapi.dll", SetLastError=true)]
    static extern bool SetupDiCallClassInstaller(uint function, IntPtr set, ref Device data);
    [DllImport("setupapi.dll")]
    static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("newdev.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern bool UpdateDriverForPlugAndPlayDevices(IntPtr parent, string id, string inf, uint flags, out bool reboot);
    public static void CreateGunyah() {
        Guid type = new Guid("4d36e97d-e325-11ce-bfc1-08002be10318");
        IntPtr set = SetupDiCreateDeviceInfoList(ref type, IntPtr.Zero);
        if (set == new IntPtr(-1)) throw new Win32Exception();
        try {
            Device data = new Device { Size = Marshal.SizeOf(typeof(Device)) };
            byte[] ids = Encoding.Unicode.GetBytes("ROOT\\QCOM_GUNYAH\0\0");
            if (!SetupDiCreateDeviceInfo(set, @"ROOT\QCOM_GUNYAH\0000", ref type, null, IntPtr.Zero, 0, ref data) ||
                !SetupDiSetDeviceRegistryProperty(set, ref data, 1, ids, ids.Length) ||
                !SetupDiCallClassInstaller(0x19, set, ref data)) throw new Win32Exception();
        } finally { SetupDiDestroyDeviceInfoList(set); }
    }
    public static bool Bind(string id, string inf) {
        bool reboot;
        if (!UpdateDriverForPlugAndPlayDevices(IntPtr.Zero, id, inf, 4, out reboot)) throw new Win32Exception();
        return reboot;
    }
}
'@
function Find-Device($id) {
    $devices = @(Get-CimInstance Win32_PnPEntity | Where-Object { $_.Present -and $_.HardwareID -contains $id })
    if ($devices.Count -gt 1) { throw "$id device count: $($devices.Count)" }
    return $devices[0]
}
function Bind-Device($id, $service, $package, $name) {
    $dir = Join-Path $env:SystemRoot "System32\DriverStore\FileRepository\$package"
    $inf = Join-Path $dir "$name.inf"
    $version = [regex]::Match([IO.File]::ReadAllText($inf),'(?im)^DriverVer\s*=.*?,\s*([\d.]+)').Groups[1].Value
    if (!$version) { throw "Missing DriverVer: $inf" }
    $attempted = $false
    for ($i=0; $i -lt 15; $i++) {
        $dev = Find-Device $id
        if (!$dev -and !$i -and $id -eq 'ROOT\QCOM_GUNYAH') { [FlashPnP]::CreateGunyah() }
        if ($dev -and $dev.Service -eq $service -and $dev.ConfigManagerErrorCode -eq 0) {
            $path = "HKLM:\SYSTEM\CurrentControlSet\Enum\$($dev.PNPDeviceID)"
            $key = (Get-ItemProperty -LiteralPath $path).Driver
            if ($key -and (Get-ItemProperty -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Control\Class\$key").DriverVersion -eq $version) {
                if ($service -eq 'jiiov_fp') {
                    foreach ($dll in 'JfpPanel.dll','JfpEngine.dll') {
                        $target = Join-Path $env:SystemRoot "System32\WinBioPlugIns\$dll"
                        if ((Get-FileHash -LiteralPath $target).Hash -ne (Get-FileHash -LiteralPath (Join-Path $dir $dll)).Hash) { throw "Plugin mismatch: $dll" }
                    }
                    if ((Get-ItemProperty -LiteralPath "$path\Device Parameters\WinBio\Configurations\0").SystemSensor -ne 1) { throw 'Missing WinBio configuration' }
                }
                return "$id $service $version OK"
            }
        }
        if ($dev -and $i -ge 2 -and !$attempted) {
            $attempted = $true
            if ([FlashPnP]::Bind($id,$inf)) { throw "$id requires restart" }
        }
        Start-Sleep -Seconds 1
    }
    throw "$id failed: $($dev.ConfigManagerErrorCode)"
}
$results = foreach ($entry in @(@('ROOT\QCOM_GUNYAH','qcom_gunyah','@GH@','qcom_gh'),@('ACPI\HMRF0301','jiiov_fp','@FP@','jiiov_fp'))) {
    try { Bind-Device @entry } catch { "$($entry[0]) ERROR: $($_.Exception.Message)" }
}
$results | Set-Content -LiteralPath "$env:SystemRoot\Logs\FlashDrivers.log" -Encoding UTF8
if ($results -match ' ERROR:') { throw ($results -join [Environment]::NewLine) }
