# Bouwt beide programma's met de C#-compiler die bij Windows zit.
param([string]$Out = (Join-Path $PSScriptRoot 'bin'))
$ErrorActionPreference = 'Stop'
$fw = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
New-Item -ItemType Directory -Force $Out | Out-Null
$common = @('/nologo', '/optimize+', '/utf8output', '/codepage:65001', '/warn:3',
    '/r:System.Web.Extensions.dll', '/r:System.Security.dll', '/r:System.Xml.dll', '/r:System.Core.dll')
$wpf = @("/r:$fw\WPF\PresentationFramework.dll", "/r:$fw\WPF\PresentationCore.dll", "/r:$fw\WPF\WindowsBase.dll", "/r:$fw\System.Xaml.dll")
& "$fw\csc.exe" $common /target:exe "/out:$Out\iphone-ai.exe" "$PSScriptRoot\Core.cs" "$PSScriptRoot\Cli.cs"
if ($LASTEXITCODE) { exit 1 }
& "$fw\csc.exe" $common $wpf /target:winexe "/out:$Out\iPhoneAI.exe" "$PSScriptRoot\Core.cs" "$PSScriptRoot\Gui.cs"
if ($LASTEXITCODE) { exit 1 }
Write-Host "Klaar: $Out\iPhoneAI.exe (venster) en $Out\iphone-ai.exe (console)"
