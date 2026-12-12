param([Parameter(Mandatory)][uint32]$SataDisk, [Parameter(Mandatory)][uint32]$UsbSatDisk)
$ErrorActionPreference = 'Stop'
foreach ($disk in $SataDisk, $UsbSatDisk) {
    $output = & "$PSScriptRoot\ssdcheck.exe" $disk | Out-String
    if ($LASTEXITCODE -ne 0 -or "$output" -notmatch 'SMART (PASS|FAIL)' -or "$output" -notmatch 'endurance') { throw "SMART read failed on disk $disk" }
}
$output = & "$PSScriptRoot\ssdcheck.exe" $UsbSatDisk sat | Out-String
if ($LASTEXITCODE -ne 0 -or "$output" -notmatch 'SMART (PASS|FAIL)') { throw 'Explicit SAT failed' }
& "$PSScriptRoot\ssdcheck.exe" $UsbSatDisk '--all' | Out-Null
if ($LASTEXITCODE -ne 2) { throw 'Invalid transport accepted' }
