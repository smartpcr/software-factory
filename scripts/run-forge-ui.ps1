<#
.SYNOPSIS
  Launches, stops, or checks the status of the Forge UI and Forge.Api server.
  Startup ensures inbound TCP firewall rules for the targeted services (API 5180,
  UI 5181), on Domain/Private networks including routed remote clients. Only firewall setup
  elevates when rules need changing. -Status and -Stop do not change firewall rules.
  The UI listens on 0.0.0.0:5181 and proxies requests to the loopback-only API.

.PARAMETER Rebuild
  When set, deletes prior build artifacts first (server bin\ + obj\, UI dist\),
  then runs a clean build of both the .NET server and the UI before starting.
  Fails loudly if an artifact is still file-locked by a running process so a
  stale binary can never silently survive the rebuild.

.PARAMETER UIOnly
  When set, only targets the Vite UI dev server (no .NET backend).

.PARAMETER ServerOnly
  When set, only targets the .NET backend server (no UI).

.PARAMETER Stop
  Stop running Forge UI and/or server processes and exit.

.PARAMETER Status
  Show the current status of Forge UI and server processes and exit.

.PARAMETER Resume
  Bring Forge back after a reboot without changing anything that is running.
  Starts only the services that are not running (a running Forge.Api or UI is
  never stopped), starts the Forge.Api binary that is already built instead of
  compiling the working tree (so a reboot never puts unreviewed edits live), and
  skips the elevated test broker (so no UAC prompt waits on an unattended
  sign-in; only RunTestsElevated repos need it, and a normal start brings it
  back). scripts\forge-autostart.ps1 runs this at sign-in.

.EXAMPLE
  .\scripts\run-forge-ui.ps1                # start both
  .\scripts\run-forge-ui.ps1 -Rebuild       # rebuild + start both
  .\scripts\run-forge-ui.ps1 -UIOnly        # UI dev server only
  .\scripts\run-forge-ui.ps1 -ServerOnly    # .NET server only
  .\scripts\run-forge-ui.ps1 -Stop          # stop both
  .\scripts\run-forge-ui.ps1 -Stop -UIOnly  # stop UI only
  .\scripts\run-forge-ui.ps1 -Status        # check status of both
  .\scripts\run-forge-ui.ps1 -Resume        # start whatever is not running, as built
#>
[CmdletBinding()]
param(
    [switch]$Rebuild,
    [switch]$UIOnly,
    [switch]$ServerOnly,
    [switch]$Stop,
    [switch]$Status,
    [switch]$Resume
)

$ErrorActionPreference = 'Stop'

# ── Privilege model (2026-05-26) ─────────────────────────────────────────
# Forge.Api runs NON-elevated, so every git / agent (Copilot CLI/SDK) /
# normal-build child it spawns is non-elevated too — which avoids the whole
# class of elevation bugs (shared ~/.gitconfig access denials, MSBuildLocator
# env pollution, worktree pollution). Firewall repairs use a short elevated
# helper. The build/test command of a repo flagged RunTestsElevated (its tests
# write HKLM / bind HttpListener URLs) uses a separate elevated broker — a
# second `Forge.Api.exe --elevated-broker` started via its own UAC prompt. The broker
# watches the web host's PID and self-exits when it stops, so a plain
# non-elevated -Stop tears down both. This launcher therefore NO LONGER
# self-elevates the whole script.

# ── Diagnostic transcript ───────────────────────────────────────────────
# Capture everything the launcher does so the elevated relaunch (which runs
# in a separate, silently-elevated console window that may close on error)
# leaves an audit trail. Tail $RepoRoot\forge-launcher-transcript.log if a
# restart appears to silently fail.
try {
    $transcriptPath = Join-Path (Split-Path -Parent $PSScriptRoot) 'forge-launcher-transcript.log'
    Start-Transcript -Path $transcriptPath -Append -Force | Out-Null
} catch { Write-Host "  Could not start transcript: $_" -ForegroundColor Yellow }

$RepoRoot = Split-Path -Parent $PSScriptRoot
$UIDir = Join-Path $RepoRoot 'src\forge\Forge.UI'
$ServerProj = Join-Path $RepoRoot 'src\forge\Forge.Api\Forge.Api.csproj'
$ServerBinDir = Join-Path $RepoRoot 'src\forge\Forge.Api\bin\Debug'
$ApiPort = 5180
$UiPort  = 5181
# Advertise only this machine's concrete hostnames and interface addresses.
$remoteUiHosts = @($env:COMPUTERNAME.ToLowerInvariant())
try { $remoteUiHosts += [Net.Dns]::GetHostEntry([Net.Dns]::GetHostName()).HostName.ToLowerInvariant() } catch { }
$remoteUiHosts += @(Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue |
    Where-Object { $_.IPAddress -notlike '127.*' -and $_.IPAddress -notlike '169.254.*' } |
    Select-Object -ExpandProperty IPAddress)
