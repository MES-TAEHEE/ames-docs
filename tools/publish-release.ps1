<#
.SYNOPSIS
    POP·InjAgent 설치/자동 업데이트 릴리스를 만든다(Velopack). 결과 폴더를 서버(HTTP 폴더 또는 공유 폴더)에 올리면 된다.

.DESCRIPTION
    1) self-contained win-x64 로 publish (대상 PC 에 .NET 설치 불필요)
    2) 설정 파일은 작업 폴더의 로컬 수정본이 아니라 **커밋된 버전(HEAD)** 을 담는다 (publish-pop.ps1 과 같은 규칙)
    3) vpk pack → publish\releases\<앱>\ 에 Setup.exe · *.nupkg · releases.win.json 생성
    4) 부트스트랩 파일 Install-<앱>.cmd 생성 — 현장 PC 는 이 파일 하나만 실행하면 서버에서 Setup 을 받아 설치하고,
       그 서버 주소를 PC별 설정(%LocalAppData%\AMES\<앱>\appsettings.local.json 의 Update:Source)에 적어 이후 자동 업데이트가 같은 곳을 본다.
    5) -Upload 를 주면 vpk upload local 로 서버 폴더(공유 경로 포함)에 복사

    사전 준비: dotnet tool install -g vpk   (한 번)

.PARAMETER ServerUrl
    현장 PC 가 접속할 주소 — 앱 폴더까지. 예) http://서버/ames-updates/pop  또는  \\서버\공유\ames-updates\pop
.PARAMETER Version
    SemVer. 기본 1.0.<커밋 수> (올릴 때마다 커진다).
.EXAMPLE
    pwsh tools\publish-release.ps1 -App Pop -ServerUrl http://172.29.3.30/ames-updates/pop
    pwsh tools\publish-release.ps1 -App All -ServerUrl \\fileserver\ames\updates -Upload \\fileserver\ames\updates
      (-App All 이면 ServerUrl 뒤에 /pop, /injagent 가 붙는다)
#>
[CmdletBinding()]
param(
    [ValidateSet('Pop', 'InjAgent', 'All')][string]$App = 'Pop',
    [Parameter(Mandatory)][string]$ServerUrl,
    [string]$Version,
    [string]$Upload,
    [string]$Configuration = 'Release'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not (Get-Command vpk -ErrorAction SilentlyContinue)) { throw 'vpk 가 없습니다: dotnet tool install -g vpk' }
if (-not $Version) { $Version = "1.0.$(git -C $root rev-list --count HEAD)" }

$apps = @{
    Pop      = @{ Id = 'AMES.Pop';      Title = 'AMES POP';      Proj = 'src\03_Pop\AMES.Pop\AMES.Pop.csproj';           Dir = 'src/03_Pop/AMES.Pop';      Exe = 'AMES.Pop.exe';      Cfg = @('appsettings.json', 'appsettings.Production.json'); Short = 'pop' }
    InjAgent = @{ Id = 'AMES.InjAgent'; Title = 'AMES InjAgent'; Proj = 'src\07_Etc\AMES.InjAgent\AMES.InjAgent.csproj'; Dir = 'src/07_Etc/AMES.InjAgent'; Exe = 'AMES.InjAgent.exe'; Cfg = @('appsettings.json');                             Short = 'injagent' }
}
$targets = if ($App -eq 'All') { 'Pop', 'InjAgent' } else { , $App }

