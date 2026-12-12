# Builds the portable ssdcheck.exe (single file) with the C# compiler that ships with .NET Framework.
# Targets .NET Framework 4.5 reference assemblies when installed, so the EXE runs on Windows 7 SP1 (with .NET 4.5+)
# through Windows 11; Windows 8+ already include a compatible runtime.
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $smart = "$env:ProgramFiles\smartmontools"
    $source = 'third-party\smartmontools-7.5.tar.gz'
    if ((Get-FileHash "$smart\bin\smartctl.exe").Hash -ne 'B5DB94E5082C042BE44994B7A4FA8F7B5C8E713B2AB1C9A560D8F7A7995EA27D' -or
        (Get-FileHash $source).Hash -ne '690B83CA331378DA9EA0D9D61008C4B22DDE391387B9BBAD7F29387F2595F76E') {
        throw 'Build requires the official smartmontools 7.5 Windows x64 install and the matching source archive.'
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
        "/resource:$smart\bin\smartctl.exe,smartctl.exe", "/resource:$smart\bin\drivedb.h,drivedb.h", "/resource:$smart\doc\COPYING.txt,smartmontools-COPYING.txt",
        "/resource:$source,smartmontools-7.5.tar.gz") + ('SsdCheck.cs', 'Dashboard.cs', 'Dashboard.xaml', 'app.manifest', 'ssdcheck.ico', 'make-icon.ps1', 'build.ps1', 'LICENSE.txt', 'drivedb-ssdcheck.h' | ForEach-Object { "/resource:$_,$_" })
    & $csc /nologo /target:winexe /platform:anycpu /optimize+ /warnaserror /codepage:65001 /win32icon:ssdcheck.ico /win32manifest:app.manifest /out:ssdcheck.exe @references @resources SsdCheck.cs Dashboard.cs
    if ($LASTEXITCODE) { throw 'Build failed' }
    Get-Item ssdcheck.exe | Select-Object Name, Length, LastWriteTime
} finally { Pop-Location }
