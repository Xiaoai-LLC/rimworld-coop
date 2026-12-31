# Starts a host and one or more guests on this PC, waits for their RESULT lines and stops them.
# -Again: when the last guest has left (-LastArgs "-coopleave=20"), it is started once more and stays.
# -Solo: only the host's game, without anybody joining, to compare the speed.
# -Far "30 0.5 20": the guests are 30 ms away in each direction, 0.5% gets lost, and the line carries 20 Mbit per second (tools/Relay).
# -Save FILE: the host opens a copy of this save instead of a new colony.
# -Mods FILE: more mods for everybody, one package ID per line, in this order between the game and RimCoop.
# -GuestMods FILE: the guests have these instead, to see how they are turned away.
# The environment variable RIMWORLD_GAME names another folder with the game, for example a copy whose Mods folder links to the workshop's, for when Steam does not run.
# {n} in the arguments of the guests is the number of the guest: 1, 2, ... The last one can get more arguments than the others.
param([int]$Seconds = 10, [int]$Port = 27100, [int]$Timeout = 100, [string]$Run = '', [int]$Guests = 1, [int]$Stagger = 0, [string[]]$LastArgs = @(),
      [string]$Game = $(if ($env:RIMWORLD_GAME) { $env:RIMWORLD_GAME } else { 'E:\SteamLibrary\steamapps\common\RimWorld' }), [string[]]$HostArgs = @(), [string[]]$GuestArgs = @(), [switch]$Windowed, [switch]$Again, [string]$Save = '', [switch]$Solo, [string]$Far = '', [string]$Mods = '', [string]$GuestMods = '')
