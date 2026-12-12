$ErrorActionPreference = 'Stop'
foreach ($disk in Get-Disk) {
    $report = & "$PSScriptRoot\ssdcheck.exe" $disk.Number | Out-String
    if ($LASTEXITCODE -ne 0) { throw "Disk $($disk.Number): read failed" }
    foreach ($field in 'Power cycles:', 'Power-on:', 'Host read:', 'Host written:', 'Temperature:', 'Volume', 'endurance') {
        if (!$report.Contains($field)) { throw "Disk $($disk.Number): missing $field" }
    }
}
