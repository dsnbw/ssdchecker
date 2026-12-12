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

'check-units: all tests passed'