$ErrorActionPreference = 'Stop'
$HostArgs = @($HostArgs -split ','); $GuestArgs = @($GuestArgs -split ','); $LastArgs = @($LastArgs -split ',')
$names = @(@('guest') + @(2..8 | ForEach-Object { "guest$_" }) | Select-Object -First $Guests)
$root = Split-Path $PSScriptRoot; $data = Join-Path $root ".testdata\run$Run"
$link = Join-Path $Game 'Mods\RimCoop'
if (-not (Test-Path $link)) {
    New-Item -ItemType Directory -Force (Join-Path $Game 'Mods') | Out-Null
    New-Item -ItemType Junction -Path $link -Target (Join-Path $root 'Mod') | Out-Null
}
$basic = 'brrainz.harmony','ludeon.rimworld','ludeon.rimworld.royalty','ludeon.rimworld.ideology','ludeon.rimworld.biotech','ludeon.rimworld.anomaly','ludeon.rimworld.odyssey'
function Get-Active([string]$File) { @($basic) + @(if ($File) { Get-Content -LiteralPath $File -Encoding UTF8 | ForEach-Object { $_.Trim() } | Where-Object { $_ -and $_ -notlike '#*' -and $basic -notcontains $_ } }) + @('rimcoop.core') }
$version = (Get-Content (Join-Path $Game 'Version.txt') -TotalCount 1).Trim()
function Start-Game([string]$Name, [string[]]$More) {
    $dir = Join-Path $data $Name; $config = Join-Path $dir 'Config'
    New-Item -ItemType Directory -Force $config | Out-Null
    Remove-Item (Join-Path $dir 'end.xml'), (Join-Path $dir 'result.txt'), (Join-Path $dir 'stdout.txt') -ErrorAction SilentlyContinue
    $active = Get-Active $(if ($GuestMods -and $Name -ne 'host') { $GuestMods } else { $Mods })
    $list = ($active | ForEach-Object { "    <li>$_</li>" }) -join "`n"
    $known = ($active | Where-Object { $_ -like 'ludeon.rimworld.*' } | ForEach-Object { "    <li>$_</li>" }) -join "`n"
    [IO.File]::WriteAllText((Join-Path $config 'ModsConfig.xml'), "<?xml version=`"1.0`" encoding=`"utf-8`"?>`n<ModsConfigData>`n  <version>$version</version>`n  <activeMods>`n$list`n  </activeMods>`n  <knownExpansions>`n$known`n  </knownExpansions>`n</ModsConfigData>")
    Start-Process (Join-Path $Game 'RimWorld.exe') -WorkingDirectory $Game -PassThru -WindowStyle $(if ($Windowed) { 'Normal' } else { 'Hidden' }) `
        -ArgumentList (@(if ($Windowed) { @('-coopshots','-WindowSize=1280,720',"-WindowPos=$(@{ host = '0,30'; guest = '1280,30'; guest2 = '0,750'; guest3 = '1280,750' }[$Name])") } else { '-Headless', '-WindowSize=1280,720' }) + @('-NoCrashDialog',"-savedatafolder=$dir","-cooptest=$Seconds") + $More) `
        -RedirectStandardOutput (Join-Path $dir 'stdout.txt') -RedirectStandardError (Join-Path $dir 'stderr.txt')
}
$clock = [Diagnostics.Stopwatch]::StartNew()
if ($Save) { $saves = Join-Path $data 'host\Saves'; New-Item -ItemType Directory -Force $saves | Out-Null; Copy-Item -LiteralPath $Save (Join-Path $saves 'big.rws') -Force }
$games = @(Start-Game 'host' (@($(if ($Save) { '-coopsave=big' } else { '-quicktest' }),"-coophost=$Port","-coopguests=$Guests", $(if ($Solo) { '-coopsolo' })) + @($HostArgs) | Where-Object { $_ }))
if ($Solo) { $Guests = 0; $names = @() }
$door = $Port
if ($Far) {
    $relay = Join-Path $root '.testdata\relay'; $door = $Port + 20000
    if (-not (Test-Path "$relay\Relay.exe") -or (Get-Item "$relay\Relay.dll").LastWriteTime -lt (Get-Item (Join-Path $PSScriptRoot 'Relay\Relay.cs')).LastWriteTime) { dotnet build (Join-Path $PSScriptRoot 'Relay') -c Release -o $relay -v q --nologo | Out-Null }
    $way = Start-Process "$relay\Relay.exe" -ArgumentList (@($door, $Port) + ($Far -split '[ ,]') + @(if (($Far -split '[ ,]').Count -lt 3) { 0 }) + @($Timeout)) -PassThru -WindowStyle Hidden -RedirectStandardOutput (Join-Path $data 'relay.txt')
}
# The guests keep trying until the host listens.
for ($i = 0; $i -lt $Guests; $i++) {
    if ($i -gt 0 -and $Stagger -gt 0) { Start-Sleep -Seconds $Stagger }
    $more = @($GuestArgs) + @(if ($i -eq $Guests - 1) { $LastArgs }) | Where-Object { $_ } | ForEach-Object { $_ -replace '\{n\}', ($i + 1) }
    $games += Start-Game $names[$i] (@("-coopjoin=127.0.0.1:$door") + @($more))
}
$all = @('host') + $names
try {
    while ($clock.Elapsed.TotalSeconds -lt $Timeout -and @($games | Where-Object { -not $_.HasExited }).Count -gt 0) {
        Start-Sleep -Milliseconds 400
        if ($Again -and $games[-1].HasExited) { $Again = $false; "the last guest left after {0:N0}s and joins again" -f $clock.Elapsed.TotalSeconds; $games += Start-Game $names[-1] (@("-coopjoin=127.0.0.1:$door") + @(@($GuestArgs) | Where-Object { $_ } | ForEach-Object { $_ -replace '\{n\}', $Guests })) }
        # A broken start would only be waited for until the time limit.
        $broken = $all | Where-Object { Test-Path "$data\$_\stdout.txt" } | Where-Object { Select-String -Quiet -Path "$data\$_\stdout.txt" -Pattern 'frame failed|\[RimCoop\] RESULT FAIL' }
        if ($broken -and -not $until) { $until = $clock.Elapsed.TotalSeconds + 6 }
        if ($until -and $clock.Elapsed.TotalSeconds -gt $until) { break }
    }
} finally {
    if ($way -and -not $way.HasExited) { Stop-Process -Id $way.Id -Force -Confirm:$false }
    foreach ($p in $games) { if ($p -and -not $p.HasExited) { "stopped $($p.Id) after the time limit"; Stop-Process -Id $p.Id -Force -Confirm:$false } }
}
"finished in {0:N0}s" -f $clock.Elapsed.TotalSeconds
foreach ($n in $all) {
    $f = Join-Path $data "$n\stdout.txt"; if (-not (Test-Path $f)) { continue }
    "=== $n"; Select-String -Path $f -Pattern '\[RimCoop\]|^\s+(host|guest): |RESULT|^  (saved form|orders|applying|details|error|frames|parts sent)' | ForEach-Object { $_.Line }
    $result = Join-Path $data "$n\result.txt"
    if (-not (Select-String -Quiet -Path $f -Pattern '\[RimCoop\] RESULT')) { if (Test-Path $result) { "  (from the file) [RimCoop]"; Get-Content -Encoding UTF8 $result } else { "RESULT FAIL $n ended without a result" } }
    $errors = @(Select-String -Path $f -Pattern '\s(ERROR|ERR|FATAL|EXCEPTION)\s')
    "errors in log: $($errors.Count)"; $errors | Select-Object -First 6 | ForEach-Object { '  ' + $_.Line.Substring(0, [Math]::Min(300, $_.Line.Length)) }
}
foreach ($n in $names) { if ((Test-Path "$data\host\end.xml") -and (Test-Path "$data\$n\end.xml")) { "=== every object of $n"; python (Join-Path $PSScriptRoot 'compare.py') $data $n } }
