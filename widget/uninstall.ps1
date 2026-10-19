<#
  Desk 위젯 제거. 설정·캐시(%USERPROFILE%\.desk-widget)는 -All을 줄 때만 지운다.
  사용: powershell -ExecutionPolicy Bypass -File widget\uninstall.ps1 [-All]
#>
param([switch]$All)
$ErrorActionPreference = 'Continue'

Get-Process DeskWidget, DeskWidget.Board -ErrorAction SilentlyContinue | Stop-Process -Force
Get-AppxPackage -Name 'Desk.Widget' -ErrorAction SilentlyContinue | Remove-AppxPackage
Remove-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'DeskWidget' -ErrorAction SilentlyContinue
Remove-Item (Join-Path ([Environment]::GetFolderPath('Programs')) 'Desk 위젯.lnk') -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 500
Remove-Item -Recurse -Force (Join-Path $env:LOCALAPPDATA 'DeskWidget') -ErrorAction SilentlyContinue
if ($All) { Remove-Item -Recurse -Force (Join-Path $env:USERPROFILE '.desk-widget') -ErrorAction SilentlyContinue }
Write-Host 'Desk 위젯을 지웠어요.' -ForegroundColor Green