$remoteUiHosts = @($remoteUiHosts | Sort-Object -Unique)

# ── Resolve the built Forge.Api apphost (single source of truth) ──────────
# Ask MSBuild where it ACTUALLY writes the apphost (the `RunCommand` property)
# instead of assuming bin\Debug. The output dir is not ours to assume: a
# csproj RID/TFM change, a custom OutDir, or an `OutputPath` *environment
# variable* (MSBuild reads env vars as global properties) all relocate it.
#
# 2026-06-23 incident this fixes: an env var `OutputPath=…\common\infra2\out`
# redirected every build to `…\out\net8.0\win-x64\`, but this function globbed
# the hard-coded bin\Debug and kept returning a two-week-old fossil exe left
# there from before the redirect. So `-Rebuild` compiled the current code to
# the real out dir, then this launched the stale fossil — the running server
# was never the rebuilt one, and committed fixes silently never deployed.
# Resolving via MSBuild makes the launcher follow the build wherever it goes.
#
# Falls back to the legacy bin\Debug glob if the MSBuild probe yields nothing
# (e.g. project not yet restored). Returns $null when nothing is found.
function Get-ServerExe {
    $runCommand = & dotnet msbuild $ServerProj '-nologo' '-p:Configuration=Debug' '-getProperty:RunCommand' 2>$null |
        Where-Object { $_ -match '\.exe\s*$' } |
        Select-Object -First 1
    if ($runCommand) {
        $runCommand = $runCommand.Trim()
        if (Test-Path $runCommand) { return $runCommand }
    }
    Get-ChildItem -Path $ServerBinDir -Recurse -Filter 'Forge.Api.exe' -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1 -ExpandProperty FullName
}

# ── Helper: find running processes ───────────────────────────────────────
function Get-ServerProcesses {
    $procs = @()
    Get-Process -Name "Forge.Api" -ErrorAction SilentlyContinue |
        ForEach-Object { $procs += $_ }
    # `dotnet run` fallback: match the Forge.Api host by command line. Use ONE
    # bulk CIM query + in-memory filter instead of touching $_.CommandLine on
    # every dotnet process — the latter triggers a per-process lookup and
    # crawls when hundreds of stray dotnet build-server nodes are alive
    # (observed 2026-05-21: ~700 leaked nodes made -Stop hang for minutes).
    # Exclude Forge.Api.Tests: `dotnet test src/forge/Forge.Api.Tests/...` and
    # its vstest host also contain "Forge.Api", and a restart used to kill an
    # in-flight test run along with the server.
    Get-CimInstance Win32_Process -Filter "Name='dotnet.exe'" -ErrorAction SilentlyContinue |
        Where-Object { $_.CommandLine -like "*Forge.Api*" -and $_.CommandLine -notlike "*Forge.Api.Tests*" } |
        ForEach-Object {
            if ($procs.Id -notcontains $_.ProcessId) {
                $p = Get-Process -Id $_.ProcessId -ErrorAction SilentlyContinue
                if ($p) { $procs += $p }
            }
        }
    $portProcs = Get-NetTCPConnection -LocalPort $ApiPort -State Listen -ErrorAction SilentlyContinue
    foreach ($conn in $portProcs) {
        $proc = Get-Process -Id $conn.OwningProcess -ErrorAction SilentlyContinue
        if ($proc -and ($procs.Id -notcontains $proc.Id)) { $procs += $proc }
    }
    return $procs
}

function Get-UIProcesses {
    $procs = @()
    Get-Process -Name "node" -ErrorAction SilentlyContinue |
        Where-Object { $_.CommandLine -like "*vite*" -and $_.CommandLine -like "*Forge.UI*" } |
        ForEach-Object { $procs += $_ }
    $portProcs = Get-NetTCPConnection -LocalPort $UiPort -State Listen -ErrorAction SilentlyContinue
    foreach ($conn in $portProcs) {
        $proc = Get-Process -Id $conn.OwningProcess -ErrorAction SilentlyContinue
        if ($proc -and ($procs.Id -notcontains $proc.Id)) { $procs += $proc }
    }
    return $procs
}

