param(
    [string]$GamePackage = 'D:\MaiMaiDX\SDEZ\Package',
    [int]$TimeoutSeconds = 240,
    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$modsDir = Join-Path $GamePackage 'Mods'
$inject = Join-Path $GamePackage 'inject.exe'
$logPath = Join-Path $GamePackage 'MelonLoader\Latest.log'
$benchDst = Join-Path $modsDir 'SinmaiDualSide.Bench.dll'
$modDst = Join-Path $modsDir 'SinmaiDualSide.dll'

function Read-SharedText([string]$path) {
    $fs = New-Object System.IO.FileStream($path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
    try {
        $sr = New-Object System.IO.StreamReader($fs, [System.Text.Encoding]::UTF8)
        try { return $sr.ReadToEnd() } finally { $sr.Dispose() }
    } finally { $fs.Dispose() }
}

function Stop-GameProcesses {
    foreach ($name in @('Sinmai', 'amdaemon')) {
        $procs = Get-Process -Name $name -ErrorAction SilentlyContinue
        if ($procs) {
            $procs | Stop-Process -Force -ErrorAction SilentlyContinue
        }
    }
    Start-Sleep -Seconds 2
}

if (-not (Test-Path -LiteralPath $inject)) {
    throw "Cannot find $inject"
}

Stop-GameProcesses

if (-not $SkipBuild) {
    Write-Host '[bench] Building SinmaiDualSide + SinmaiDualSide.Bench (Release x64)...'
    dotnet build (Join-Path $repoRoot 'SinmaiDualSide\SinmaiDualSide.csproj') -c Release -p:Platform=x64 -v minimal
    if ($LASTEXITCODE -ne 0) { throw 'SinmaiDualSide build failed' }
    dotnet build (Join-Path $repoRoot 'SinmaiDualSide.Bench\SinmaiDualSide.Bench.csproj') -c Release -p:Platform=x64 -v minimal
    if ($LASTEXITCODE -ne 0) { throw 'SinmaiDualSide.Bench build failed' }
}

Copy-Item (Join-Path $repoRoot 'Build\SinmaiDualSide.dll') $modDst -Force
Copy-Item (Join-Path $repoRoot 'Build\Bench\SinmaiDualSide.Bench.dll') $benchDst -Force

$prevLogWrite = if (Test-Path $logPath) { (Get-Item $logPath).LastWriteTimeUtc } else { [DateTime]::MinValue }
$done = $false
$timedOut = $false

try {
    Write-Host '[bench] Launching amdaemon + sinmai (hidden)...'
    Start-Process -FilePath $inject `
        -ArgumentList '-d', '-k', 'mai2hook.dll', 'amdaemon.exe', '-f', '-c', 'config_common.json', 'config_server.json', 'config_client.json', 'config_hook.json' `
        -WorkingDirectory $GamePackage -WindowStyle Hidden
    Start-Sleep -Seconds 8

    Start-Process -FilePath $inject `
        -ArgumentList '-d', '-k', 'mai2hook.dll', 'sinmai', '-screen-fullscreen', '0', '-popupwindow', '-screen-width', '2160', '-screen-height', '1920', '-silent-crashes' `
        -WorkingDirectory $GamePackage -WindowStyle Hidden

    $launchAt = Get-Date
    $deadline = $launchAt.AddSeconds($TimeoutSeconds)
    $lastStage = ''
    $missingCount = 0
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 2
        if (Test-Path $logPath) {
            $fi = Get-Item $logPath
            if ($fi.LastWriteTimeUtc -gt $prevLogWrite) {
                $content = Read-SharedText $logPath
                $stageMatches = [regex]::Matches($content, '\[Bench\] Stage -> [^\r\n]+')
                if ($stageMatches.Count -gt 0) {
                    $latest = $stageMatches[$stageMatches.Count - 1].Value
                    if ($latest -ne $lastStage) {
                        $lastStage = $latest
                        Write-Host "  $latest"
                    }
                }
                if ($content -match '\[SinmaiDualSide(\.Bench)?\].*Exception') {
                    Write-Warning '[bench] Mod threw an exception; aborting'
                    break
                }
                if ($content -match '\[Bench\] DONE') {
                    $done = $true
                    Start-Sleep -Seconds 2
                    break
                }
                if ($content -match '\[Bench\] TIMEOUT') {
                    $timedOut = $true
                    Start-Sleep -Seconds 2
                    break
                }
            }
        }
        $alive = Get-Process -Name Sinmai -ErrorAction SilentlyContinue
        if (-not $alive) {
            $missingCount++
            if ($missingCount -ge 3 -and ((Get-Date) - $launchAt).TotalSeconds -gt 20) {
                Write-Warning "[bench] Sinmai exited unexpectedly after $([int]((Get-Date) - $launchAt).TotalSeconds)s"
                break
            }
        } else {
            $missingCount = 0
        }
    }
    if (-not $done -and -not $timedOut -and ((Get-Date) -ge $deadline)) { $timedOut = $true }
}
finally {
    Stop-GameProcesses
    if (Test-Path $benchDst) { Remove-Item $benchDst -Force -ErrorAction SilentlyContinue }
}

Write-Host ''
Write-Host '================ DUAL-SIDE BENCH REPORT ================'
Write-Host ("Status: " + $(if ($done) { 'DONE' } elseif ($timedOut) { 'TIMEOUT' } else { 'EXITED EARLY' }))

if (-not (Test-Path $logPath)) {
    Write-Warning 'Latest.log missing'
    exit 1
}

$lines = [IO.File]::ReadAllLines($logPath)
$inGameFrames = New-Object System.Collections.Generic.List[object]
$curFrame = $null

foreach ($l in $lines) {
    if ($l -match '\[Probe\] frame=([0-9.]+)ms tracked=([0-9.]+)ms unity/other=([0-9.]+)ms gc=\+(\d+)/\+(\d+) active=(\S+) 1P=(\S+) 2P=(\S+)') {
        $curFrame = [PSCustomObject]@{
            FrameMs   = [double]$Matches[1]
            TrackedMs = [double]$Matches[2]
            OtherMs   = [double]$Matches[3]
            Gc0       = [int]$Matches[4]
            Gc2       = [int]$Matches[5]
            Active    = $Matches[6]
            P1        = $Matches[7]
            P2        = $Matches[8]
            Children  = New-Object System.Collections.Generic.List[string]
        }
        if ($curFrame.P1 -eq 'Game' -or $curFrame.P2 -eq 'Game') {
            $inGameFrames.Add($curFrame)
        }
    } elseif ($curFrame -ne $null -and $l -match '^\s{2}(\S+): ([0-9.]+)ms \(self ([0-9.]+)ms\) x(\d+)') {
        $curFrame.Children.Add("$($Matches[1])=$($Matches[2])ms(self=$($Matches[3])ms,x$($Matches[4]))")
    } else {
        $curFrame = $null
    }
}

Write-Host "Frames >=16ms while at least one side is in Game: $($inGameFrames.Count)"
$over25 = ($inGameFrames | Where-Object { $_.FrameMs -ge 25 }).Count
$over50 = ($inGameFrames | Where-Object { $_.FrameMs -ge 50 }).Count
$over100 = ($inGameFrames | Where-Object { $_.FrameMs -ge 100 }).Count
Write-Host "  >=25ms: $over25 | >=50ms: $over50 | >=100ms: $over100"

function Summarize-Category($title, $filterScript) {
    $matched = @($inGameFrames | Where-Object $filterScript)
    if ($matched.Count -eq 0) {
        Write-Host ("  {0,-24}: 0 frames >=16ms" -f $title)
        return
    }
    $max = ($matched | Measure-Object -Property FrameMs -Maximum).Maximum
    $avg = ($matched | Measure-Object -Property FrameMs -Average).Average
    $worst = $matched | Sort-Object FrameMs -Descending | Select-Object -First 1
    $top = ($worst.Children | Select-Object -First 4) -join '; '
    Write-Host ("  {0,-24}: count={1,2} max={2,6:0.0}ms avg={3,5:0.0}ms | {4}" -f $title, $matched.Count, $max, $avg, $top)
}

Write-Host ''
Write-Host 'By category (while other side is playing):'
Summarize-Category 'MusicSelectProcess' { ($_.Children -join ' ') -match 'MusicSelectProcess\.OnStart=' }
Summarize-Category 'GameProcess'        { ($_.Children -join ' ') -match 'GameProcess\.OnStart=' }
Summarize-Category 'ResultProcess'      { ($_.Children -join ' ') -match 'ResultProcess\.OnStart=' }
Summarize-Category 'TrackStartProcess'  { ($_.Children -join ' ') -match 'TrackStartProcess\.OnStart=' }
Summarize-Category 'MenuChainList'      { ($_.Children -join ' ') -match 'MenuChainList\.Deploy=' }
Summarize-Category 'CategorySort'       { ($_.Children -join ' ') -match 'OnSortChange=' }
Summarize-Category 'Scroll/LoadCue'     { ($_.Children -join ' ') -match 'DeployMusicList=|LoadCueSheet=' -and (($_.Children -join ' ') -notmatch 'OnStart=') }
Summarize-Category 'UnityOtherOnly'     { $_.TrackedMs -lt 1.0 }

Write-Host ''
Write-Host 'Key DualSide / Bench summary lines:'
foreach ($l in $lines) {
    if ($l -match '\[DualSide\] (NativeAudioBridge|CRI server|PreparedCards|PreparedGamePool|SongListCache|StagedStart|DeferredDestroy|.*stall=|.*song:|Parted|Rejoined|United|AsyncCueSheet|MusicClock:)|\[Bench\] (Stage|TIMEOUT|DONE|REJOIN VERIFIED|API VERIFIED|SECOND SPLIT VERIFIED|Holding E5)|Exception|\[DualSide\] .*failed') {
        Write-Host "  $l"
    }
}

if (-not $done) { exit 2 }