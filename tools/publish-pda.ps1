[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repo 'src/05_Pda/AMES.Pda/AMES.Pda.csproj'
$releaseDir = Join-Path $repo 'publish/AMES.Pda'
$buildDir = Join-Path $releaseDir '.build'
[IO.Directory]::CreateDirectory($buildDir) | Out-Null

$lockPath = Join-Path $releaseDir '.publish-lock'
$lock = [IO.File]::Open($lockPath, 'OpenOrCreate', 'Write', 'None')
try {
    $latestPatch = -1
    foreach ($apk in Get-ChildItem -LiteralPath $releaseDir -Filter 'EOS-PDA-1.0.*.apk' -File) {
        if ($apk.Name -match '^EOS-PDA-1\.0\.(\d+)\.apk$') {
            $latestPatch = [Math]::Max($latestPatch, [int]$Matches[1])
        }
    }

    $patch = $latestPatch + 1
    $versionName = "1.0.$patch"
    $versionCode = 1000000 + $patch
    & dotnet publish $project -f net10.0-android -c Release -r android-arm64 `
        -p:AndroidPackageFormats=apk "-p:ApplicationDisplayVersion=$versionName" `
        "-p:ApplicationVersion=$versionCode" -o $buildDir --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "PDA publish failed (exit $LASTEXITCODE)." }

    $signedApk = Join-Path $buildDir 'com.seyon.ames.pda-Signed.apk'
    $releaseApk = Join-Path $releaseDir "EOS-PDA-$versionName.apk"
    $stagedApk = Join-Path $buildDir 'EOS-PDA.pending.apk'
    Copy-Item -LiteralPath $signedApk -Destination $stagedApk -Force
    [IO.File]::Move($stagedApk, $releaseApk)
    Get-Item -LiteralPath $releaseApk
}
finally {
    $lock.Dispose()
}
