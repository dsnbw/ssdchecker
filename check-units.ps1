# Unit tests for conversions, traffic bounds, health assessment and inventory reconciliation (no hardware needed).
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Xml.Linq, System.Numerics, PresentationFramework
$asm = [Reflection.Assembly]::LoadFile((Resolve-Path "$PSScriptRoot\ssdcheck.exe").Path)
$type = $asm.GetType('SsdCheck')
$flags = [Reflection.BindingFlags]'Static,NonPublic,Public'
function Call($name, [object[]]$arguments) { $type.GetMethods($flags) | Where-Object { $_.Name -eq $name -and $_.GetParameters().Count -eq $arguments.Count } | Select-Object -First 1 | ForEach-Object { $_.Invoke($null, $arguments) } }
function Expect($actual, $expected, $what) { if ("$actual" -ne "$expected") { throw "$what : expected '$expected', got '$actual'" } }
$failures = 0

# decimal SI, two decimals, half up, integer arithmetic (also beyond 64 bits)
foreach ($case in @(@('1000000000000',12,'1.00 TB'), @('1000000001',9,'1.00 GB'), @('994999',6,'0.99 MB'), @('995000',6,'1.00 MB'), @('5000',6,'0.01 MB'), @('0',6,'0.00 MB'), @('18446744073709551617',12,'18446744.07 TB'))) {
    Expect (Call 'Metric' @([Numerics.BigInteger]::Parse($case[0]), [int]$case[1])) $case[2] "Metric $($case[0])"
}
# Vietnamese presentation and binary units
Expect (Call 'ViMetric' @([Numerics.BigInteger]::Parse('11576831488512'), 9)) '11.576,83 GB' 'ViMetric GB'
Expect (Call 'ViMetric' @([Numerics.BigInteger]::Parse('11576831488512'), -30)) '10.781,76 GiB' 'ViMetric GiB'
Expect (Call 'ViMetric' @([Numerics.BigInteger]::Parse('1099511627776'), -40)) '1,00 TiB' 'ViMetric TiB'
Expect (Call 'Vi' @([Numerics.BigInteger]::Parse('1234567'))) '1.234.567' 'Vi grouping'
Expect (Call 'Ascii' @('Ổ đĩa · tốt → x')) 'O dia / tot -> x' 'Ascii'
Expect (Call 'Duration' @([Nullable[Numerics.BigInteger]][Numerics.BigInteger]49)) '49 h (2 d 1 h)' 'Duration'

# traffic: NVMe units are 512000 B rounded up -> bounds; ATA zero stays zero; NVMe zero treated as not reported
$one = [Nullable[Numerics.BigInteger]][Numerics.BigInteger]1
$s512 = [Nullable[Numerics.BigInteger]][Numerics.BigInteger]512
$bounds = Call 'Traffic' @($one, $s512, $true)
if ($bounds.Low -ne 512 -or $bounds.High -ne 512000 -or $bounds.Format(12) -ne '0.00 TB') { throw 'NVMe bounds lost' }
$zero = [Nullable[Numerics.BigInteger]][Numerics.BigInteger]0
if ($null -ne (Call 'Traffic' @($zero, $s512, $true))) { throw 'Unreported NVMe traffic presented as zero' }
Expect (Call 'Traffic' @($zero, [Nullable[Numerics.BigInteger]][Numerics.BigInteger]4096, $false)).Raw '0 B' 'ATA zero'
$vendor = Call 'VendorAmount' @([Nullable[Numerics.BigInteger]][Numerics.BigInteger]13506, [Numerics.BigInteger]33554432, '241', [datetime]'2026-12-11')
if ($vendor.Low -ne 453186158592 -or $vendor.High -ne (453186158592 + 33554431)) { throw "Vendor 32 MiB range wrong: $($vendor.Low) $($vendor.High)" }