# ── Stop processes (filtered by -UIOnly / -ServerOnly) ───────────────────
# Collect the full descendant PID set of a root process by walking
# Win32_Process.ParentProcessId breadth-first. Used to reap the copilot.exe
# server tree the in-process Copilot SDK spawns under Forge.Api.
function Get-DescendantPids {
    param([int]$RootPid)
    # Snapshot the whole process table once (ParentProcessId is only on the
    # CIM/WMI view, not Get-Process).
    $all = Get-CimInstance Win32_Process -ErrorAction SilentlyContinue |
        Select-Object ProcessId, ParentProcessId, Name
    if (-not $all) { return @() }
    $byParent = @{}
    foreach ($p in $all) {
        if (-not $byParent.ContainsKey([int]$p.ParentProcessId)) {
            $byParent[[int]$p.ParentProcessId] = New-Object System.Collections.Generic.List[object]
        }
        $byParent[[int]$p.ParentProcessId].Add($p)
    }
    $result = New-Object System.Collections.Generic.List[int]
    $queue = New-Object System.Collections.Generic.Queue[int]
    $queue.Enqueue($RootPid)
    while ($queue.Count -gt 0) {
        $cur = $queue.Dequeue()
        if ($byParent.ContainsKey($cur)) {
            foreach ($child in $byParent[$cur]) {
                $cpid = [int]$child.ProcessId
                if ($cpid -ne 0 -and -not $result.Contains($cpid)) {
                    $result.Add($cpid)
                    $queue.Enqueue($cpid)
                }
            }
        }
    }
    return $result
}

# Reap the copilot.exe server tree spawned by the in-process Copilot SDK.
#
# WHY: Forge.Api runs ONE shared copilot.exe server (CopilotServerManager) and
# binds each agent session's ConfigDir to `{worktree}/.forge/memory`, so the
# server keeps that worktree's `session-store.db` open. Forge's own cleanup of
# this tree only runs on a GRACEFUL exit (IHostedService.StopAsync / the
# ProcessExit panic handler) or via a Windows JobObject that silently no-ops
# when self-assign is denied (Forge.Api launched inside a non-nestable parent
# job). This launcher hard-kills Forge.Api with Stop-Process, which fires NONE
# of those — so the copilot.exe tree orphans and pins `session-store.db`,
# breaking the NEXT run's worktree reset ("could not be removed … locked by
# another process … session-store.db"). We reap the descendant tree HERE,
# while Forge.Api is still alive and its ParentProcessId links are intact.
function Stop-ForgeChildTree {
    $servers = @(Get-ServerProcesses)
    if ($servers.Count -eq 0) { return }
    $descendants = @()
    foreach ($s in $servers) { $descendants += Get-DescendantPids -RootPid $s.Id }
    $descendants = $descendants | Sort-Object -Unique
    # Note: $PID is a read-only automatic variable (this process's id), so the
    # loop variable must NOT be named $pid.
    foreach ($childPid in $descendants) {
        $proc = Get-Process -Id $childPid -ErrorAction SilentlyContinue
        if (-not $proc) { continue }
        # Target the Copilot SDK server tree specifically; other transient
        # children (git, dotnet) exit on their own once the parent dies.
        if ($proc.ProcessName -match 'copilot' -or $proc.ProcessName -eq 'node') {
            Write-Host "  Reaping Copilot child (PID $childPid — $($proc.ProcessName))..." -ForegroundColor Gray
            Stop-Process -Id $childPid -Force -ErrorAction SilentlyContinue
        }
    }
}