foreach ($name in $targets) {
    $a = $apps[$name]
    $build = Join-Path $root "publish\build\$($a.Short)"
    $rel   = Join-Path $root "publish\releases\$($a.Short)"
    $url   = if ($App -eq 'All') { ($ServerUrl.TrimEnd('/', '\') + '/' + $a.Short) } else { $ServerUrl.TrimEnd('/', '\') }

    foreach ($d in $build, $rel) { if (Test-Path $d) { Remove-Item $d -Recurse -Force }; New-Item -ItemType Directory -Force $d | Out-Null }

    Write-Host "`n== $($a.Id) $Version publish =="
    dotnet publish (Join-Path $root $a.Proj) -c $Configuration -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:Version=$Version `
        -p:DebugType=none -p:DebugSymbols=false -o $build
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish 실패 ($LASTEXITCODE)" }

    Push-Location $root
    try {
        foreach ($f in $a.Cfg) {
            $text = git show "HEAD:$($a.Dir)/$f"
            if ($LASTEXITCODE -ne 0) { throw "git show 실패: $f" }
            # 설치본은 운영 모드가 기본 — 전체 화면 + 스캔 입력칸 직접 입력 잠금(POP). 저장소의 설정 파일은 건드리지 않고 패키지 사본만 바꾼다.
            if ($name -eq 'Pop' -and $f -eq 'appsettings.json') {
                $joined = ($text -join "`n")
                if ($joined -match '"DevWindowed"') { $joined = $joined -replace '("DevWindowed"\s*:\s*)true', '${1}false' }
                else { $joined = $joined -replace '("PopTerminal"\s*:\s*\{)', "`${1}`n    `"DevWindowed`": false," }   # 값이 없으면 운영 값을 명시
                $text = $joined -split "`n"
            }
            [System.IO.File]::WriteAllText((Join-Path $build $f), ($text -join "`r`n") + "`r`n", (New-Object System.Text.UTF8Encoding($true)))
        }
    } finally { Pop-Location }
    foreach ($n in 'appsettings.Development.json', '*.xml', '*.staticwebassets.endpoints.json') {
        Get-ChildItem $build -File -Filter $n -ErrorAction SilentlyContinue | Remove-Item -Force
    }

    Write-Host "== $($a.Id) $Version pack =="
    vpk pack -u $a.Id -v $Version -p $build -e $a.Exe -o $rel --packTitle $a.Title -r win-x64
    if ($LASTEXITCODE -ne 0) { throw "vpk pack 실패 ($LASTEXITCODE)" }

    # 부트스트랩 — 현장 PC 에는 이 파일 하나만 준다. 서버에서 Setup 을 받아 실행하고, 서버 주소를 PC별 설정에 남긴다(이미 있으면 건드리지 않음).
    $setup = "$($a.Id)-win-Setup.exe"
    $ps = @"
`$ErrorActionPreference='Stop'
`$src='$url'; `$name='$setup'; `$dst=Join-Path `$env:TEMP `$name
Write-Host "서버에서 설치 파일을 받는 중... `$src"
if (`$src -match '^https?://') { Invoke-WebRequest -UseBasicParsing -Uri (`$src.TrimEnd('/')+'/'+`$name) -OutFile `$dst } else { Copy-Item -LiteralPath (Join-Path `$src `$name) -Destination `$dst -Force }
`$dir=Join-Path `$env:LOCALAPPDATA 'AMES\$($a.Id -replace '^AMES\.','')'; `$cfg=Join-Path `$dir 'appsettings.local.json'
if (-not (Test-Path `$cfg)) { New-Item -ItemType Directory -Force `$dir | Out-Null; (@{Update=@{Source=`$src}} | ConvertTo-Json -Depth 3) | Set-Content -Path `$cfg -Encoding UTF8 }
Write-Host '설치를 시작합니다.'; Start-Process -FilePath `$dst -Wait
"@
    $enc = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($ps))
    $cmd = "@echo off`r`nrem $($a.Title) 설치 — 서버($url)에서 설치 파일을 받아 설치합니다. 설치 뒤에는 자동으로 업데이트됩니다.`r`npowershell -NoProfile -ExecutionPolicy Bypass -EncodedCommand $enc`r`nif errorlevel 1 (echo 설치 실패 — 서버 주소·네트워크를 확인하세요. & pause)`r`n"
    [System.IO.File]::WriteAllText((Join-Path $rel "Install-$($a.Short).cmd"), $cmd, (New-Object System.Text.UTF8Encoding($false)))

    Write-Host "`n결과: $rel"
    Get-ChildItem $rel -File | ForEach-Object { Write-Host ("  {0}  ({1:N1} MB)" -f $_.Name, ($_.Length / 1MB)) }

    if ($Upload) {
        $dest = if ($App -eq 'All') { Join-Path $Upload $a.Short } else { $Upload }
        Write-Host "업로드: $dest"
        vpk upload local -o $rel --path $dest
        if ($LASTEXITCODE -ne 0) { throw "vpk upload 실패 ($LASTEXITCODE)" }
        Copy-Item (Join-Path $rel "Install-$($a.Short).cmd") $dest -Force
    }
}
Write-Host "`n완료. 서버 폴더에 위 파일을 올리고(-Upload 면 자동), 현장 PC 에는 Install-*.cmd 하나만 전달하세요."