# health assessment levels: 0 good, 1 insufficient, 2 check, 3 critical
$pass = '<smart_status><passed>true</passed></smart_status>'
function Health($xml, $status, $wear, $attrOnly = $false) {
    $report = [System.Xml.Linq.XElement]::Parse("<root>$xml</root>")
    $used = if ($null -ne $wear) { [Nullable[Numerics.BigInteger]][Numerics.BigInteger]$wear } else { $null }
    Call 'Assess' @($report, [int]$status, $used, [bool]$attrOnly)
}
function Level($xml, $status, $wear, $expected, $minReasons = 0, $attrOnly = $false) {
    $r = Health $xml $status $wear $attrOnly
    if ($r.Level -ne $expected -or $r.Reasons.Count -lt $minReasons) { throw "Health mismatch [$xml|$status|$wear]: level $($r.Level) ($($r.English))" }
    $r
}
Level $pass 0 62 0 | Out-Null
Level '' 0 $null 1 | Out-Null                                     # no overall status -> insufficient
$partial = Level $pass 4 2 0                                     # partial logs: note, not a downgrade
if ($partial.Notes.Count -ne 1) { throw 'Partial note missing' }
$attr = Level $pass 0 2 0 0 $true
if ($attr.Notes.Count -ne 1) { throw 'Attribute-check note missing' }
Level $pass 0 89 0 | Out-Null
Level $pass 0 90 2 | Out-Null
Level $pass 0 100 2 | Out-Null
Level $pass 0 255 2 | Out-Null
Level '<smart_status><passed>false</passed></smart_status>' 8 2 3 | Out-Null
Level $pass 16 2 3 | Out-Null
Level $pass 32 2 2 | Out-Null
Level $pass 64 2 0 | Out-Null                                    # old error-log entries are a note
Level $pass 128 2 2 | Out-Null
Level ($pass + '<nvme_smart_health_information_log><critical_warning>8</critical_warning><media_errors>2</media_errors></nvme_smart_health_information_log>') 4 90 3 3 | Out-Null
Level ($pass + '<nvme_smart_health_information_log><critical_warning>2</critical_warning></nvme_smart_health_information_log>') 0 1 2 | Out-Null
Level ($pass + '<nvme_smart_health_information_log><available_spare>5</available_spare><available_spare_threshold>10</available_spare_threshold></nvme_smart_health_information_log>') 0 1 3 | Out-Null
Level ($pass + '<nvme_smart_health_information_log><available_spare>100</available_spare><available_spare_threshold>0</available_spare_threshold></nvme_smart_health_information_log>') 0 1 0 | Out-Null
Level ($pass + '<temperature><current>83</current><op_limit_max>83</op_limit_max></temperature>') 0 2 2 | Out-Null
Level ($pass + '<temperature><current>95</current><critical_limit_max>95</critical_limit_max></temperature>') 0 2 3 | Out-Null
Level ($pass + '<temperature><current>50</current><op_limit_max>70</op_limit_max></temperature>') 0 2 0 | Out-Null
$attrs = '<ata_smart_attributes><table><item><id>197</id><name>Current_Pending_Sector</name><raw><string>3</string></raw></item><item><id>5</id><name>Reallocated_Sector_Ct</name><raw><string>0</string></raw></item></table></ata_smart_attributes>'
Level ($pass + $attrs) 0 2 2 1 | Out-Null
Level ($pass + '<ata_smart_attributes><table><item><id>5</id><name>Retired_Block_Count</name><raw><string>4</string></raw></item></table></ata_smart_attributes>') 0 2 0 | Out-Null

# inventory reconciliation: same device keeps its data; a different device on a reused number does not
$itemType = $type.GetNestedType('DriveItem', [Reflection.BindingFlags]'Public,NonPublic')
function DiskItem($number, $id) { $item = [Activator]::CreateInstance($itemType); $item.Number = $number; $item.Name = 'same enclosure'; $item.Identity = $id; $item }
function Change($old, $new) {
    $a = [Array]::CreateInstance($itemType, $old.Count); for ($i = 0; $i -lt $old.Count; $i++) { $a[$i] = $old[$i] }
    $b = [Array]::CreateInstance($itemType, $new.Count); for ($i = 0; $i -lt $new.Count; $i++) { $b[$i] = $new[$i] }
    Call 'Reconcile' @($a, $b)
}
$first = DiskItem 3 'A'; $same = DiskItem 3 'A'; $next = DiskItem 3 'B'
if (-not [object]::ReferenceEquals((Change @($first) @($same))[0], $first)) { throw 'Stable disk not retained' }
if (-not [object]::ReferenceEquals((Change @($first) @($next))[0], $next)) { throw 'Reused number inherited old disk' }
if (@(Change @($first) @()).Count -ne 0) { throw 'Removed disk retained' }
if (-not [object]::ReferenceEquals((Change @() @($next))[0], $next)) { throw 'Inserted disk missing' }
# 32-bit wrap detection by congruence (values measured on Colorful SL500, 2026-12-11)
$congruent = $type.GetMethods($flags) | Where-Object Name -eq 'Congruent' | Select-Object -First 1
function Congruence($std, $sector, $vendor, $unit) {
    $a = [object[]]@([Numerics.BigInteger]::Parse($std), [Numerics.BigInteger]$sector, [Numerics.BigInteger]::Parse($vendor), [Numerics.BigInteger]$unit, $null, $null)
    $ok = $congruent.Invoke($null, $a); @($ok, $a[4], $a[5])
}
$r = Congruence '1956663473' 512 '1275040' 33554432
if (-not $r[0] -or $r[1] -ne 19 -or $r[2] -ne -10576384) { throw "Wrap reconstruction failed: $r" }
$r = Congruence '887422976' 512 '13541' 33554432          # TEAM: no wrap, exact
if (-not $r[0] -or $r[1] -ne 0 -or $r[2] -ne 0) { throw "No-wrap congruence failed: $r" }
$r = Congruence '23423639502' 512 '23423639502' 512        # SK hynix: 48-bit counter, unit = sector
if (-not $r[0] -or $r[1] -ne 0) { throw "Sector-unit congruence failed: $r" }
$r = Congruence '1956663473' 512 '1275040' 1073741824      # wrong unit must not match
if ($r[0]) { throw 'Wrong unit accepted' }
$r = Congruence '1956800000' 512 '1275040' 33554432         # off by more than one unit must not match
if ($r[0]) { throw 'Mismatch accepted' }
# drive-write ratio (2 decimals, half up)
Expect (Call 'Ratio' @([Numerics.BigInteger]::Parse('455232978943'), [Numerics.BigInteger]::Parse('256060514304'))) '1,78' 'Ratio TEAM'
Expect (Call 'Ratio' @([Numerics.BigInteger]2, [Numerics.BigInteger]3)) '0,67' 'Ratio round'
Expect (Call 'Ratio' @([Numerics.BigInteger]::Parse('256060514304000'), [Numerics.BigInteger]::Parse('256060514304'))) '1.000,00' 'Ratio grouping'

