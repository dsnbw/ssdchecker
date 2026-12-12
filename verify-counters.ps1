# Empirical check of host-traffic counters (read-only): reads a known number of bytes directly from
# \\.\PhysicalDriveN with Windows caching disabled, then compares the SMART counter increase with the bytes read.
# Requires administrator rights and an installed smartctl (or pass -Smartctl). Nothing is written to the disk.
param([uint32[]]$Disk = @(), [int]$MiB = 2048, [string]$Smartctl = "$env:ProgramFiles\smartmontools\bin\smartctl.exe")
$ErrorActionPreference = 'Stop'
if (!$Disk) { $Disk = Get-CimInstance Win32_DiskDrive | Sort-Object Index | ForEach-Object { [uint32]$_.Index } }

function Get-Counters([uint32]$n) {
    $j = & $Smartctl --json=v -x "/dev/pd$n" | ConvertFrom-Json
    $c = [ordered]@{ Model = $j.model_name; Sector = [int64]$j.logical_block_size }
    if ($j.nvme_smart_health_information_log) {
        $c.Kind = 'NVMe'; $c.Read = [decimal]$j.nvme_smart_health_information_log.data_units_read_s; $c.Unit = 512000
    } else {
        $c.Kind = 'ATA'
        $row = $j.ata_device_statistics.pages | Where-Object number -eq 1 | ForEach-Object table | Where-Object { $_.offset -eq 40 -and $_.flags.valid } | Select-Object -First 1
        if ($row) { $c.Read = [decimal]$row.value; $c.Unit = $c.Sector }
        $a = $j.ata_smart_attributes.table | Where-Object id -eq 242 | Select-Object -First 1
        if ($a) { $c.Attr242 = [decimal]$a.raw.value; $c.Attr242Name = $a.name }
    }
    [pscustomobject]$c
}

$sig = @'
using System; using System.IO; using Microsoft.Win32.SafeHandles; using System.Runtime.InteropServices;
public static class RawRead {
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sec, uint disposition, uint flags, IntPtr template);
    public static long Read(int disk, long offset, int mib) {
        // GENERIC_READ, share read|write, OPEN_EXISTING, FILE_FLAG_NO_BUFFERING
        using (var h = CreateFile(@"\\.\PhysicalDrive" + disk, 0x80000000, 3, IntPtr.Zero, 3, 0x20000000, IntPtr.Zero)) {
            if (h.IsInvalid) throw new IOException("open failed " + Marshal.GetLastWin32Error());
            using (var fs = new FileStream(h, FileAccess.Read, 1, false)) {
                var buffer = new byte[1 << 20]; long total = 0; fs.Position = offset;
                for (int i = 0; i < mib; i++) { int got = fs.Read(buffer, 0, buffer.Length); if (got <= 0) break; total += got; }
                return total;
            }
        }
    }
}
'@
Add-Type -TypeDefinition $sig
foreach ($n in $Disk) {
    $before = Get-Counters $n
    if ($null -eq $before.Read) { "Disk ${n}: $($before.Model) - no standard read counter"; continue }
    $offset = [int64](Get-Random -Minimum 1 -Maximum 64) * 1GB
    $bytes = [RawRead]::Read([int]$n, $offset, $MiB)
    Start-Sleep -Milliseconds 500
    $after = Get-Counters $n
    $delta = $after.Read - $before.Read
    $counted = $delta * $after.Unit
    $expectedUnits = $bytes / $after.Unit
    $line = "Disk {0}: {1} [{2}] read {3:N0} B; standard counter +{4:N0} units x {5} B = {6:N0} B ({7:P2} of bytes read; expected +{8:N1} units)" -f $n, $before.Model, $before.Kind, $bytes, $delta, $after.Unit, $counted, ($counted / $bytes), $expectedUnits
    if ($null -ne $before.Attr242) {
        $d242 = $after.Attr242 - $before.Attr242
        $line += "; vendor attr 242 '{0}' +{1:N0} -> 1 unit = {2:N0} B" -f $before.Attr242Name, $d242, $(if ($d242) { $bytes / $d242 } else { 0 })
    }
    $line
}

