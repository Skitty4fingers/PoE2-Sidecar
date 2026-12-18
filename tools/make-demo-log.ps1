param([string]$Out)
# Writes a made-up Client.txt (no real player data) for the website screenshots in docs/img.
# Usage: ./tools/make-demo-log.ps1 -Out demo/Path` of` Exile` 2/logs/Client.txt
# then:  PoE2Sidecar.exe --data <empty folder with settings.json pointing LogPath at it> --snapshot <out> --no-game
$rng = [System.Random]::new(7)
$maps = @(
  @{Id='MapExcavation'; Name='Digsite';      dal=1.0; sjc=1.9},
  @{Id='MapWillow';     Name='Willow';       dal=1.4; sjc=1.5},
  @{Id='MapMezzanine';  Name='Mezzanine';    dal=2.5; sjc=2.6},
  @{Id='MapPenitentiary';Name='Penitentiary';dal=2.3; sjc=1.2},
  @{Id='MapBastille';   Name='Bastille';     dal=1.9; sjc=2.0},
  @{Id='MapRiverhold';  Name='Riverhold';    dal=3.1; sjc=3.0}
)
$conn = @{ dal=29; sjc=44; wdc=70 }
$lines = [System.Collections.Generic.List[string]]::new()
$pid0 = 20000
$start = (Get-Date).Date.AddDays(-6).AddHours(18) # inside the default 7-day trend window
function L([datetime]$t, [int]$p, [string]$msg) { "{0:yyyy/MM/dd HH:mm:ss} {1} {2:x8} [INFO Client {3}] {4}" -f $t, $rng.Next(1000000,99999999), $rng.Next(), $p, $msg }
for ($day = 0; $day -lt 6; $day++) {
  foreach ($gw in @('dal','sjc')) {
    $p = $pid0; $pid0++
    $t = $start.AddDays($day).AddHours($(if ($gw -eq 'dal') { 0 } else { 3 }))
    $lines.Add(("{0:yyyy/MM/dd HH:mm:ss} ***** LOG FILE OPENING *****" -f $t))
    $lines.Add((L $t $p '[HTTP2] User agent: PoE poe2_production/tags/4.1.0e Windows x64'))
    $t = $t.AddSeconds(5); $lines.Add((L $t $p ("Connected to {0}01.login.pathofexile2.com in {1}ms." -f $gw, ($conn[$gw] - 15))))
    for ($run = 0; $run -lt 6; $run++) {
      $m = $maps[($run + $day) % $maps.Count]
      $t = $t.AddMinutes(4 + $rng.Next(0, 4))
      $ip = "10.{0}.{1}.{2}" -f $(if ($gw -eq 'dal') { 20 } else { 40 }), $rng.Next(1,250), $rng.Next(1,250)
      $lines.Add((L $t $p "Connecting to instance server at ${ip}:21360"))
      $lines.Add((L $t $p ("Connect time to instance server was {0}ms" -f ($conn[$gw] + $rng.Next(-4, 5)))))
      $lines.Add((L $t $p ("Generating level 79 area `"{0}`" with seed {1}" -f $m.Id, $rng.Next())))
      $load = $m[$gw] * (0.9 + $rng.NextDouble() * 0.2)
      $lines.Add((L $t.AddSeconds(2) $p ("[LOADING SCREEN] ({0}) Duration = {1:0.000000} seconds" -f $m.Name, $load)))
      if ($gw -eq 'sjc' -and $m.Name -eq 'Riverhold' -and $day % 2 -eq 0) {
        $lines.Add((L $t.AddMinutes(2) $p 'Abnormal disconnect: An unexpected disconnection occurred.'))
      }
    }
    $t = $t.AddMinutes(5); $lines.Add((L $t $p 'Closing game gracefully'))
  }
}
# One session on a third gateway, to show the "not enough data" note.
$p = $pid0; $pid0++; $t = (Get-Date).Date.AddDays(-1).AddHours(23)
$lines.Add(("{0:yyyy/MM/dd HH:mm:ss} ***** LOG FILE OPENING *****" -f $t))
$lines.Add((L $t $p '[HTTP2] User agent: PoE poe2_production/tags/4.1.0e Windows x64'))
$lines.Add((L $t $p 'Connected to wdc01.login.pathofexile2.com in 55ms.'))
$t = $t.AddMinutes(3)
$lines.Add((L $t $p 'Connecting to instance server at 10.60.1.1:21360'))
$lines.Add((L $t $p 'Connect time to instance server was 71ms'))
$lines.Add((L $t $p 'Generating level 79 area "MapExcavation" with seed 5'))
$lines.Add((L $t.AddSeconds(2) $p '[LOADING SCREEN] (Digsite) Duration = 2.400000 seconds'))
$lines.Add((L $t.AddMinutes(8) $p 'Closing game gracefully'))
New-Item -ItemType Directory -Force (Split-Path $Out) | Out-Null
[System.IO.File]::WriteAllLines($Out, $lines)
"wrote $($lines.Count) lines"