# wear plausibility: indicator vs the highest wear host writes can cause (WAF 20, 200 P/E => 10 x drive writes %)
function WearCheck([string]$written, [string]$capacity, [int]$hours, [int]$used, [int]$maxUsed = -1, [string]$occupied = $null, [switch]$warn) {
    $s = [Activator]::CreateInstance($asm.GetType('SsdCheck+Snapshot'))
    $s.Assessment = [Activator]::CreateInstance($asm.GetType('SsdCheck+Assessment'))
    $a = [Activator]::CreateInstance($asm.GetType('SsdCheck+Amount'))
    $a.Low = [Numerics.BigInteger]::Parse($written); $a.High = $a.Low; $a.UnitBytes = 512
    $s.Written = $a
    $s.GetType().GetField('Capacity').SetValue($s, [Numerics.BigInteger]::Parse($capacity))
    $s.GetType().GetField('Hours').SetValue($s, [Numerics.BigInteger]$hours)
    $s.GetType().GetField('Used').SetValue($s, [Numerics.BigInteger]$used)
    if ($maxUsed -ge 0) { $s.GetType().GetField('MaxUsed').SetValue($s, [Numerics.BigInteger]$maxUsed) }
    if ($occupied) {
        $v = [Activator]::CreateInstance($asm.GetType('SsdCheck+VolumeRow'))
        $v.Total = [Numerics.BigInteger]::Parse($capacity); $v.Free = $v.Total - [Numerics.BigInteger]::Parse($occupied)
        $s.Volumes.Add($v)
    }
    if ($warn) { $r = [Activator]::CreateInstance($asm.GetType('SsdCheck+Reason')); $r.Level = 2; $r.En = 'Estimated remaining endurance <= 10%.'; $s.Assessment.Reasons.Add($r); $s.Assessment.Level = 2 }
    Call 'Usage' @($s) | Out-Null
    $s
}
$w = WearCheck '455232978943' '256060514304' 2040 62           # TEAM: 1.78 drive writes cannot wear 62%
if ($w.WearLimit -ne 18 -or $w.Assessment.Notes.Count -ne 1 -or $w.WearIssue -notmatch 'tối đa ~18%') { throw "TEAM wear inconsistency not flagged: $($w.WearLimit) / $($w.WearIssue)" }
if (-not ($w.Counters | Where-Object { $_.Text -eq '1,78 lần dung lượng ổ' })) { throw 'Drive-writes counter missing' }
if (-not ($w.Counters | Where-Object { $_.Text -eq '5,36 GB' })) { throw 'Per-day counter wrong' }
$w = WearCheck '12047576124416' '256060514304' 10743 2          # SK hynix: consistent
if ($null -ne $w.WearLimit -or $w.Assessment.Notes.Count -ne 0) { throw 'SK hynix wear wrongly flagged' }
$w = WearCheck '42785656096768' '512110190592' 34608 10         # Colorful (after wrap reconstruction): consistent
if ($null -ne $w.WearLimit) { throw 'Colorful wear wrongly flagged' }
$w = WearCheck '455232978943' '256060514304' 2040 23            # within limit + 5 slack
if ($null -ne $w.WearLimit) { throw 'Slack not applied' }

$w = WearCheck '12047576124416' '256060514304' 10743 2 3          # indicator went down: not a wear counter
if ($null -eq $w.WearIssue -or $w.WearIssue -notmatch 'GIẢM từ 3% xuống 2%') { throw "Decrease not detected: $($w.WearIssue)" }
$w = WearCheck '455232978943' '256060514304' 2040 62 -1 '158873890816'   # TEAM: equals occupied share (62,04%)
if ($w.WearIssue -notmatch '62,04%') { throw "Occupancy match not reported: $($w.WearIssue)" }
$w = WearCheck '455232978943' '256060514304' 2040 95 -1 $null -warn       # bogus indicator must not keep the endurance warning
if ($w.Assessment.Reasons.Count -ne 0 -or $w.Assessment.Level -ne 0) { throw 'Endurance warning from a disproven indicator kept' }
$w = WearCheck '12047576124416' '256060514304' 10743 95 -1 $null -warn    # plausible indicator keeps its warning
if ($w.Assessment.Level -ne 2) { throw 'Valid endurance warning removed' }

