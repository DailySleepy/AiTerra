# One-command same-PC multiplayer for Ai terra (Windows): 1 dedicated server + N AI clients (+ optionally your own window).
# Keep this file ASCII-only: Windows PowerShell 5.1 reads BOM-less scripts as GBK.
#
# Quick start (PowerShell, from anywhere):
#   & "<ModSources>\AiTerra\tools\mp\start-mp.ps1"                      server + 2 AI clients, new world "AiTerraWorld"
#   & "<ModSources>\AiTerra\tools\mp\start-mp.ps1" -Human               ... plus a window for you (AI off in that window)
#   & "<ModSources>\AiTerra\tools\mp\start-mp.ps1" -World "D:\...\Worlds\My.wld" -Human -HumanPlayer "D:\...\Players\Me.plr"
#                                                                        use an existing world file in place + your own character
#   & "<ModSources>\AiTerra\tools\mp\start-mp.ps1" -Status              who is running, HTTP ports
#   & "<ModSources>\AiTerra\tools\mp\start-mp.ps1" -Save                save the world now
#   & "<ModSources>\AiTerra\tools\mp\start-mp.ps1" -Stop                save the world, AI clients save + quit, stop the server
#
# What it does:
#   - Every game process gets its own save folder under -Root (Server, AI1, AI2, ..., Human), so they never fight over
#     files. The mods enabled in -SourceDir (your normal tModLoader folder) are copied into each one, with AiTerra enabled.
#   - AI client k listens on HTTP port HttpBase+k-1 (17878, 17879, ...) via AITERRA_HTTP_PORT, has "AI client" (AiClient)
#     switched on, and joins the server automatically. Its character file is <Root>\AIk\Players\ai<k>.plr; if it does not
#     exist the mod creates a new classic character named after -AiNames (AITERRA_NEW_PLAYER). Pass -AiPlayers with
#     full .plr paths (index-aligned with -AiNames) to make an AI use an existing character instead; that file is then
#     used in place and its own progress is what gets saved.
#   - Your window (-Human) has AiClient off. It uses -HumanPlayer (path to one of your .plr files) or creates -HumanName.
#     Add -HumanUseSourceDir to run your window directly against -SourceDir (your normal Players/Worlds/config) instead of
#     <Root>\Human, so returning to the main menu shows your normal characters instead of an empty/migrated Players folder.
#   - AI windows are muted (sound/music/ambient 0) unless -KeepSound.
#   - The mod's old TCP bot bridge stays off (it only opens when AITERRA_BOT_PORT is set); pass -BotBase 7781 to open it
#     on 7781, 7782, ... for each client.
#   - The server creates the world if <Root>\Server\Worlds\<World>.wld is missing (size/difficulty/seed below), saves it
#     every 10 minutes while someone is online, and on -Save / -Stop.
#   - -World may also be a full path to an existing .wld (with a path separator or a .wld suffix). Then that file is
#     used in place: nothing is copied into <Root>\Server\Worlds, and the server saves/backs up right next to it.
param(
	[switch]$Stop,
	[switch]$Save,
	[switch]$Status,
	[switch]$Force,                      # -Stop: also kill your own window (-Human) without saving your character
	[string]$Root = "",                  # default: <Documents>\My Games\Terraria\AiTerra-MP
	[string]$SourceDir = "",             # default: <Documents>\My Games\Terraria\tModLoader (mods are copied from its Mods folder)
	[string]$TmlDir = "",                # tModLoader install folder; empty = find it through Steam
	[string]$World = "AiTerraWorld",
	[ValidateRange(1, 3)][int]$WorldSize = 2,      # new world only: 1 small, 2 medium, 3 large
	[ValidateRange(0, 3)][int]$Difficulty = 0,     # new world only: 0 classic, 1 expert, 2 master, 3 journey
	[string]$Seed = "",                  # new world only
	[ValidateRange(1, 4)][int]$AiCount = 2,
	[string[]]$AiNames = @("AI-1", "AI-2", "AI-3", "AI-4"),
	[string[]]$AiPlayers = @(),          # optional: per-AI path to an existing .plr (index-aligned with AiNames).
	                                     # empty entry = <Root>\AIk\Players\ai<k>.plr, created if missing
	[switch]$Human,
	[string]$HumanName = "Player",
	[string]$HumanPlayer = "",           # full path of an existing .plr to play with (e.g. from <SourceDir>\Players)
	[switch]$HumanUseSourceDir,          # -Human: use -SourceDir as the save folder instead of <Root>\Human
	[int]$ServerPort = 7777,
	[int]$HttpBase = 17878,
	[int]$BotBase = 0,                   # >0 = also open the old TCP bot bridge (AITERRA_BOT_PORT) on BotBase+k; 0 = off
	[switch]$KeepSound,
	[int]$JoinTimeout = 240              # seconds to wait for the AI clients to be in the world
)
$ErrorActionPreference = "Stop"
$docs = [Environment]::GetFolderPath("MyDocuments")
if (-not $Root) { $Root = Join-Path $docs "My Games\Terraria\AiTerra-MP" }
if (-not $SourceDir) { $SourceDir = Join-Path $docs "My Games\Terraria\tModLoader" }
$Root = [IO.Path]::GetFullPath($Root)
$SourceDir = [IO.Path]::GetFullPath($SourceDir)
$srv = Join-Path $Root "Server"
$lastFile = Join-Path $Root "mp-last.json"
$utf8 = New-Object Text.UTF8Encoding $false
$marker = "-aiterramp"

