# Bouwt de Windows-client en test die met een nagebootste iPhone.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$bin = Join-Path $PSScriptRoot 'bin'
New-Item -ItemType Directory -Force $bin | Out-Null
& "$root\windows\build.ps1" -Out $bin
$fw = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
& "$fw\csc.exe" /nologo /utf8output /codepage:65001 /target:exe /main:IPhoneAI.Tests "/out:$bin\tests.exe" `
    /r:System.Web.Extensions.dll /r:System.Security.dll /r:System.Xml.dll /r:System.Core.dll `
    "/r:$fw\WPF\PresentationFramework.dll" "/r:$fw\WPF\PresentationCore.dll" "/r:$fw\WPF\WindowsBase.dll" "/r:$fw\System.Xaml.dll" `
    "$root\windows\Core.cs" "$root\windows\Gui.cs" "$PSScriptRoot\FakePhone.cs" "$PSScriptRoot\Tests.cs"
if ($LASTEXITCODE) { exit 1 }
# Elk deel heeft een eigen nagebootste iPhone en map, dus ze kunnen tegelijk draaien.
$parts = foreach ($name in 'usb', 'wifi', 'overig', 'venster') {
    $temp = Join-Path $bin "temp-$name"
    New-Item -ItemType Directory -Force $temp | Out-Null
    $p = Start-Process "$bin\tests.exe" "`"$bin`" `"$temp`" $name" -NoNewWindow -PassThru `
        -RedirectStandardOutput "$temp\uitvoer.txt" -RedirectStandardError "$temp\fouten.txt"
    $null = $p.Handle # nodig om straks de afsluitcode te kunnen lezen
    [pscustomobject]@{ Name = $name; Process = $p; Temp = $temp }
}
$failed = 0
foreach ($part in $parts) {
    if (-not $part.Process.WaitForExit(60000)) { $part.Process.Kill(); $part.Process.WaitForExit() }
    Write-Host "$($part.Name):"
    Get-Content "$($part.Temp)\uitvoer.txt", "$($part.Temp)\fouten.txt" -Encoding UTF8 | Write-Host
    if ($part.Process.ExitCode -ne 0) { $failed++ }
}
if ($failed) { Write-Host "$failed onderdelen mislukt."; exit 1 }
Write-Host 'Alles geslaagd.'