# vendor attribute units from curated drivedb names (used only without Device Statistics, marked unverified)
$s512 = [Numerics.BigInteger]512
foreach ($case in @(@('Host_Writes_32MiB','33554432'), @('Lifetime_Writes_GiB','1073741824'), @('Total_LBAs_Written','512'), @('Total_Writes_GB','1000000000'),
                    @('Host_Writes_MiB','1048576'), @('NAND_Writes_GiB',''), @('Raw_Read_Error_Rate',''), @('Host_Program_Page_Count',''), @('Total_Host_Writes',''))) {
    Expect (Call 'NamedUnit' @($case[0], $s512)) $case[1] "NamedUnit $($case[0])"
}
$attrs = '<ata_smart_attributes><table><item><id>1</id><name>Raw_Read_Error_Rate</name><raw><string>99</string></raw></item><item><id>241</id><name>Host_Writes_32MiB</name><raw><string>1000</string></raw></item><item><id>242</id><name>Host_Reads_32MiB</name><raw><string>2000 (extra)</string></raw></item></table></ata_smart_attributes>'
$named = Call 'NamedVendorAmount' @([System.Xml.Linq.XElement]::Parse("<root><model_family>Intel 520</model_family>$attrs</root>"), $true, $s512)
if ($named.Low -ne 33554432000 -or $named.High -ne 33587986431 -or -not $named.Unverified -or $named.VendorId -ne 241) { throw "Named vendor write amount wrong: $($named.Low) $($named.High)" }
$named = Call 'NamedVendorAmount' @([System.Xml.Linq.XElement]::Parse("<root><model_family>Intel 520</model_family>$attrs</root>"), $false, $s512)
if ($named.Low -ne 67108864000) { throw "Named vendor read amount wrong (error-rate attribute must be skipped): $($named.Low)" }
if ($null -ne (Call 'NamedVendorAmount' @([System.Xml.Linq.XElement]::Parse("<root>$attrs</root>"), $true, $s512))) { throw 'Generic (uncurated) attribute names must not be used' }

# SCSI / SAS: error counter log "gigabytes processed" (3 decimals) -> bytes +/- 0.5 MB; 0.000 = not reported
$scsi = [System.Xml.Linq.XElement]::Parse('<root><scsi_error_counter_log><read><gigabytes_processed>1234.567</gigabytes_processed></read><write><gigabytes_processed>0.000</gigabytes_processed></write></scsi_error_counter_log></root>')
$sa = Call 'ScsiAmount' @($scsi, 'read')
if ($sa.Low -ne 1234566500000 -or $sa.High -ne 1234567499999) { throw "SCSI bytes wrong: $($sa.Low) .. $($sa.High)" }
if ($null -ne (Call 'ScsiAmount' @($scsi, 'write'))) { throw 'SCSI zero must count as not reported' }

# interface-rate plausibility: unverified vendor figure dropped, standard counter keeps its value but flags the hours
function RateSnap([string]$low, [bool]$unverified, [int]$hours) {
    $s = [Activator]::CreateInstance($asm.GetType('SsdCheck+Snapshot')); $s.IsAta = $true
    $s.GetType().GetField('Hours').SetValue($s, [Numerics.BigInteger]$hours)
    $a = [Activator]::CreateInstance($asm.GetType('SsdCheck+Amount')); $a.Low = [Numerics.BigInteger]::Parse($low); $a.High = $a.Low; $a.Unverified = $unverified; $a.Vendor = $unverified; $a.UnitBytes = 1000000000; $a.Units = 1; $a.VendorName = 'Total_Writes_GB'
    $s.Written = $a
    Call 'CheckRates' @($s) | Out-Null
    $s
}
$r = RateSnap '12047576124416000000' $true 10743      # SK hynix sectors read as GB: 12 EB in 10743 h is impossible over SATA
if ($null -ne $r.Written -or $r.RejectedVendor -notmatch 'Total_Writes_GB' -or $r.RateIssue) { throw 'Implausible vendor unit not rejected' }
$r = RateSnap '12047576124416' $true 10743            # plausible
if ($null -eq $r.Written) { throw 'Plausible vendor figure dropped' }
$r = RateSnap '12047576124416' $false 1               # standard counter, 1 power-on hour: hours are wrong, not the counter
if ($null -eq $r.Written -or -not $r.RateIssue) { throw 'Implausible power-on hours not flagged' }

# per power-on day: read and write, midpoint of ranges
$w = WearCheck '455232978943' '256060514304' 2040 0
$rd = [Activator]::CreateInstance($asm.GetType('SsdCheck+Amount')); $rd.Low = [Numerics.BigInteger]::Parse('655385165824'); $rd.High = [Numerics.BigInteger]::Parse('655418720255')
$w.Read = $rd; $w.Counters.Clear(); Call 'Usage' @($w) | Out-Null
Expect $w.ReadPerDay '7710611094' 'Read per power-on day'
Expect $w.WritePerDay '5355682105' 'Write per power-on day'

