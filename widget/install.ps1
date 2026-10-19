<#
  Desk 위젯 설치: 빌드해서 %LOCALAPPDATA%\DeskWidget 에 넣고,
  바탕화면 위젯은 시작 메뉴·자동 실행에, 위젯 보드 제공자는 Windows에 등록한다.

  사용: powershell -ExecutionPolicy Bypass -File widget\install.ps1 [-SkipBoard] [-SkipDesktop] [-NoAutostart]
#>
param(
  [switch]$SkipBoard,
  [switch]$SkipDesktop,
  [switch]$NoAutostart
)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$dest = Join-Path $env:LOCALAPPDATA 'DeskWidget'

function Step($msg) { Write-Host "`n▶ $msg" -ForegroundColor Magenta }

# ---------- .NET SDK ----------
function Find-Dotnet {
  $candidates = @((Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'))
  $onPath = Get-Command dotnet -ErrorAction SilentlyContinue
  if ($onPath) { $candidates += $onPath.Source }
  foreach ($c in $candidates) {
    if ((Test-Path $c) -and (& $c --list-sdks 2>$null | Select-String '^8\.|^9\.|^10\.')) { return $c }
  }
  return $null
}

Step '.NET SDK 확인'
$dotnet = Find-Dotnet
if (-not $dotnet) {
  Write-Host '.NET 8 SDK가 없어서 사용자 폴더에 설치해요 (관리자 권한 필요 없음).'
  $script = Join-Path $env:TEMP 'dotnet-install.ps1'
  Invoke-WebRequest https://dot.net/v1/dotnet-install.ps1 -OutFile $script -UseBasicParsing
  & $script -Channel 8.0 -InstallDir (Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet') -NoPath
  $dotnet = Find-Dotnet
  if (-not $dotnet) { throw '.NET SDK 설치에 실패했어요.' }
}
Write-Host $dotnet
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

# ---------- 실행 중인 위젯 멈추기 ----------
Step '실행 중인 위젯 닫기'
Get-Process DeskWidget, DeskWidget.Board -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500

# ---------- 바탕화면 위젯 ----------
if (-not $SkipDesktop) {
  Step '바탕화면 위젯 빌드'
  $out = Join-Path $dest 'desktop'
  & $dotnet publish (Join-Path $root 'Desktop\DeskWidget.Desktop.csproj') -c Release -o $out --nologo -v q
  if ($LASTEXITCODE -ne 0) { throw '바탕화면 위젯 빌드 실패' }
  $exe = Join-Path $out 'DeskWidget.exe'

  # 시작 메뉴 바로가기
  $lnk = Join-Path ([Environment]::GetFolderPath('Programs')) 'Desk 위젯.lnk'
  $sh = New-Object -ComObject WScript.Shell
  $s = $sh.CreateShortcut($lnk)
  $s.TargetPath = $exe
  $s.WorkingDirectory = $out
  $s.Description = 'Desk 일정 · 구글 캘린더 바탕화면 위젯'
  $s.Save()
  Write-Host "시작 메뉴: $lnk"

  if (-not $NoAutostart) {
    Set-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'DeskWidget' -Value "`"$exe`""
    Write-Host '로그인할 때 자동으로 켜져요 (트레이 메뉴에서 끌 수 있어요).'
  }
}

# ---------- 위젯 보드 (Win+W) ----------
if (-not $SkipBoard) {
  Step '위젯 보드 제공자 빌드'
  $out = Join-Path $dest 'board'
  Get-AppxPackage -Name 'Desk.Widget' -ErrorAction SilentlyContinue | Remove-AppxPackage
  if (Test-Path $out) { Remove-Item -Recurse -Force $out }
  & $dotnet publish (Join-Path $root 'Board\DeskWidget.Board.csproj') -c Release -o $out --nologo -v q
  if ($LASTEXITCODE -ne 0) { throw '위젯 보드 제공자 빌드 실패' }
  Copy-Item (Join-Path $root 'Board\Package\AppxManifest.xml') $out -Force
  Copy-Item (Join-Path $root 'Board\Package\Assets') $out -Recurse -Force
  New-Item -ItemType Directory -Force (Join-Path $out 'Public') | Out-Null

  $dev = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock' -ErrorAction SilentlyContinue
  if ($dev.AllowDevelopmentWithoutDevLicense -eq 1) {
    Step '위젯 보드에 등록'
    Add-AppxPackage -Register (Join-Path $out 'AppxManifest.xml')
    Write-Host 'Win+W → 위젯 추가(+)에서 "Desk 일정" · "Desk 달력"을 고르세요.'
  }
  else {
    Write-Host ''
    Write-Host '위젯 보드 등록에는 "개발자 모드"가 필요해요.' -ForegroundColor Yellow
    Write-Host '  설정 → 시스템 → 고급(또는 개발자용) → 개발자 모드 켜기'
    Write-Host '  켠 다음 이 스크립트를 -SkipDesktop 옵션으로 다시 실행하세요.'
    Start-Process 'ms-settings:developers'
  }
}

if (-not $SkipDesktop) {
  Step '바탕화면 위젯 실행'
  # 방금 만든 exe는 백신 검사 중에 잠깐 '액세스 거부'가 날 수 있어서 몇 번 다시 시도한다
  $exe = Join-Path $dest 'desktop\DeskWidget.exe'
  for ($i = 0; $i -lt 10; $i++) {
    try { Start-Process $exe -ErrorAction Stop; break }
    catch { Start-Sleep -Seconds 1 }
  }
}
Write-Host "`n끝! 설정 탭에서 Desk 토큰과 구글 캘린더 주소를 넣으세요." -ForegroundColor Green