function Stop-TargetProcesses {
    param([switch]$IncludeServer, [switch]$IncludeUI)

    if ($IncludeServer) {
        # Gracefully stop the detached ELEVATED broker FIRST. It runs as admin,
        # so a non-elevated Stop-Process can't kill it; instead we tell it to
        # exit over its named pipe (no UAC).
        #
        # 2026-05-28 — probe the pipe BEFORE launching the signaller. The pipe
        # name (forge.elevated.<SID>, see ElevatedCommandBroker.PipeName) only
        # exists while a broker is listening; Test-Path against \\.\pipe\<name>
        # is a sub-ms kernel lookup. When no broker is running we now skip the
        # apphost launch entirely instead of paying ~2-5s cold-start + a 2s
        # ConnectAsync timeout just to discover absence. We still wrap the
        # signaller with an outer WaitForExit timeout for the HUNG-broker case
        # (process alive, pipe listening, but stuck mid-frame — the in-process
        # 5s CTS depends on native pipe I/O honouring cancellation, which is
        # not guaranteed). If the signaller times out we kill it and continue;
        # the main server's hard Stop below tears the broker down anyway via
        # --watch-pid.
        $sid       = ([System.Security.Principal.WindowsIdentity]::GetCurrent()).User.Value
        $pipePath  = "\\.\pipe\forge.elevated.$sid"
        if (Test-Path $pipePath) {
            $brokerExe = Get-ServerExe
            if ($brokerExe) {
                Write-Host "  Signalling elevated broker to shut down..." -ForegroundColor Gray
                try {
                    $shutProc = Start-Process -FilePath $brokerExe `
                        -ArgumentList '--broker-shutdown' `
                        -WindowStyle Hidden `
                        -PassThru
                    if ($shutProc -and -not $shutProc.WaitForExit(10000)) {
                        Write-Host "  ⚠ Broker-shutdown signalling timed out after 10s (broker likely hung) — killing the signaller and continuing." -ForegroundColor Yellow
                        try { $shutProc.Kill() } catch { }
                    }
                } catch {
                    Write-Host "  ⚠ Could not launch broker-shutdown signaller: $_" -ForegroundColor Yellow
                }
            }
        }
        # Reap the copilot.exe server tree BEFORE hard-killing Forge.Api —
        # while its ParentProcessId links are still intact. After the parent
        # is gone the descendants are orphaned and can no longer be traced to
        # us, leaving them to pin `session-store.db` in the worktrees.
        Stop-ForgeChildTree
        Get-ServerProcesses | ForEach-Object {
            Write-Host "  Stopping server (PID $($_.Id))..." -ForegroundColor Gray
            Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue
        }
    }
    if ($IncludeUI) {
        Get-UIProcesses | ForEach-Object {
            Write-Host "  Stopping UI (PID $($_.Id))..." -ForegroundColor Gray
            Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue
        }
    }
    # Clean up stale PowerShell jobs
    Get-Job | Where-Object { $_.Name -like "*forge*" -or $_.Command -like "*Forge.UI*" -or $_.Command -like "*Forge.Api*" } |
        ForEach-Object { Stop-Job $_ -ErrorAction SilentlyContinue; Remove-Job $_ -Force -ErrorAction SilentlyContinue }
    Start-Sleep -Seconds 1
}

$targetServer = -not $UIOnly
$targetUI     = -not $ServerOnly

# ── Status action ────────────────────────────────────────────────────────
if ($Status) {
    Write-Host ""
    Write-Host "════════════════════════════════════════════" -ForegroundColor DarkGray
    if ($targetServer) {
        $serverProcs = Get-ServerProcesses
        if ($serverProcs.Count -gt 0) {
            Write-Host "  Forge.Api (port $ApiPort): ✅ Running" -ForegroundColor Green
            $serverProcs | ForEach-Object {
                Write-Host "    PID $($_.Id) — $($_.ProcessName)" -ForegroundColor Gray
            }
        } else {
            Write-Host "  Forge.Api (port $ApiPort): ⛔ Stopped" -ForegroundColor Red
        }
    }
    if ($targetUI) {
        $uiProcs = Get-UIProcesses
        if ($uiProcs.Count -gt 0) {
            Write-Host "  Forge UI  (port $UiPort): ✅ Running" -ForegroundColor Green
            $uiProcs | ForEach-Object {
                Write-Host "    PID $($_.Id) — $($_.ProcessName)" -ForegroundColor Gray
            }
        } else {
            Write-Host "  Forge UI  (port $UiPort): ⛔ Stopped" -ForegroundColor Red
        }
    }
    Write-Host "════════════════════════════════════════════" -ForegroundColor DarkGray
    Write-Host ""
    return
}

# ── Stop action ──────────────────────────────────────────────────────────
if ($Stop) {
    Write-Host "🛑 Stopping services..." -ForegroundColor Yellow
    Stop-TargetProcesses -IncludeServer:$targetServer -IncludeUI:$targetUI
    Write-Host "✅ Done." -ForegroundColor Green
    return
}

# ── Resume: start only what is not running ───────────────────────────────
# After a reboot nothing runs and both services start. When the operator (or an
# earlier run of the sign-in entry) already started one, it is left alone: the
# default start below stops its targets first, which would end in-flight agent
# turns, so a running service is taken out of the target set here.
if ($Resume) {
    if ($Rebuild) { throw '-Resume cannot be combined with -Rebuild: a rebuild stops the running services.' }
    if ($targetServer -and @(Get-ServerProcesses).Count -gt 0) {
        Write-Host "  Forge.Api is already running; leaving it alone." -ForegroundColor Gray
        $targetServer = $false
    }
    if ($targetUI -and @(Get-UIProcesses).Count -gt 0) {
        Write-Host "  Forge UI is already running; leaving it alone." -ForegroundColor Gray
        $targetUI = $false
    }
    if (-not $targetServer -and -not $targetUI) {
        Write-Host "✅ Nothing to resume." -ForegroundColor Green
        return
    }
}

# ── Start action (default) ───────────────────────────────────────────────
$env:FORGE_UI_HOSTS = $remoteUiHosts -join ','
# Keep local origins; add the exact remote UI origins separately. Refresh stale
# launcher-owned entries when interfaces change between runs.
Get-ChildItem Env: | Where-Object { $_.Name -match '^Forge__Identity__RemoteBrowserOrigins__\d+$' } |
    ForEach-Object { Remove-Item -LiteralPath ('Env:' + $_.Name) }
for ($originIndex = 0; $originIndex -lt $remoteUiHosts.Count; $originIndex++) {
    Set-Item -LiteralPath "Env:Forge__Identity__RemoteBrowserOrigins__$originIndex" -Value "http://$($remoteUiHosts[$originIndex]):$UiPort"
}
# Fail before stopping any service if firewall setup cannot complete.
. (Join-Path $PSScriptRoot 'forge-firewall.ps1')
$firewallPorts = @()
if ($targetServer) { $firewallPorts += $ApiPort }
if ($targetUI) { $firewallPorts += $UiPort }
if ($firewallPorts.Count -gt 0) { Ensure-ForgeFirewallRules -Ports $firewallPorts }

Write-Host "🧹 Stopping existing processes..." -ForegroundColor Yellow
Stop-TargetProcesses -IncludeServer:$targetServer -IncludeUI:$targetUI

# ── Rebuild ──────────────────────────────────────────────────────────────
# A clean rebuild removes prior build artifacts FIRST so a stale or
# file-locked output can never survive into the new run.
#
# 2026-06-23 — two real failures this guards against:
#  1. A Forge.Api that outlived a -Stop kept a write lock on its output DLL,
#     so a plain incremental `dotnet build` could not overwrite it and a
#     two-week-old binary kept serving :5180.
#  2. An `OutputPath` env var redirected the build OUT of bin\Debug to a
#     shared out dir, leaving a fossil exe in bin\Debug that the launcher
#     kept starting. Committed fixes silently never deployed either way.
# So: best-effort `dotnet clean` the project at its REAL (possibly redirected)
# output (project-scoped — it won't touch sibling projects sharing the out
# dir), then force-remove the project-local obj\ and the legacy bin\ fossil
# dir. The forced removal — not the clean — is the authoritative lock check:
# it FAILS LOUDLY when a file is still held, turning the silent stale-binary
# trap into an actionable error.
if ($Rebuild) {
    if ($targetServer) {
        $serverProjDir = Split-Path -Parent $ServerProj
        Write-Host "`n🧹 Cleaning Forge.Api build artifacts..." -ForegroundColor Cyan
        # Best-effort. `dotnet clean` earns its place ONLY for a redirected
        # OutputPath (artifacts outside the project dir, which the bin\obj
        # removal below cannot reach). It is NOT the lock check — the forced
        # removal below is, and that one reports a genuine lock accurately.
        #
        # 2026-09-16 — a TFM bump is the first thing that breaks clean: after
        # Directory.Build.props moved net8.0 -> net10.0, clean died with
        # NETSDK1005 ("assets file doesn't have a target for 'net10.0'"),
        # because clean never restores and obj\project.assets.json was still
        # the pre-bump net8.0 one. Treating that as fatal — with the real error
        # swallowed by Out-Null — blamed a nonexistent Forge.Api file lock and
        # blocked the very rebuild that regenerates the assets and fixes it.
        # So: surface the output, warn, and let removal + build (which DO
        # restore) proceed.
        $cleanOutput = & dotnet clean $ServerProj -c Debug --nologo 2>&1
        if ($LASTEXITCODE -ne 0) {
            Write-Host "  ⚠️  dotnet clean failed (non-fatal) — removing bin\obj directly instead." -ForegroundColor Yellow
            $cleanOutput | Select-String -Pattern 'error|: warning' | Select-Object -First 10 |
                ForEach-Object { Write-Host "     $_" -ForegroundColor DarkYellow }
        }
        foreach ($sub in @('bin', 'obj')) {
            $artifactDir = Join-Path $serverProjDir $sub
            if (Test-Path $artifactDir) {
                try {
                    Remove-Item -Recurse -Force -Path $artifactDir -ErrorAction Stop
                    Write-Host "  Removed $artifactDir" -ForegroundColor Gray
                } catch {
                    throw "Could not delete $artifactDir — a process is still holding a build output " +
                        "(usually a Forge.Api that survived -Stop). Kill whatever owns port $ApiPort " +
                        "(Get-NetTCPConnection -LocalPort $ApiPort -State Listen) and rerun -Rebuild. " +
                        "Underlying error: $($_.Exception.Message)"
                }
            }
        }
        Write-Host "`n🔨 Building Forge.Api..." -ForegroundColor Cyan
        dotnet build $ServerProj -c Debug --nologo
        if ($LASTEXITCODE -ne 0) { throw "Server build failed" }
    }
    if ($targetUI) {
        $uiDist = Join-Path $UIDir 'dist'
        if (Test-Path $uiDist) {
            Write-Host "`n🧹 Cleaning Forge.UI build artifacts ($uiDist)..." -ForegroundColor Cyan
            try {
                Remove-Item -Recurse -Force -Path $uiDist -ErrorAction Stop
                Write-Host "  Removed $uiDist" -ForegroundColor Gray
            } catch {
                throw "Could not delete $uiDist. Underlying error: $($_.Exception.Message)"
            }
        }
        Write-Host "`n🔨 Building Forge.UI..." -ForegroundColor Cyan
        Push-Location $UIDir
        try {
            npm ci --no-audit --no-fund
            if ($LASTEXITCODE -ne 0) { throw "npm ci failed" }
            npm run build
            if ($LASTEXITCODE -ne 0) { throw "UI build failed" }
        } finally { Pop-Location }
    }
    Write-Host "`n✅ Build complete`n" -ForegroundColor Green
}

# ── Helper: wait for port to become available ────────────────────────────
function Wait-ForPort {
    param([int]$Port, [string]$Label, [int]$TimeoutSeconds = 30)
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt $TimeoutSeconds) {
        $conn = Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue
        if ($conn) {
            $proc = Get-Process -Id $conn[0].OwningProcess -ErrorAction SilentlyContinue
            Write-Host "  ✅ $Label is listening on port $Port (PID $($proc.Id))" -ForegroundColor Green
            return $true
        }
        Start-Sleep -Milliseconds 500
    }
    Write-Host "  ⚠️  $Label did not start within $TimeoutSeconds seconds" -ForegroundColor Yellow
    return $false
}

# ── Start Server (detached) ──────────────────────────────────────────────
if ($targetServer) {
    # Launch Forge.Api.exe directly instead of `dotnet run`. The `dotnet run`
    # wrapper stays alive forwarding stdio between itself and the spawned exe,
    # which keeps inherited handles open and blocks any parent that waits on
    # the process tree (e.g. msys/git-bash, some CI runners — interactive
    # Windows Terminal allocates a fresh console so it doesn't hit this).
    # The leaf exe has no stdio-forwarding behaviour, so the launcher detaches
    # cleanly for every caller.
    # Ensure the binary is up-to-date. -Rebuild already handled this above;
    # otherwise do an incremental compile (no-op when nothing changed).
    # -Resume starts the binary as it was last built: a reboot must not put
    # whatever is in the working tree live.
    if (-not $Rebuild -and -not $Resume) {
        Write-Host "🔨 Ensuring Forge.Api is built..." -ForegroundColor Gray
        dotnet build $ServerProj -c Debug --nologo --verbosity quiet | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Server build failed" }
    }
    # Resolve the apphost AFTER the build so a first-ever build is found too.
    $serverExe = Get-ServerExe
    if (-not $serverExe) {
        throw "Forge.Api.exe not found under $ServerBinDir — build output path may have changed."
    }

    Write-Host "🚀 Starting Forge.Api on http://localhost:$ApiPort ..." -ForegroundColor Yellow
    $serverLog = Join-Path $RepoRoot 'forge-server-stdout.log'
    $serverErr = Join-Path $RepoRoot 'forge-server-stderr.log'

    # Interactive desktop run — allow Git Credential Manager to pop its
    # browser / system credential dialog when a fetch/push hits a
    # private remote. Default policy (FailFast) is for unattended
    # service deployments and would error out with "Cannot prompt
    # because user interactivity has been disabled". The per-call
    # timeout in RealStoryGitOps.RunGitCaptureAsync (180s by default)
    # bounds the wait if the operator walks away from the prompt.
    $env:FORGE_GIT_PROMPT_POLICY = 'Interactive'

    # Phase 73 — config overrides via env var because the launcher uses
    # `-WorkingDirectory $RepoRoot` and ASP.NET's default `appsettings.json`
    # lookup is relative to the content root (i.e. the working directory).
    # The repo root has no `appsettings.json`, so values defined only in
    # `src/forge/Forge.Api/appsettings.json` do NOT take effect.
    # Env vars use the `__` separator convention to map onto the
    # `Forge:Db:X` config keys.
    #   Forge:Db:SplitEnabled — gates /api/admin/db/split-* admin endpoints.
    #
    # NOT enabled here (deferred — see docs/forge/fix_concurrent_dispatch.md):
    #   Forge:Db:FailLoudOnUnscoped — Phase 73 Stage 2D guard. Enabling it
    #     today crashes Forge.Api at boot because Program.cs:485-710 has
    #     ~10 startup operations (BuildValidationRuns repair, Pr sweep,
    #     ForgeSeed.EnsureCrewCatalogAsync, WorkstreamMergeAdvancer.BackfillAsync,
    #     SpawnAutoMergeResolver.BackfillPrsAsync, etc.) that resolve an
    #     unscoped ProductDbContext. Each needs per-product fanout via
    #     ProductFanout.ForEachProductAsync before the guard can safely
    #     trip on real runtime call sites. Tracked as a follow-up.
    $env:Forge__Db__SplitEnabled = 'true'

    # 2026-05-21 — promote `Forge:Test:ExcludeFilter` from appsettings.json
    # to an env var for the same reason as Forge__Db__SplitEnabled above:
    # the content root is $RepoRoot (no appsettings.json there), so the key
    # defined only in src/forge/Forge.Api/appsettings.json never loads and
    # the story test-gate silently runs the whole suite (chronic flakes like
    # CloudVsrDiscovery then burn the wall-clock budget → 15-min timeout kill
    # on stage-4.2-migrate-cachecontrollerintegrationtests, 2026-05-21).
    # Reading the value here keeps appsettings.json the single source of
    # truth (no duplicated literal) while making it actually take effect.
    $appsettingsPath = Join-Path $RepoRoot 'src\forge\Forge.Api\appsettings.json'
    if (Test-Path $appsettingsPath) {
        try {
            $appsettings = Get-Content $appsettingsPath -Raw | ConvertFrom-Json
            $excludeFilter = $appsettings.Forge.Test.ExcludeFilter
            if (-not [string]::IsNullOrWhiteSpace($excludeFilter)) {
                $env:Forge__Test__ExcludeFilter = $excludeFilter
                Write-Host "  Forge__Test__ExcludeFilter = $excludeFilter" -ForegroundColor Gray
            }
        } catch {
            Write-Host "  ⚠ Could not read Forge:Test:ExcludeFilter from appsettings.json: $_" -ForegroundColor Yellow
        }
    }

    # Forge.Api loads host-user chat-settings.json itself, regardless of this
    # repo-root working directory. Do not export project JSON into the process
    # environment: that used to hide setup's Development settings and persist
    # stale values across restarts. Explicit Forge__ChatBridge__* environment
    # overrides (and FORGE_CHAT_SETTINGS_PATH) pass through unchanged.
    # See docs/chat/host-chat-configuration.md.

    # Load the built appsettings files even though child tools use the repo as cwd.
    # The operator CLI also reads configuration from the executable directory.
    $serverContentRoot = Split-Path -Parent $serverExe
    $serverProc = Start-Process -FilePath $serverExe `
        -ArgumentList "--environment","Development","--contentRoot",('"' + $serverContentRoot + '"') `
        -WorkingDirectory $RepoRoot `
        -RedirectStandardOutput $serverLog `
        -RedirectStandardError $serverErr `
        -WindowStyle Hidden `
        -PassThru
    Wait-ForPort -Port $ApiPort -Label "Forge.Api" -TimeoutSeconds 30 | Out-Null

    # ── Elevated test broker (one UAC prompt) ─────────────────────────────
    # Start a SECOND Forge.Api.exe in --elevated-broker mode as Administrator.
    # It serves ONLY the build/test command of RunTestsElevated repos over a
    # per-user named pipe; the main host above stays NON-elevated (so git /
    # agents / normal build run non-elevated). --watch-pid ties the broker's
    # lifetime to the web host, so a plain non-elevated -Stop / -Rebuild tears
    # down both. -Verb RunAs uses ShellExecute, which cannot redirect stdio,
    # so we don't pass -RedirectStandard*. If the operator declines the UAC
    # prompt the broker just isn't there: RunTestsElevated gates stall (safe)
    # and everything non-elevated is unaffected.
    if ($serverProc -and $Resume) {
        Write-Host "  Elevated test broker not started (-Resume shows no UAC prompt). RunTestsElevated repos stall their test gate until a normal start." -ForegroundColor Gray
    } elseif ($serverProc) {
        Write-Host "🔐 Starting elevated test broker (accept the UAC prompt; only RunTestsElevated repos use it)..." -ForegroundColor Yellow
        try {
            Start-Process -FilePath $serverExe `
                -ArgumentList "--elevated-broker","--watch-pid","$($serverProc.Id)" `
                -WorkingDirectory $RepoRoot `
                -Verb RunAs `
                -WindowStyle Hidden | Out-Null
            Write-Host "  ✅ Elevated test broker started (PID $($serverProc.Id) watched)." -ForegroundColor Gray
        } catch {
            Write-Host "  ⚠ Elevated broker not started ($_). RunTestsElevated repos will stall their test gate until it's running; everything else is unaffected." -ForegroundColor Yellow
        }
    }
}

# ── Start UI (detached) ─────────────────────────────────────────────────
if ($targetUI) {
    Write-Host "🚀 Starting Forge UI on http://localhost:$UiPort ..." -ForegroundColor Yellow

    # Ensure node_modules exist
    if (-not (Test-Path (Join-Path $UIDir 'node_modules'))) {
        Write-Host "   Installing npm dependencies..." -ForegroundColor Gray
        Push-Location $UIDir
        npm ci --no-audit --no-fund
        Pop-Location
    }

    Start-Process -FilePath "cmd.exe" `
        -ArgumentList "/c","npm","run","dev","--","--host","0.0.0.0" `
        -WorkingDirectory $UIDir `
        -WindowStyle Hidden
    if (-not (Wait-ForPort -Port $UiPort -Label "Forge UI" -TimeoutSeconds 30)) { throw 'Forge UI did not start.' }
    $uiListeners = @(Get-NetTCPConnection -LocalPort $UiPort -State Listen -ErrorAction Stop)
    if (-not ($uiListeners | Where-Object { $_.LocalAddress -in @('0.0.0.0', '::') })) {
        throw "Forge UI is not listening on a network interface. Expected 0.0.0.0:$UiPort."
    }
    $remoteUiResponse = Invoke-WebRequest -Uri "http://$($env:COMPUTERNAME):$UiPort" -UseBasicParsing -TimeoutSec 10 -NoProxy
    if ($remoteUiResponse.StatusCode -ne 200) { throw 'Forge UI hostname reachability check failed.' }
}

# Sign the host user's browser into the existing enrolled Forge account. This
# command only issues a short-lived handoff; it never creates users or grants roles.
if ((Get-NetTCPConnection -LocalPort $ApiPort -State Listen -ErrorAction SilentlyContinue) -and
    (Get-NetTCPConnection -LocalPort $UiPort -State Listen -ErrorAction SilentlyContinue)) {
    $browserHostExe = Get-ServerExe
    if ($browserHostExe) {
        # Pass the DB folder from the repo's appsettings.json. The copy next to
        # the exe is rewritten by every build, and when it fails to load the CLI
        # falls back to E:\forge and finds no users table (2026-12-05).
        $signInArgs = @('--operator', 'open-browser')
        $sourceSettings = Join-Path $RepoRoot 'src\forge\Forge.Api\appsettings.json'
        try {
            $dbFolder = (Get-Content $sourceSettings -Raw | ConvertFrom-Json).Forge.Db.Folder
            if (-not [string]::IsNullOrWhiteSpace($dbFolder)) { $signInArgs += @('--db-folder', $dbFolder) }
        } catch {
            Write-Host "  ⚠ Could not read Forge:Db:Folder from appsettings.json: $_" -ForegroundColor Yellow
        }
        & $browserHostExe @signInArgs
        if ($LASTEXITCODE -ne 0) { Write-Warning 'Forge is running, but browser sign-in failed. Run --operator open-browser for your enrolled user.' }
    }
}

# ── Summary ──────────────────────────────────────────────────────────────
Write-Host ""
Write-Host "════════════════════════════════════════════" -ForegroundColor DarkGray
if ($targetServer) {
    Write-Host "  Forge.Api:   http://localhost:$ApiPort"        -ForegroundColor White
    Write-Host "  OpenAPI:     http://localhost:$ApiPort/v1/openapi.json" -ForegroundColor White
}
if ($targetUI) {
    Write-Host "  Forge UI:    http://localhost:$UiPort"         -ForegroundColor White
    foreach ($remoteUiHost in $remoteUiHosts) { Write-Host "  Remote UI:   http://${remoteUiHost}:$UiPort" -ForegroundColor White }
    Write-Host '  Remote browsers require a host-issued pairing code. Automatic Windows sign-in is localhost-only.' -ForegroundColor Gray
}
Write-Host "════════════════════════════════════════════" -ForegroundColor DarkGray
Write-Host ""
Write-Host "Services are running in the background." -ForegroundColor Gray
Write-Host "Use -Status to check, -Stop to shut down." -ForegroundColor Gray
Write-Host ""