# vendor wear fallback (named attributes from a drive-specific entry), ranked, bounded by host writes
function VendorSnap([string]$rows, [int]$used = -1, [string]$family = 'X family', [string]$written = '509290000000') {
    $s = [Activator]::CreateInstance($asm.GetType('SsdCheck+Snapshot')); $s.IsAta = $true
    $s.Assessment = [Activator]::CreateInstance($asm.GetType('SsdCheck+Assessment'))
    $a = [Activator]::CreateInstance($asm.GetType('SsdCheck+Amount')); $a.Low = [Numerics.BigInteger]::Parse($written); $a.High = $a.Low; $s.Written = $a
    $s.GetType().GetField('Capacity').SetValue($s, [Numerics.BigInteger]::Parse('256060514304'))
    if ($used -ge 0) { $s.GetType().GetField('Used').SetValue($s, [Numerics.BigInteger]$used) }
    $items = ($rows -split ';' | Where-Object { $_ } | ForEach-Object { $c = $_ -split ','; "<item><id>$($c[0])</id><name>$($c[1])</name><value>$($c[2])</value><raw><string>$($c[3])</string></raw></item>" }) -join ''
    $fam = if ($family) { "<model_family>$family</model_family>" } else { '' }
    Call 'VendorWear' @($s, [System.Xml.Linq.XElement]::Parse("<root>$fam<ata_smart_attributes><table>$items</table></ata_smart_attributes></root>")) | Out-Null
    $s
}
$team = '165,Max_Erase_Count,100,19;166,Min_Erase_Count,100,1;167,Average_Erase_Count,100,7;168,Max_Erase_Count_of_Spec,100,0;169,Remaining_Lifetime_Perc,100,100;177,Wear_Leveling_Count,100,170130'
$v = VendorSnap $team
if ($v.VendorUsed -ne 0 -or $v.VendorWearRank -ne 1 -or $v.VendorWearVi -notmatch '169 Remaining_Lifetime_Perc' -or $v.AvgErase -ne 7 -or $null -ne $v.RatedErase) { throw "TEAM vendor wear wrong: $($v.VendorUsed) $($v.VendorWearVi)" }
if ($v.VendorWearVi -notmatch '0,70%') { throw "Erase-count cross-check missing: $($v.VendorWearVi)" }
$v = VendorSnap '167,Average_Erase_Count,100,300;168,Max_Erase_Count_of_Spec,100,3000' -written '50000000000000'
if ($v.VendorUsed -ne 10) { throw "Erase / rated estimate wrong: $($v.VendorUsed)" }
$v = VendorSnap '177,Wear_Leveling_Count,97,36' -written '12047576124416'
if ($v.VendorUsed -ne 3 -or $v.VendorWearRank -ne 3) { throw "Default-name fallback wrong: $($v.VendorUsed) rank $($v.VendorWearRank)" }
$v = VendorSnap '169,Remaining_Lifetime_Perc,100,30'          # 70% used after 2 drive writes: physically impossible
if ($null -ne $v.VendorUsed -or $v.Assessment.Notes.Count -ne 1) { throw 'Implausible vendor wear accepted' }
$v = VendorSnap $team -family $null
if ($null -ne $v.VendorUsed) { throw 'Attributes of a drive not in any database must not be interpreted' }
$v = VendorSnap $team -used 62                                 # standard present (not yet disproven): only a cross-check note
if ($null -ne $v.VendorUsed -or $v.Assessment.Notes.Count -ne 1) { throw 'Standard/vendor disagreement not noted' }
$v = VendorSnap '169,Remaining_Lifetime_Perc,100,5' -written '50000000000000'   # vendor says 95% used: warning raised
if ($v.Assessment.Level -ne 2) { throw 'Vendor low-endurance warning missing' }

# --- Multi-vendor SSD & LiteOn CV8 regression tests ---

# 1. 16 MiB unit support (LiteOn CV8 HP OEM, SanDisk HP OEM, WD SA530)
Expect (Call 'NamedUnit' @('Host_Writes_16MiB', $s512)) '16777216' 'NamedUnit 16MiB'
Expect (Call 'NamedUnit' @('Lifetime_Wts_Frm_Hst_GB', $s512)) '1000000000' 'NamedUnit Seagate Wts_Frm_Hst_GB'
Expect (Call 'Unit' @([Numerics.BigInteger]16777216)) '16 MiB' 'Unit 16 MiB'

# 2. Expanded Assess() error attribute names (Intel/Micron/Seagate drivedb names)
Level ($pass + '<ata_smart_attributes><table><item><id>197</id><name>Pending_Sector_Count</name><raw><string>2</string></raw></item></table></ata_smart_attributes>') 0 2 2 1 | Out-Null
Level ($pass + '<ata_smart_attributes><table><item><id>187</id><name>Uncorrectable_Error_Cnt</name><raw><string>1</string></raw></item></table></ata_smart_attributes>') 0 2 2 1 | Out-Null
Level ($pass + '<ata_smart_attributes><table><item><id>5</id><name>Reallocated_Block_Count</name><raw><string>3</string></raw></item></table></ata_smart_attributes>') 0 2 2 1 | Out-Null