function Find-TmlDir {
	$steam = $null
	try { $steam = (Get-ItemProperty "HKCU:\Software\Valve\Steam" -ErrorAction Stop).SteamPath } catch { }
	if (-not $steam) { return $null }
	$libs = @($steam)
	$vdf = Join-Path $steam "steamapps\libraryfolders.vdf"
	if (Test-Path $vdf) {
		foreach ($m in [regex]::Matches((Get-Content $vdf -Raw), '"path"\s+"([^"]+)"')) { $libs += ($m.Groups[1].Value -replace '\\\\', '\') }
	}
	foreach ($lib in $libs) {
		$d = Join-Path $lib "steamapps\common\tModLoader"
		if (Test-Path (Join-Path $d "tModLoader.dll")) { return $d }
	}
	return $null
}
function Listening($port) { [bool](Get-NetTCPConnection -State Listen -LocalPort $port -ErrorAction SilentlyContinue) }
function Start-DetachedProcess([string]$FilePath, [string]$WorkingDirectory, [string[]]$ArgumentList) {
	if (-not ([System.Management.Automation.PSTypeName]'AiTerraMpNative').Type) {
		Add-Type -TypeDefinition @"
using System;
using System.Text;
using System.Runtime.InteropServices;

public static class AiTerraMpNative {
	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	public struct STARTUPINFO {
		public int cb;
		public string lpReserved;
		public string lpDesktop;
		public string lpTitle;
		public int dwX;
		public int dwY;
		public int dwXSize;
		public int dwYSize;
		public int dwXCountChars;
		public int dwYCountChars;
		public int dwFillAttribute;
		public int dwFlags;
		public short wShowWindow;
		public short cbReserved2;
		public IntPtr lpReserved2;
		public IntPtr hStdInput;
		public IntPtr hStdOutput;
		public IntPtr hStdError;
	}

	[StructLayout(LayoutKind.Sequential)]
	public struct PROCESS_INFORMATION {
		public IntPtr hProcess;
		public IntPtr hThread;
		public int dwProcessId;
		public int dwThreadId;
	}

	[DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
	public static extern bool CreateProcessW(
		string lpApplicationName,
		StringBuilder lpCommandLine,
		IntPtr lpProcessAttributes,
		IntPtr lpThreadAttributes,
		bool bInheritHandles,
		uint dwCreationFlags,
		IntPtr lpEnvironment,
		string lpCurrentDirectory,
		ref STARTUPINFO lpStartupInfo,
		out PROCESS_INFORMATION lpProcessInformation);

	[DllImport("kernel32.dll", SetLastError = true)]
	public static extern bool CloseHandle(IntPtr hObject);
}
"@
	}
	$cmd = "`"$FilePath`""
	if ($ArgumentList -and $ArgumentList.Count) { $cmd += " " + ($ArgumentList -join " ") }
	$sb = New-Object Text.StringBuilder $cmd
	$si = New-Object AiTerraMpNative+STARTUPINFO
	$si.cb = [Runtime.InteropServices.Marshal]::SizeOf($si)
	$pi = New-Object AiTerraMpNative+PROCESS_INFORMATION
	# CREATE_BREAKAWAY_FROM_JOB (0x01000000) | CREATE_NEW_PROCESS_GROUP (0x00000200) | CREATE_NEW_CONSOLE (0x00000010)
	$flags = [uint32]0x01000210
	$ok = [AiTerraMpNative]::CreateProcessW($FilePath, $sb, [IntPtr]::Zero, [IntPtr]::Zero, $false, $flags, [IntPtr]::Zero, $WorkingDirectory, [ref]$si, [ref]$pi)
	if (-not $ok) {
		$err = [Runtime.InteropServices.Marshal]::GetLastWin32Error()
		if ($err -eq 5) {
			Write-Host "WARNING: job breakaway denied (err 5), falling back to Start-Process (processes may exit when the caller shell exits)"
			return Start-Process $FilePath -WorkingDirectory $WorkingDirectory -PassThru -ArgumentList $ArgumentList
		}
		throw "CreateProcessW failed (err $err) starting $FilePath"
	}
	try {
		return [Diagnostics.Process]::GetProcessById($pi.dwProcessId)
	} finally {
		if ($pi.hThread -ne [IntPtr]::Zero) { [AiTerraMpNative]::CloseHandle($pi.hThread) | Out-Null }
		if ($pi.hProcess -ne [IntPtr]::Zero) { [AiTerraMpNative]::CloseHandle($pi.hProcess) | Out-Null }
	}
}
# our processes: dotnet running tModLoader.dll with the marker and a save folder under $Root (or $SourceDir for -HumanUseSourceDir)
function IsHumanProc($p) {
	$p.CommandLine -match ([regex]::Escape($marker) + '\s+human(\s|$)') -or $p.CommandLine -like "*$(Join-Path $Root 'Human')*"
}
function MpProcs {
	Get-CimInstance Win32_Process -Filter "Name='dotnet.exe'" |
		Where-Object {
			$_.CommandLine -match [regex]::Escape($marker) -and (
				$_.CommandLine -like "*$Root*" -or
				($_.CommandLine -match ([regex]::Escape($marker) + '\s+human(\s|$)') -and $_.CommandLine -like "*$SourceDir*")
			)
		}
}
function ReadLast { if (Test-Path $lastFile) { [IO.File]::ReadAllText($lastFile, [Text.Encoding]::UTF8) | ConvertFrom-Json } else { $null } }

function SaveWorld {
	if (-not (MpProcs | Where-Object { $_.CommandLine -match " -server" })) { "no server running"; return }
	$done = Join-Path $srv "tb_save.done"
	Remove-Item $done -ErrorAction SilentlyContinue
	[IO.File]::WriteAllText((Join-Path $srv "tb_save.request"), "save", $utf8)
	for ($i = 0; $i -lt 60; $i++) {
		Start-Sleep -Seconds 1
		if (Test-Path $done) { "world saved: $([IO.File]::ReadAllText($done, [Text.Encoding]::UTF8))"; return }
	}
	"save: no answer in 60 s (world NOT confirmed saved)"
}

# ---- -Status / -Save / -Stop ------------------------------------------------------------------------------------------
if ($Status) {
	$procs = @(MpProcs)
	if (-not $procs.Count) { "nothing running under $Root"; return }
	foreach ($p in $procs) {
		$kind = if ($p.CommandLine -match " -server") { "server" }
			elseif (IsHumanProc $p) { "Human" }
			elseif ($p.CommandLine -match '-tmlsavedirectory\s+"?([^"]+)"?') { Split-Path $Matches[1] -Leaf }
			else { "client" }
		"pid $($p.ProcessId)  $kind"
	}
	$last = ReadLast
	if ($last) {
		"server: 127.0.0.1:$($last.ServerPort)  world: $($last.World)"
		foreach ($a in $last.Ai) {
			$state = if (Listening ([int]$a.Http)) { "listening" } else { "not listening" }
			"$($a.Dir): http://127.0.0.1:$($a.Http)  ($state)  character: $($a.Name)"
		}
	}
	return
}
if ($Save) { SaveWorld | Out-Host; return }
if ($Stop) {
	$last = ReadLast
	# NOTE: do not name this $human - PowerShell variable names are case-insensitive, so it would
	# collide with the [switch]$Human parameter above and throw "cannot convert Win32_Process to SwitchParameter".
	$humanWin = MpProcs | Where-Object { IsHumanProc $_ } | Select-Object -First 1
	if ($humanWin -and -not $Force) {
		"your own window (pid $($humanWin.ProcessId)) is still open: save & quit in that window first, then run -Stop again."
		"(-Stop -Force kills it WITHOUT saving your character)"
		return
	}
	SaveWorld | Out-Host
	if ($last) {
		foreach ($a in $last.Ai) {
			if (Listening ([int]$a.Http)) {
				try { Invoke-WebRequest -UseBasicParsing -Method Post -Uri "http://127.0.0.1:$($a.Http)/quit" -Body "{}" -TimeoutSec 5 | Out-Null; "$($a.Dir): quit sent (saves its character)" } catch { }
			}
		}
	}
	for ($i = 0; $i -lt 30; $i++) { Start-Sleep -Seconds 1; if (-not (MpProcs | Where-Object { $_.CommandLine -notmatch " -server" })) { break } }
	MpProcs | ForEach-Object { Stop-Process -Id $_.ProcessId -Force; "stopped pid $($_.ProcessId)" }
	return
}

# ---- start -------------------------------------------------------------------------------------------------------------
if (-not $TmlDir) { $TmlDir = Find-TmlDir }
if (-not $TmlDir -or -not (Test-Path (Join-Path $TmlDir "tModLoader.dll"))) {
	throw "tModLoader not found through Steam. Pass its install folder: -TmlDir '<Steam library>\steamapps\common\tModLoader'"
}
$dotnet = Join-Path $TmlDir "dotnet\dotnet.exe"
if (-not (Test-Path $dotnet)) { $dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source }
if (-not $dotnet) { throw "no dotnet found (tModLoader normally ships one in $TmlDir\dotnet; start tModLoader once from Steam)" }
if (-not (Test-Path (Join-Path $SourceDir "Mods\enabled.json"))) {
	throw "$SourceDir\Mods\enabled.json not found. Start tModLoader once and enable Ai terra, or pass -SourceDir <your tModLoader save folder>."
}
if ($AiNames.Count -lt $AiCount) { throw "-AiNames has $($AiNames.Count) names but -AiCount is $AiCount" }
if ($HumanPlayer -and -not (Test-Path $HumanPlayer)) { throw "-HumanPlayer file not found: $HumanPlayer" }
if ($Human -and $HumanUseSourceDir) {
	$srcMcCheck = Join-Path $SourceDir "ModConfigs\AiTerra_Config.json"
	if ((Test-Path $srcMcCheck) -and ([IO.File]::ReadAllText($srcMcCheck, [Text.Encoding]::UTF8) -match '"AiClient"\s*:\s*true')) {
		throw "$srcMcCheck has AiClient=true. Turn off AiClient in your normal tModLoader config (or omit -HumanUseSourceDir) so your Human window is not controlled by AI."
	}
}

$running = @(MpProcs)
if ($running.Count) { "already running under $Root (use -Stop first or -Status):"; $running | ForEach-Object { "  pid $($_.ProcessId)" }; return }
$ports = @($ServerPort)
function BotPort($i) { if ($BotBase -gt 0) { $BotBase + $i } else { 0 } }
for ($k = 1; $k -le $AiCount; $k++) { $ports += @(($HttpBase + $k - 1), (BotPort ($k - 1))) }
if ($Human) { $ports += @(($HttpBase + $AiCount), (BotPort $AiCount)) }
$ports = @($ports | Where-Object { $_ -gt 0 })
foreach ($p in $ports) { if (Listening $p) { throw "port $p is already in use (another game or program). Pick other ports: -ServerPort / -HttpBase / -BotBase" } }

# mods: copy the enabled list and the local .tmod files (Workshop mods are found from any save folder)
$srcMods = Join-Path $SourceDir "Mods"
$enabled = @([regex]::Matches([IO.File]::ReadAllText((Join-Path $srcMods "enabled.json")), '"([^"]+)"') | ForEach-Object { $_.Groups[1].Value })
$srcHasAiTerra = $enabled -contains "AiTerra"
if (-not $srcHasAiTerra) {
	$enabled += "AiTerra"
	if ($Human -and $HumanUseSourceDir) { "WARNING: AiTerra is not enabled in $srcMods\enabled.json - your Human window may not match the server's mod list until you enable it" }
}
if (-not (Test-Path (Join-Path $srcMods "AiTerra.tmod"))) { "note: no AiTerra.tmod in $srcMods - assuming Ai terra is installed from the Steam Workshop" }
function PrepareDir($dir, [bool]$aiClient, [bool]$mute) {
	foreach ($sub in "Mods", "ModConfigs", "Players", "Worlds") { New-Item -ItemType Directory -Force (Join-Path $dir $sub) | Out-Null }
	$list = "[`r`n" + (($enabled | ForEach-Object { "  `"$_`"" }) -join ",`r`n") + "`r`n]"
	[IO.File]::WriteAllText((Join-Path $dir "Mods\enabled.json"), $list, $utf8)
	foreach ($m in $enabled) {
		$t = Join-Path $srcMods "$m.tmod"
		if (Test-Path $t) { Copy-Item $t (Join-Path $dir "Mods\$m.tmod") -Force }
	}
	# game settings (language, controls): copy yours once, then mute AI windows and suppress blocking mod-update popups
	$cfg = Join-Path $dir "config.json"
	if (-not (Test-Path $cfg) -and (Test-Path (Join-Path $SourceDir "config.json"))) { Copy-Item (Join-Path $SourceDir "config.json") $cfg }
	if (Test-Path $cfg) {
		$t = [IO.File]::ReadAllText($cfg, [Text.Encoding]::UTF8)
		if ($mute) {
			$t = [regex]::Replace($t, '"(VolumeSound|VolumeAmbient|VolumeMusic)"\s*:\s*[0-9.eE+-]+', '"$1": 0.0')
		}
		if ($t -match '"ShowNewUpdatedModsInfo"\s*:') { $t = [regex]::Replace($t, '"ShowNewUpdatedModsInfo"\s*:\s*(true|false)', '"ShowNewUpdatedModsInfo": false') }
		else { $t = ([regex]'^\s*\{').Replace($t, "{`r`n  `"ShowNewUpdatedModsInfo`": false,", 1) }
		[IO.File]::WriteAllText($cfg, $t, $utf8)
	}
	else { [IO.File]::WriteAllText($cfg, "{`r`n  `"ShowNewUpdatedModsInfo`": false`r`n}", $utf8) }
	# Ai terra settings: start from yours, then set AiClient for this window
	$mc = Join-Path $dir "ModConfigs\AiTerra_Config.json"
	$srcMc = Join-Path $SourceDir "ModConfigs\AiTerra_Config.json"
	if (-not (Test-Path $mc) -and (Test-Path $srcMc)) { Copy-Item $srcMc $mc }
	$val = if ($aiClient) { "true" } else { "false" }
	if (Test-Path $mc) {
		$t = [IO.File]::ReadAllText($mc, [Text.Encoding]::UTF8)
		if ($t -match '"AiClient"\s*:') { $t = [regex]::Replace($t, '"AiClient"\s*:\s*(true|false)', "`"AiClient`": $val") }
		else { $t = ([regex]'^\s*\{').Replace($t, "{`r`n  `"AiClient`": $val,", 1) }
		[IO.File]::WriteAllText($mc, $t, $utf8)
	}
	else { [IO.File]::WriteAllText($mc, "{`r`n  `"AiClient`": $val`r`n}", $utf8) }
}

# 1. server
PrepareDir $srv $false $true
# -World accepts either a plain world name (<Root>\Server\Worlds\<name>.wld, created if missing; the
# .wld suffix is optional) or a path to an existing .wld. A path must contain a separator and the file
# is used IN PLACE: nothing is copied into the MP folder, the world and its .twld stay where they are.
$wldFromPath = $World -match '[\\/]'
if ($wldFromPath) {
	$wld = if ($World -match '\.wld$') { [IO.Path]::GetFullPath($World) } else { [IO.Path]::GetFullPath("$World.wld") }
	if (-not (Test-Path $wld)) { throw "world file not found: $wld" }
	if (-not (Test-Path ([IO.Path]::ChangeExtension($wld, '.twld')))) { "WARNING: no .twld next to $wld - modded world data may be missing" }
	"using existing world in place: $wld"
} else {
	$worldBase = if ($World -match '\.wld$') { $World.Substring(0, $World.Length - 4) } else { $World }
	$wld = Join-Path $srv "Worlds\$worldBase.wld"
}
$wldName = [IO.Path]::GetFileNameWithoutExtension($wld)
$sargs = @("tModLoader.dll", "-server", $marker, "1", "-tmlsavedirectory", "`"$srv`"", "-world", "`"$wld`"", "-port", "$ServerPort", "-players", "8", "-noupnp")
if (-not $wldFromPath -and -not (Test-Path $wld)) {
	# the dedicated server ignores -difficulty on the command line; it is only read from a config file
	$cfg = Join-Path $srv "serverconfig-create.txt"
	$lines = "world=$wld`r`nautocreate=$WorldSize`r`nworldname=$wldName`r`ndifficulty=$Difficulty`r`n"
	if ($Seed) { $lines += "seed=$Seed`r`n" }
	[IO.File]::WriteAllText($cfg, $lines, $utf8)
	$sargs += @("-config", "`"$cfg`"")
	"world $wldName not found -> creating it (size $WorldSize, difficulty $Difficulty), this takes a few minutes"
}
$s = Start-DetachedProcess -FilePath $dotnet -WorkingDirectory $TmlDir -ArgumentList $sargs
"server pid $($s.Id), waiting for port $ServerPort ..."
$ok = $false
for ($i = 0; $i -lt 300; $i++) {
	Start-Sleep -Seconds 2
	if (Listening $ServerPort) { $ok = $true; break }
	if ($s.HasExited) { break }
}
if (-not $ok) { throw "the server did not open port $ServerPort (look at its console window; log: $TmlDir\tModLoader-Logs\server.log)" }
"server up: 127.0.0.1:$ServerPort, world $wld"

# 2. clients (environment variables are inherited by the started process)
function StartClient($dir, $plr, $newName, $http, $bot, $tag = "1") {
	$env:AITERRA_HTTP_PORT = "$http"
	if ($bot -gt 0) { $env:AITERRA_BOT_PORT = "$bot" } else { Remove-Item Env:AITERRA_BOT_PORT -ErrorAction SilentlyContinue }
	if ($newName) { $env:AITERRA_NEW_PLAYER = $newName } else { Remove-Item Env:AITERRA_NEW_PLAYER -ErrorAction SilentlyContinue }
	$a = @("tModLoader.dll", $marker, $tag, "-tmlsavedirectory", "`"$dir`"", "-join", "127.0.0.1", "-port", "$ServerPort", "-player", "`"$plr`"")
	$p = Start-DetachedProcess -FilePath $dotnet -WorkingDirectory $TmlDir -ArgumentList $a
	Remove-Item Env:AITERRA_HTTP_PORT, Env:AITERRA_BOT_PORT, Env:AITERRA_NEW_PLAYER -ErrorAction SilentlyContinue
	return $p
}
$ai = @()
$usedPlr = @{}
for ($k = 1; $k -le $AiCount; $k++) {
	$dir = Join-Path $Root "AI$k"
	PrepareDir $dir $true (-not $KeepSound)
	# -AiPlayers[k-1] given: use that character file in place; otherwise the per-AI file inside AIk\Players
	$given = if ($AiPlayers.Count -ge $k -and -not [string]::IsNullOrWhiteSpace($AiPlayers[$k - 1])) { [IO.Path]::GetFullPath($AiPlayers[$k - 1]) } else { "" }
	if ($given) {
		if (-not (Test-Path $given)) { throw "AI$k character file not found: $given" }
		if (-not (Test-Path ([IO.Path]::ChangeExtension($given, '.tplr')))) { "WARNING: no .tplr next to $given - modded character data may be missing" }
		$plr = $given
		$name = [IO.Path]::GetFileNameWithoutExtension($plr)
		$newName = ""
	} else {
		$plr = Join-Path $dir "Players\ai$k.plr"
		$name = $AiNames[$k - 1]
		$newName = $name
	}
	$key = $plr.ToLowerInvariant()
	if ($usedPlr.ContainsKey($key)) { throw "AI$k and $($usedPlr[$key]) point at the same character file: $plr (each AI needs its own .plr)" }
	$usedPlr[$key] = "AI$k"
	$http = $HttpBase + $k - 1
	$p = StartClient $dir $plr $newName $http (BotPort ($k - 1))
	"AI$k pid $($p.Id): character '$name' ($plr), HTTP http://127.0.0.1:$http"
	$ai += [pscustomobject]@{ Dir = "AI$k"; Name = $name; Http = $http; Bot = (BotPort ($k - 1)); Player = $plr }
	Start-Sleep -Seconds 5
}
if ($Human) {
	if ($HumanUseSourceDir) {
		$dir = $SourceDir
		$tag = "human"
	} else {
		$dir = Join-Path $Root "Human"
		PrepareDir $dir $false $false
		$tag = "1"
	}
	$plr = if ($HumanPlayer) { [IO.Path]::GetFullPath($HumanPlayer) } else { Join-Path $dir "Players\human.plr" }
	$newName = if ($HumanPlayer) { "" } else { $HumanName }
	$p = StartClient $dir $plr $newName ($HttpBase + $AiCount) (BotPort $AiCount) $tag
	"your window pid $($p.Id): character $plr (save dir: $dir, AI is off in this window)"
	if ($HumanPlayer -and -not $HumanUseSourceDir) {
		"note: if you return to the main menu and want to see your normal characters when rejoining, add -HumanUseSourceDir"
	}
}
$o = [ordered]@{ World = $wldName; ServerPort = $ServerPort; Ai = $ai; Human = [bool]$Human }
[IO.File]::WriteAllText($lastFile, ($o | ConvertTo-Json -Depth 4), $utf8)

# 3. -join fails silently (the window just stays on the menu): poll each AI's /team until its feet leave the menu
"waiting for the AI clients to enter the world (loading mods takes a while) ..."
$inWorld = @{}
$deadline = (Get-Date).AddSeconds($JoinTimeout)
while ($inWorld.Count -lt $ai.Count -and (Get-Date) -lt $deadline) {
	foreach ($a in $ai) {
		if ($inWorld.ContainsKey($a.Dir)) { continue }
		try {
			$t = Invoke-RestMethod -Uri "http://127.0.0.1:$($a.Http)/team" -TimeoutSec 2
			$f = $t.me.feet
			if ($f -and $f[0] -gt 10 -and $f[1] -gt 10) { $inWorld[$a.Dir] = $true; "$($a.Dir) ($($a.Name)) is in the world at ($($f[0]),$($f[1])), http://127.0.0.1:$($a.Http)" }
		} catch { }
	}
	if ($inWorld.Count -lt $ai.Count) { Start-Sleep -Seconds 3 }
}
foreach ($a in $ai) {
	if (-not $inWorld.ContainsKey($a.Dir)) { "WARNING: $($a.Dir) is not in the world after $JoinTimeout s. In its window: Multiplayer > Join via IP > 127.0.0.1, port $ServerPort. Log: $TmlDir\tModLoader-Logs" }
}
""
"ready. Give each AI agent its own address:"
foreach ($a in $ai) { "  $($a.Name): http://127.0.0.1:$($a.Http)" }
"stop everything (saves the world and the AI characters): & `"$PSCommandPath`" -Stop"
