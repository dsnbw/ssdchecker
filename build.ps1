# Builds the portable ssdcheck.exe (single file) with the C# compiler that ships with .NET Framework.
# Targets .NET Framework 4.5 reference assemblies when installed, so the EXE runs on Windows 7 SP1 (with .NET 4.5+)
# through Windows 11; Windows 8+ already include a compatible runtime.
param([string]$SmartDir = "$env:ProgramFiles\smartmontools")
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
$tempSmart = $null
try {
    $expectedSmartHash = 'B5DB94E5082C042BE44994B7A4FA8F7B5C8E713B2AB1C9A560D8F7A7995EA27D'
    $expectedSrcHash = '690B83CA331378DA9EA0D9D61008C4B22DDE391387B9BBAD7F29387F2595F76E'
    $source = 'third-party\smartmontools-7.5.tar.gz'
    $smartExe = "$SmartDir\bin\smartctl.exe"
    $smartDb = "$SmartDir\bin\drivedb.h"
    $smartCopy = "$SmartDir\doc\COPYING.txt"

    # If smartmontools 7.5 is not installed locally, reuse the hash-verified bundled binaries embedded in an existing ssdcheck.exe.
    if (!(Test-Path $smartExe) -and (Test-Path 'ssdcheck.exe')) {
        $tempSmart = Join-Path ([IO.Path]::GetTempPath()) ("ssdcheck-build-" + [Guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Force -Path $tempSmart | Out-Null
        $rawExe = [IO.File]::ReadAllBytes((Resolve-Path 'ssdcheck.exe').Path)
        $asm = [Reflection.Assembly]::Load($rawExe)
        foreach ($pair in @(@('smartctl.exe', 'smartctl.exe'), @('drivedb.h', 'drivedb.h'), @('smartmontools-COPYING.txt', 'COPYING.txt'))) {
            $stream = $asm.GetManifestResourceStream($pair[0])
            if ($null -eq $stream) { throw "Existing ssdcheck.exe is missing embedded resource $($pair[0])." }
            $fs = [IO.File]::Create((Join-Path $tempSmart $pair[1]))
            try { $stream.CopyTo($fs) } finally { $fs.Dispose(); $stream.Dispose() }
        }
        $smartExe = Join-Path $tempSmart 'smartctl.exe'
        $smartDb = Join-Path $tempSmart 'drivedb.h'
        $smartCopy = Join-Path $tempSmart 'COPYING.txt'
    }

    if (!(Test-Path $smartExe) -or !(Test-Path $smartDb) -or !(Test-Path $smartCopy) -or !(Test-Path $source) -or
        (Get-FileHash $smartExe).Hash -ne $expectedSmartHash -or
        (Get-FileHash $source).Hash -ne $expectedSrcHash) {
        throw 'Build requires the official smartmontools 7.5 Windows x64 install (or an existing ssdcheck.exe with hash-verified smartctl 7.5) and the matching source archive.'
    }
    $csc = "$env:windir\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
    if (!(Test-Path $csc)) { $csc = "$env:windir\Microsoft.NET\Framework\v4.0.30319\csc.exe" }
    $refs = "${env:ProgramFiles(x86)}\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.5"
    $names = 'mscorlib', 'System', 'System.Core', 'System.Xml', 'System.Xml.Linq', 'System.Runtime.Serialization', 'System.Management', 'System.Numerics', 'System.Xaml', 'WindowsBase', 'PresentationCore', 'PresentationFramework'
    if (Test-Path "$refs\mscorlib.dll") {
        $references = @('/nostdlib+', '/noconfig') + ($names | ForEach-Object { "/r:$refs\$_.dll" })
    } else {
        Write-Warning '.NET 4.5 reference assemblies not found; compiling against the installed runtime (check API use manually).'
        $runtime = Split-Path $csc
        $references = @('/noconfig') + ($names | Where-Object { $_ -ne 'mscorlib' } | ForEach-Object { if ($_ -in 'WindowsBase', 'PresentationCore', 'PresentationFramework') { "/r:$runtime\WPF\$_.dll" } else { "/r:$_.dll" } })
    }
    $resources = @(
        "/resource:$smartExe,smartctl.exe", "/resource:$smartDb,drivedb.h", "/resource:$smartCopy,smartmontools-COPYING.txt",
        "/resource:$source,smartmontools-7.5.tar.gz") + ('SsdCheck.cs', 'Dashboard.cs', 'Dashboard.xaml', 'app.manifest', 'ssdcheck.ico', 'make-icon.ps1', 'build.ps1', 'LICENSE.txt', 'drivedb-ssdcheck.h' | ForEach-Object { "/resource:$_,$_" })
    & $csc /nologo /target:winexe /platform:anycpu /optimize+ /warnaserror /codepage:65001 /win32icon:ssdcheck.ico /win32manifest:app.manifest /out:ssdcheck.exe @references @resources SsdCheck.cs Dashboard.cs
    if ($LASTEXITCODE) { throw 'Build failed' }
    Get-Item ssdcheck.exe | Select-Object Name, Length, LastWriteTime
} finally {
    if ($tempSmart -and (Test-Path $tempSmart)) { Remove-Item -Recurse -Force $tempSmart -ErrorAction SilentlyContinue }
    Pop-Location
}