# 3. LiteOn CV8-CE256-HP: inverted Device Statistics 7:8 (reports 84% remaining instead of 16% used) + paired 173/201 erase cycles
$liteonRows = '1,Raw_Read_Error_Rate,100,0;5,Reallocated_Sector_Ct,100,0;9,Power_On_Hours,100,3007;12,Power_Cycle_Count,100,176;173,Average_Erase_Count,84,325;201,Percent_Lifetime_Remain,84,1675;241,Host_Writes_16MiB,100,997805;242,Host_Reads_16MiB,100,490201'
$v = VendorSnap $liteonRows -used 84 -family 'LiteOn/SSSTC CV8 HP OEM SATA SSD [SSDCheck verified]' -written '16740390461440'
if ($v.VendorUsed -ne 16 -or $v.AvgErase -ne 325 -or $v.RatedErase -ne 2000 -or -not $v.WearInverted) {
    throw "LiteOn inverted 7:8 not detected: VendorUsed=$($v.VendorUsed) Avg=$($v.AvgErase) Rated=$($v.RatedErase) Inverted=$($v.WearInverted)"
}

# 4. Brand-new drive with inverted 7:8 = 100 (remaining 100%): must void false low-endurance warning and report 0% used
$liteonNew = '1,Raw_Read_Error_Rate,100,0;5,Reallocated_Sector_Ct,100,0;9,Power_On_Hours,100,10;12,Power_Cycle_Count,100,5;173,Average_Erase_Count,100,1;201,Percent_Lifetime_Remain,100,1999;241,Host_Writes_16MiB,100,1000;242,Host_Reads_16MiB,100,500'
$sNew = [Activator]::CreateInstance($asm.GetType('SsdCheck+Snapshot')); $sNew.IsAta = $true
$sNew.Assessment = [Activator]::CreateInstance($asm.GetType('SsdCheck+Assessment'))
$rWarn = [Activator]::CreateInstance($asm.GetType('SsdCheck+Reason')); $rWarn.Level = 2; $rWarn.En = 'Rated endurance exhausted (100%).'; $sNew.Assessment.Reasons.Add($rWarn); $sNew.Assessment.Level = 2
$aNew = [Activator]::CreateInstance($asm.GetType('SsdCheck+Amount')); $aNew.Low = [Numerics.BigInteger]16777216000; $aNew.High = $aNew.Low; $sNew.Written = $aNew
$sNew.GetType().GetField('Capacity').SetValue($sNew, [Numerics.BigInteger]::Parse('256060514304'))
$sNew.GetType().GetField('Used').SetValue($sNew, [Numerics.BigInteger]100)
$itemsNew = ($liteonNew -split ';' | ForEach-Object { $c = $_ -split ','; "<item><id>$($c[0])</id><name>$($c[1])</name><value>$($c[2])</value><raw><string>$($c[3])</string></raw></item>" }) -join ''
Call 'VendorWear' @($sNew, [System.Xml.Linq.XElement]::Parse("<root><model_family>LiteOn/SSSTC CV8 HP OEM SATA SSD [SSDCheck verified]</model_family><ata_smart_attributes><table>$itemsNew</table></ata_smart_attributes></root>")) | Out-Null
if ($sNew.VendorUsed -ne 0 -or -not $sNew.WearInverted -or $sNew.Assessment.Level -ne 0) {
    throw "Brand-new inverted 7:8=100 failed: VendorUsed=$($sNew.VendorUsed) Inverted=$($sNew.WearInverted) Level=$($sNew.Assessment.Level)"
}

# 5. Unlisted LiteOn/HP OEM drive (model_family = null): paired 173+201 invariant still detected
$liteonUnlisted = '1,Raw_Read_Error_Rate,100,0;5,Reallocated_Sector_Ct,100,0;9,Power_On_Hours,100,3007;12,Power_Cycle_Count,100,176;173,Unknown_Attribute,84,325;201,Soft_Read_Error_Rate,84,1675;241,Total_LBAs_Written,100,997805;242,Total_LBAs_Read,100,490201'
$v = VendorSnap $liteonUnlisted -used 84 -family $null -written '16740390461440'
if ($v.VendorUsed -ne 16 -or $v.AvgErase -ne 325 -or $v.RatedErase -ne 2000 -or -not $v.WearInverted) {
    throw "Unlisted LiteOn paired 173/201 not detected: VendorUsed=$($v.VendorUsed) Avg=$($v.AvgErase) Rated=$($v.RatedErase)"
}

# 6. Unlisted Silicon Motion SSD (Colorful SL500 / KingSpec / Netac, model_family = null): controller fingerprint
$smiRows = '1,Raw_Read_Error_Rate,100,0;5,Reallocated_Sector_Ct,100,0;9,Power_On_Hours,100,7247;12,Power_Cycle_Count,100,2512;160,Unknown_Attribute,100,0;161,Unknown_Attribute,100,93;163,Unknown_Attribute,100,39;164,Unknown_Attribute,100,199903;165,Unknown_Attribute,100,549;166,Unknown_Attribute,100,10;167,Unknown_Attribute,100,139;168,Unknown_Attribute,100,5050;169,Unknown_Attribute,100,98;241,Total_LBAs_Written,100,391969;242,Total_LBAs_Read,100,382093;245,Unknown_Attribute,100,659447'
$v = VendorSnap $smiRows -family $null -written '13152297156608'
if ($v.VendorUsed -ne 2 -or $v.AvgErase -ne 139 -or $v.MaxErase -ne 549 -or $v.MinErase -ne 10 -or $v.RatedErase -ne 5050) {
    throw "Unlisted SMI controller wear failed: Used=$($v.VendorUsed) Avg=$($v.AvgErase) Rated=$($v.RatedErase)"
}

# 7. Unlisted Phison S11 SSD (Kingston A400 style: 231 VALUE=100, RAW=88, model_family = null)
$phisonRows = '1,Raw_Read_Error_Rate,100,0;9,Power_On_Hours,100,1500;12,Power_Cycle_Count,100,400;168,Unknown_Attribute,100,0;170,Unknown_Attribute,100,5;173,Unknown_Attribute,100,120;192,Power-Off_Retract_Count,100,12;194,Temperature_Celsius,35,35;218,Unknown_Attribute,100,0;231,Temperature_Celsius,100,88;241,Total_LBAs_Written,100,15000'
$v = VendorSnap $phisonRows -family $null -written '16106127360000'
if ($v.VendorUsed -ne 12) { throw "Unlisted Phison S11 wear failed: Used=$($v.VendorUsed)" }

# 8. Unlisted Maxio SSD (206/207/208 min/max/avg + 231, model_family = null)
$maxioRows = '5,Reallocated_Sector_Ct,100,0;9,Power_On_Hours,100,1200;12,Power_Cycle_Count,100,300;167,Unknown_Attribute,100,0;168,Unknown_Attribute,100,0;169,Unknown_Attribute,100,2;206,Unknown_Attribute,100,5;207,Unknown_Attribute,100,80;208,Unknown_Attribute,100,40;231,Unknown_Attribute,95,95;241,Total_LBAs_Written,100,5000'
$v = VendorSnap $maxioRows -family $null -written '5000000000000'
if ($v.VendorUsed -ne 5 -or $v.AvgErase -ne 40 -or $v.MinErase -ne 5 -or $v.MaxErase -ne 80) {
    throw "Unlisted Maxio wear failed: Used=$($v.VendorUsed) Avg=$($v.AvgErase)"
}

# 9. Unlisted Kioxia/Toshiba SSD with 173 VALUE in 101..200 range (185 => 85% remaining => 15% used)
$kioxiaRows = '9,Power_On_Hours,100,2000;12,Power_Cycle_Count,100,300;167,Unknown_Attribute,100,0;168,Unknown_Attribute,100,0;169,Unknown_Attribute,100,0;173,Unknown_Attribute,185,300;194,Temperature_Celsius,38,38;241,Total_LBAs_Written,100,300000'
$sKioxia = [Activator]::CreateInstance($asm.GetType('SsdCheck+Snapshot')); $sKioxia.IsAta = $true; $sKioxia.Model = 'KIOXIA-EXCERIA SATA SSD'
$sKioxia.Assessment = [Activator]::CreateInstance($asm.GetType('SsdCheck+Assessment'))
$aK = [Activator]::CreateInstance($asm.GetType('SsdCheck+Amount')); $aK.Low = [Numerics.BigInteger]::Parse('10066329600000'); $aK.High = $aK.Low; $sKioxia.Written = $aK
$sKioxia.GetType().GetField('Capacity').SetValue($sKioxia, [Numerics.BigInteger]::Parse('480103981056'))
$itemsK = ($kioxiaRows -split ';' | ForEach-Object { $c = $_ -split ','; "<item><id>$($c[0])</id><name>$($c[1])</name><value>$($c[2])</value><raw><string>$($c[3])</string></raw></item>" }) -join ''
Call 'VendorWear' @($sKioxia, [System.Xml.Linq.XElement]::Parse("<root><model_name>KIOXIA-EXCERIA SATA SSD</model_name><ata_smart_attributes><table>$itemsK</table></ata_smart_attributes></root>")) | Out-Null
if ($sKioxia.VendorUsed -ne 15) { throw "Kioxia 101..200 wear failed: Used=$($sKioxia.VendorUsed)" }

# 10. Unlisted Micron/Crucial SSD (173 + 202 where VALUE + RAW = 100, model_family = null)
$micronRows = '1,Raw_Read_Error_Rate,100,0;5,Reallocated_Sector_Ct,100,0;9,Power_On_Hours,100,5000;12,Power_Cycle_Count,100,500;171,Unknown_Attribute,100,0;172,Unknown_Attribute,100,0;173,Unknown_Attribute,92,120;174,Unknown_Attribute,100,10;202,Unknown_Attribute,92,8;246,Unknown_Attribute,100,20000000000'
$v = VendorSnap $micronRows -family $null -written '10240000000000'
if ($v.VendorUsed -ne 8 -or $v.AvgErase -ne 120) { throw "Unlisted Micron/Crucial wear failed: Used=$($v.VendorUsed) Avg=$($v.AvgErase)" }

# 11. Corrupted ATA Device Statistics 1:24/1:40 (LiteOn CV8 reports 997784 sectors = 0.51 GB while C:\ holds 160 GB)
$sBadStat = [Activator]::CreateInstance($asm.GetType('SsdCheck+Snapshot')); $sBadStat.IsAta = $true; $sBadStat.Model = 'LITEON CV8-CE256-HP'
$sBadStat.Assessment = [Activator]::CreateInstance($asm.GetType('SsdCheck+Assessment'))
$sBadStat.GetType().GetField('Hours').SetValue($sBadStat, [Numerics.BigInteger]3007)
$sBadStat.GetType().GetField('Capacity').SetValue($sBadStat, [Numerics.BigInteger]::Parse('256060514304'))
$sBadStat.Written = Call 'Traffic' @([Nullable[Numerics.BigInteger]][Numerics.BigInteger]997784, [Nullable[Numerics.BigInteger]][Numerics.BigInteger]512, $false)
$sBadStat.Read = Call 'Traffic' @([Nullable[Numerics.BigInteger]][Numerics.BigInteger]489993, [Nullable[Numerics.BigInteger]][Numerics.BigInteger]512, $false)
$volC = [Activator]::CreateInstance($asm.GetType('SsdCheck+VolumeRow'))
$volC.Path = 'C:\'; $volC.Total = [Numerics.BigInteger]::Parse('194268622848'); $volC.Free = [Numerics.BigInteger]::Parse('34069475328')
$sBadStat.Volumes.Add($volC)
$itemsL = ($liteonRows -split ';' | ForEach-Object { $c = $_ -split ','; "<item><id>$($c[0])</id><name>$($c[1])</name><value>$($c[2])</value><raw><string>$($c[3])</string></raw></item>" }) -join ''
$xmlL = [System.Xml.Linq.XElement]::Parse("<root><model_family>LiteOn/SSSTC CV8 HP OEM SATA SSD [SSDCheck verified]</model_family><ata_smart_attributes><table>$itemsL</table></ata_smart_attributes></root>")
Call 'ValidateTraffic' @($sBadStat, $xmlL, [Numerics.BigInteger]512) | Out-Null
if ($null -eq $sBadStat.Written -or $sBadStat.Written.Low -ne ([Numerics.BigInteger]997805 * 16777216) -or $sBadStat.Written.Unverified) {
    throw "Corrupted Device Statistics 1:24 not replaced by verified 16 MiB: Written=$($sBadStat.Written)"
}
if ($null -eq $sBadStat.Read -or $sBadStat.Read.Low -ne ([Numerics.BigInteger]490201 * 16777216)) {
    throw "Corrupted Device Statistics 1:40 not replaced by verified 16 MiB: Read=$($sBadStat.Read)"
}

# 12. History delta plausibility: impossible jump (0.51 GB -> 16.74 TB in 0 hours) must reset baseline
$maxSata = [Numerics.BigInteger]600000000
if (Call 'HistoryDeltaPlausible' @([Numerics.BigInteger]::Parse('16739879596032'), [Numerics.BigInteger]0, [double]300.0, $maxSata)) {
    throw 'Impossible 16.7 TB jump in 0 hours accepted by history'
}
if (-not (Call 'HistoryDeltaPlausible' @([Numerics.BigInteger]::Parse('5000000000'), [Numerics.BigInteger]1, [double]3600.0, $maxSata))) {
    throw 'Plausible 5 GB write in 1 hour rejected by history'
}

# 13. Full end-to-end pipeline (ValidateTraffic -> Usage -> VendorWear) on Admin-mode LITEON CV8-CE256-HP
$sFull = [Activator]::CreateInstance($asm.GetType('SsdCheck+Snapshot')); $sFull.IsAta = $true; $sFull.Model = 'LITEON CV8-CE256-HP'
$sFull.Assessment = [Activator]::CreateInstance($asm.GetType('SsdCheck+Assessment'))
$sFull.GetType().GetField('Hours').SetValue($sFull, [Numerics.BigInteger]3008)
$sFull.GetType().GetField('Capacity').SetValue($sFull, [Numerics.BigInteger]::Parse('256060514304'))
$sFull.GetType().GetField('Used').SetValue($sFull, [Numerics.BigInteger]84)
$sFull.Written = Call 'Traffic' @([Nullable[Numerics.BigInteger]][Numerics.BigInteger]997854, [Nullable[Numerics.BigInteger]][Numerics.BigInteger]512, $false)
$sFull.Read = Call 'Traffic' @([Nullable[Numerics.BigInteger]][Numerics.BigInteger]490208, [Nullable[Numerics.BigInteger]][Numerics.BigInteger]512, $false)
$sFull.Volumes.Add($volC)
Call 'ValidateTraffic' @($sFull, $xmlL, [Numerics.BigInteger]512) | Out-Null
Call 'Usage' @($sFull) | Out-Null
Call 'VendorWear' @($sFull, $xmlL) | Out-Null
if ($sFull.VendorUsed -ne 16 -or -not $sFull.WearInverted -or $sFull.Assessment.Level -ne 0 -or $null -eq $sFull.WritePerDay -or $sFull.WritePerDay -lt [Numerics.BigInteger]100000000000) {
    throw "End-to-end LiteOn Admin pipeline failed: VendorUsed=$($sFull.VendorUsed) Inverted=$($sFull.WearInverted) Level=$($sFull.Assessment.Level) WritePerDay=$($sFull.WritePerDay)"
}

'check-units: all tests passed'
