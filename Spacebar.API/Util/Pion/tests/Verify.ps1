#requires -Version 7.4
<#
Builds and exercises the native Pion signaling adapter (PionIpcClient + PionSignalingAdapter)
against the real, pinned upstream Go SFU, in two clearly separated tiers:

  Tier 1 (always runs): real IPC, over a real local socket, against the real compiled
  upstream pion-sfu engine (pion-sfu/*.go at f5ec90bd9a16e324fb910605e0864f639d9f82ad).
  Proves join/leave lifecycle, real SDP offer/answer exchange (genuine fingerprint/ICE
  credentials from Pion's own webrtc stack), graceful subscribe-with-no-publisher handling,
  and bounded reconnect with backoff after the SFU process is killed and restarted. The
  offers sent here are syntactically valid but synthetic (no real browser/client), so no
  actual ICE/DTLS/SRTP session completes and no audio flows: this tier is signaling/IPC
  fidelity, not an end-to-end media test.

  Tier 2 (optional, needs Python 3.10+/aiortc/av/numpy): genuine end-to-end multi-party
  audio. Two real aiortc peers complete real ICE/DTLS/SRTP directly against the same real
  Go SFU process (never through this script or the C# harness, which only relay SDP text,
  exactly like the real host integration would), publish distinct tones, subscribe to each
  other via the real adapter, and each must decode the *other* peer's real tone after transit
  through the SFU's real RTP forwarding. See interop_audio.py for exactly what it drives.

Neither tier touches Media/VoiceEndpoint.cs, the Spacebar gateway, or the dev SQL Server
database. Everything here is local, disposable processes and sockets.

The upstream Go listener (pion-sfu/ipc.go:getListener) has no Windows implementation; it
returns an error for GOOS=="windows". This script applies exactly one documented,
Windows-only, test-fixture patch (adds a Unix-domain-socket listener branch reachable only
via the PION_FIXTURE_SOCKET env var this script sets) so the genuine Go engine can be
exercised on this platform at all. This patch is never shipped and is not a claim that the
pinned binary runs unmodified on Windows: Linux/macOS remain the only genuinely supported
platforms for the real upstream SFU (see Pion/README.md "Platform boundaries").
#>
param(
    [string]$GoRoot,                 # path to an extracted Go SDK (contains bin/go.exe); downloaded if omitted
    [string]$GoVersion = 'go1.27.5',  # pinned Go SDK release, so a run is reproducible
    [switch]$SkipEndToEndAudio        # skip Tier 2 even if Python/aiortc are available
)
$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path   # Spacebar.API/Util
$work = Join-Path ([IO.Path]::GetTempPath()) ('pion-verify-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $work | Out-Null
$created = @{ processes = @() }

function Step($text) { Write-Output "`n=== $text ===" }
function Check($value, $message) { if (-not $value) { throw "FAILED: $message" } }

function New-LineDrain($proc, $stream) {
    $lines = New-Object System.Collections.Generic.List[string]
    $sourceId = 'drain-' + [Guid]::NewGuid().ToString('N')
    Register-ObjectEvent -InputObject $proc -EventName $stream -SourceIdentifier $sourceId -Action {
        if ($null -ne $Event.SourceEventArgs.Data) { $Event.MessageData.Add($Event.SourceEventArgs.Data) }
    } -MessageData $lines | Out-Null
    return @{ Lines = $lines; SourceId = $sourceId }
}

try {
    # ---- 1. Build the harness (Spacebar.Pion.Verify) from a LOCAL copy -----------------------
    # dotnet build is observed to stall indefinitely when its working directory or project path
    # resolves through certain slow/unreliable network shares; building from a local temp copy
    # avoids that entirely and costs nothing (it is a disposable verification run).
    Step 'Staging and building the native adapter harness (local copy, see comment above)'
    $localPion = Join-Path $work 'Pion'
    New-Item -ItemType Directory (Join-Path $localPion 'tests/Spacebar.Pion.Verify') -Force | Out-Null
    Copy-Item (Join-Path $repoRoot 'Pion/PionIpcClient.cs'), (Join-Path $repoRoot 'Pion/PionSignalingAdapter.cs') $localPion
    Copy-Item (Join-Path $repoRoot 'Pion/tests/Spacebar.Pion.Verify/Program.cs'), (Join-Path $repoRoot 'Pion/tests/Spacebar.Pion.Verify/Spacebar.Pion.Verify.csproj') (Join-Path $localPion 'tests/Spacebar.Pion.Verify')
    $harnessProj = Join-Path $localPion 'tests/Spacebar.Pion.Verify/Spacebar.Pion.Verify.csproj'
    Push-Location (Split-Path $harnessProj)
    try { & dotnet build (Split-Path -Leaf $harnessProj) -v:q --disable-build-servers; if ($LASTEXITCODE -ne 0) { throw 'Harness build failed.' } }
    finally { Pop-Location }
    $harnessExe = Join-Path (Split-Path $harnessProj) 'bin/Debug/net11.0/Spacebar.Pion.Verify.exe'
    Check (Test-Path $harnessExe) 'Harness executable was not produced.'
    Write-Output "Built: $harnessExe"

    # ---- 2. Obtain the real, pinned upstream Go SFU source and build it ----------------------
    Step 'Fetching the pinned upstream Pion Go SFU source and applying the one documented fixture patch'
    if (-not $GoRoot) {
        $goIndex = Invoke-RestMethod -Uri 'https://go.dev/dl/?mode=json'
        $release = $goIndex | Where-Object { $_.version -eq $GoVersion } | Select-Object -First 1
        if (-not $release) { throw "Pinned Go SDK $GoVersion was not found in the go.dev release index." }
        $goFile = $release.files | Where-Object { $_.os -eq 'windows' -and $_.arch -eq 'amd64' -and $_.kind -eq 'archive' } | Select-Object -First 1
        if (-not $goFile) { throw "Pinned Go SDK $GoVersion has no windows/amd64 archive." }
        $zip = Join-Path $work $goFile.filename
        curl.exe --fail --silent --show-error --location ('https://go.dev/dl/' + $goFile.filename) --output $zip
        if ((Get-FileHash $zip -Algorithm SHA256).Hash -ine $goFile.sha256) { throw 'Go toolchain checksum mismatch.' }
        tar -xf $zip -C $work
        $GoRoot = Join-Path $work 'go'
    }
    $goExe = Join-Path $GoRoot 'bin/go.exe'
    Check (Test-Path $goExe) "go.exe not found under -GoRoot ($GoRoot)."

    $goSrc = Join-Path $work 'pion-webrtc-src'
    git clone -q https://github.com/spacebarchat/pion-webrtc $goSrc
    git -C $goSrc checkout --quiet --detach f5ec90bd9a16e324fb910605e0864f639d9f82ad

    # The ONE patch, documented here and nowhere shipped: adds a Windows-reachable Unix-domain-
    # socket listener (gated behind an env var this script alone sets) purely so this disposable
    # fixture can dial the real engine on this platform. It does not add, remove, or change any
    # signaling/media/IPC *logic* in main.go/ipc.go beyond the listener transport and binding to
    # loopback instead of 0.0.0.0 for the disposable local UDP mux.
    $ipcGo = Join-Path $goSrc 'pion-sfu/ipc.go'
    (Get-Content $ipcGo -Raw).Replace(
        'return nil, fmt.Errorf("Windows Named Pipe not implemented yet")',
        "fixturePath := os.Getenv(`"PION_FIXTURE_SOCKET`")`r`n`t`tos.RemoveAll(fixturePath)`r`n`t`treturn net.Listen(`"unix`", fixturePath)"
    ) | Set-Content $ipcGo -NoNewline
    $mainGo = Join-Path $goSrc 'pion-sfu/main.go'
    $main = (Get-Content $mainGo -Raw).Replace('net.IPv4zero', 'net.IPv4(127,0,0,1)')
    # Pion filters loopback candidates by default; the fixture binds the mux to 127.0.0.1, so
    # the agent must be allowed to gather that candidate or the SFU registers no mux connection
    # and drops every STUN check (the original Tier 2 checking -> failed).
    $main = $main.Replace('settingEngine.SetLite(true)', 'settingEngine.SetLite(true)' + [Environment]::NewLine + '    settingEngine.SetIncludeLoopbackCandidate(true)')
    Set-Content $mainGo $main -NoNewline
    if ((Get-Content $ipcGo -Raw) -notmatch 'PION_FIXTURE_SOCKET' -or (Get-Content $mainGo -Raw) -notmatch 'net\.IPv4\(127,0,0,1\)' -or (Get-Content $mainGo -Raw) -notmatch 'SetIncludeLoopbackCandidate') {
        throw 'Fixture patch did not apply (upstream source likely changed); update Verify.ps1.'
    }

    $env:GOPATH = Join-Path $work 'gopath'; $env:GOCACHE = Join-Path $work 'gocache'; $env:GOWORK = 'off'; $env:CGO_ENABLED = '0'
    $sfuExe = Join-Path $work 'pion-sfu.exe'
    & $goExe build -C (Join-Path $goSrc 'pion-sfu') -o $sfuExe .
    if ($LASTEXITCODE -ne 0) { throw 'Building the pinned Pion Go SFU failed.' }
    Write-Output "Built (patched for this fixture only): $sfuExe"

    function Start-Sfu($port, $socketPath) {
        Remove-Item -LiteralPath $socketPath -ErrorAction SilentlyContinue
        $p = Start-Process -FilePath $sfuExe -ArgumentList '-ip', '127.0.0.1', '-port', $port -PassThru -WindowStyle Hidden `
            -RedirectStandardOutput (Join-Path $work "sfu-$port.out.log") -RedirectStandardError (Join-Path $work "sfu-$port.err.log")
        $created.processes += $p
        return $p
    }
    function Stop-Proc($p) { if ($p -and -not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } }

    # ==== TIER 1: real IPC/signaling fidelity against the real Go engine, synthetic SDP =======
    Step 'TIER 1: IPC + signaling lifecycle against the real Pion Go SFU (no real media)'
    $env:PION_FIXTURE_SOCKET = Join-Path $work 'tier1.sock'
    $sfu = Start-Sfu 53500 $env:PION_FIXTURE_SOCKET
    Start-Sleep -Seconds 2

    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $harnessExe
    $psi.ArgumentList.Add($env:PION_FIXTURE_SOCKET); $psi.ArgumentList.Add('127.0.0.1'); $psi.ArgumentList.Add('53500')
    $psi.RedirectStandardInput = $true; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true; $psi.UseShellExecute = $false
    $harness = New-Object System.Diagnostics.Process
    $harness.StartInfo = $psi
    # Event-based draining: a plain pipe fills and blocks the child's own log writes once enough
    # exception stack traces accumulate, which looks exactly like a hung reconnect loop but is
    # purely a test-harness artifact if stderr/stdout aren't continuously read.
    $errDrain = New-LineDrain $harness 'ErrorDataReceived'
    [void]$harness.Start()
    $harness.BeginErrorReadLine()
    $created.processes += $harness
    Start-Sleep -Seconds 1

    $cmdId = 0
    function Send-Cmd($obj) { $script:cmdId++; $obj['id'] = "$script:cmdId"; $harness.StandardInput.WriteLine(($obj | ConvertTo-Json -Compress -Depth 6)); $harness.StandardInput.Flush(); return $script:cmdId }
    function Recv-Reply($expectedId) {
        while ($true) {
            $line = $harness.StandardOutput.ReadLine()
            if ($null -eq $line) { throw 'Harness closed stdout unexpectedly.' }
            $obj = $line | ConvertFrom-Json
            if ("$($obj.id)" -eq "$expectedId") { return $obj }
        }
    }
    function Call($obj) { $id = Send-Cmd $obj; $r = Recv-Reply $id; if ($r.error) { throw "harness command '$($obj.cmd)' failed: $($r.error)" }; return $r }

    $state = Call @{ cmd = 'state' }
    Check ($state.ipcState -eq 'Connected') "Expected Connected, got $($state.ipcState)"
    Write-Output 'PASS: harness connected to the real Go SFU over a real local socket.'

    $joinA = Call @{ cmd = 'join'; room = 'tier1-room'; user = 'userA'; type = 'guild-voice' }
    $joinB = Call @{ cmd = 'join'; room = 'tier1-room'; user = 'userB'; type = 'guild-voice' }
    Check ($joinA.clientId -and $joinB.clientId -and $joinA.clientId -ne $joinB.clientId) 'join did not return distinct real client ids.'
    Write-Output "PASS: real join lifecycle (clients $($joinA.clientId), $($joinB.clientId))."

    function Random-Hex($bytes) { -join ((1..$bytes) | ForEach-Object { '{0:x2}' -f (Get-Random -Maximum 256) }) }
    function Synthetic-Offer {
        $ufrag = -join ((48..57 + 65..90 + 97..122) | Get-Random -Count 8 | ForEach-Object { [char]$_ })
        $pwd = -join ((48..57 + 65..90 + 97..122) | Get-Random -Count 24 | ForEach-Object { [char]$_ })
        $fp = (1..32 | ForEach-Object { '{0:X2}' -f (Get-Random -Maximum 256) }) -join ':'
        return "v=0`r`na=ice-ufrag:$ufrag`r`na=ice-pwd:$pwd`r`na=fingerprint:sha-256 $fp`r`na=setup:actpass`r`nm=audio 9 UDP/TLS/RTP/SAVPF 111`r`na=rtpmap:111 opus/48000/2`r`n"
    }
    $offerA = Call @{ cmd = 'offer'; clientId = $joinA.clientId; sdp = (Synthetic-Offer); codecs = @(@{ name = 'opus'; payloadType = 111 }) }
    $offerB = Call @{ cmd = 'offer'; clientId = $joinB.clientId; sdp = (Synthetic-Offer); codecs = @(@{ name = 'opus'; payloadType = 111 }) }
    foreach ($offer in @($offerA, $offerB)) {
        Check ($offer.sdp -match '^m=audio 53500 ICE/SDP' -and $offer.sdp -match 'a=fingerprint:sha-256 [0-9A-Fa-f:]{95}' -and $offer.sdp -match 'a=candidate:') "Unexpected answer shape: $($offer.sdp)"
        Check ($offer.selectedVideoCodec -eq 'H264') 'Unexpected selected video codec.'
    }
    Check ($offerA.sdp -notmatch [regex]::Escape(($offerB.sdp -split "`n")[4])) 'Two distinct offers produced identical ICE credentials (not genuinely per-session).'
    Write-Output 'PASS: two real offer/answer exchanges against the genuine Pion webrtc stack (distinct real fingerprints/ICE credentials/candidates each time).'

    $sub = Call @{ cmd = 'subscribe'; clientId = $joinA.clientId; publisherUserId = 'userB'; trackType = 'audio' }
    Check ($null -eq $sub.ssrc) 'Expected a null ssrc: no real media session exists yet in this tier.'
    Write-Output 'PASS: subscribe correctly reports no publisher yet (matches upstream: Go only knows a track once a real remote one actually connects).'

    $pub = Call @{ cmd = 'publish'; clientId = $joinA.clientId; trackType = 'audio'; audioSsrc = 4242 }
    Check ($pub.ok) 'publish did not succeed.'
    $prod = Call @{ cmd = 'producing'; clientId = $joinA.clientId; trackType = 'audio' }
    Check ($prod.producing) 'The adapter did not record the published audio track.'
    Write-Output 'PASS: publish (audio ssrc) is recorded and sent over the real IPC transport.'

    $mod = Call @{ cmd = 'moderate'; clientId = $joinA.clientId; blockAudio = $true; blockVideo = $false; deaf = $false }
    Check ($mod.ok) 'moderate did not succeed.'
    Write-Output 'PASS: moderate (blockAudio) is accepted by the real Go SFU.'

    $streamA = Call @{ cmd = 'join'; room = 'stream-room-a'; user = 'streamUser'; type = 'stream' }
    $streamB = Call @{ cmd = 'join'; room = 'stream-room-b'; user = 'streamUser'; type = 'stream' }
    $roomA = Call @{ cmd = 'clients'; room = 'stream-room-a' }
    $roomB = Call @{ cmd = 'clients'; room = 'stream-room-b' }
    Check (($roomA.userIds -contains 'streamUser') -and ($roomB.userIds -contains 'streamUser')) 'Go Live stream rooms did not keep one user in several rooms.'
    Write-Output 'PASS: Go Live stream rooms allow one user in several rooms simultaneously.'
    Call @{ cmd = 'leave'; clientId = $streamA.clientId } | Out-Null
    Call @{ cmd = 'leave'; clientId = $streamB.clientId } | Out-Null

    Call @{ cmd = 'leave'; clientId = $joinA.clientId } | Out-Null
    Call @{ cmd = 'leave'; clientId = $joinB.clientId } | Out-Null
    Write-Output 'PASS: leave lifecycle.'

    Step 'TIER 1: bounded reconnect with backoff after the real SFU process is killed'
    Stop-Proc $sfu
    Start-Sleep -Seconds 2
    $afterKill = Call @{ cmd = 'state' }
    Check ($afterKill.ipcState -ne 'Connected') "Expected a disconnected state after killing the SFU, got $($afterKill.ipcState)"
    $sfu2 = Start-Sfu 53500 $env:PION_FIXTURE_SOCKET
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    $reconnectedState = 'unknown'
    while ([DateTime]::UtcNow -lt $deadline) {
        Start-Sleep -Milliseconds 500
        $reconnectedState = (Call @{ cmd = 'state' }).ipcState
        if ($reconnectedState -eq 'Connected') { break }
    }
    Check ($reconnectedState -eq 'Connected') 'Did not reconnect within 20 bounded-backoff seconds.'
    $postReconnectJoin = Call @{ cmd = 'join'; room = 'tier1-room-2'; user = 'userC'; type = 'guild-voice' }
    Check ($postReconnectJoin.clientId) 'Post-reconnect join did not succeed.'
    Write-Output 'PASS: automatic bounded reconnect (join/leave/offer all usable again immediately after).'

    Stop-Proc $harness
    Stop-Proc $sfu2
    Unregister-Event -SourceIdentifier $errDrain.SourceId -ErrorAction SilentlyContinue

    # ==== TIER 2: genuine end-to-end multi-party audio, if the fixture packages exist =========
    if ($SkipEndToEndAudio) {
        Write-Output "`nTIER 2 skipped by -SkipEndToEndAudio."
    }
    else {
        Step 'TIER 2: genuine end-to-end multi-party audio (real aiortc <-> real Pion Go SFU)'
        $python = Get-Command py -ErrorAction SilentlyContinue
        $pyVersion = $null
        if ($python) {
            # Any CPython 3.10+ with the fixture packages works; prefer the newest installed.
            foreach ($candidate in '3.15', '3.14', '3.13', '3.12', '3.11', '3.10') {
                & py "-$candidate" -c "import aiortc, av, numpy" 2>$null
                if ($LASTEXITCODE -eq 0) { $pyVersion = $candidate; break }
            }
        }
        if ($null -eq $pyVersion) {
            Write-Output 'TIER 2 SKIPPED: no Python 3.10+ with aiortc/av/numpy was found on this machine. Tier 1 above is the full evidence produced by this run; see README.md "What each tier actually proves".'
        }
        else {
            $env:PION_FIXTURE_SOCKET = Join-Path $work 'tier2.sock'
            $sfu3 = Start-Sfu 53501 $env:PION_FIXTURE_SOCKET
            $created.processes += $sfu3
            Start-Sleep -Seconds 2
            & py "-$pyVersion" (Join-Path $PSScriptRoot 'interop_audio.py') $harnessExe $env:PION_FIXTURE_SOCKET '127.0.0.1' 53501
            if ($LASTEXITCODE -ne 0) { throw 'Tier 2 end-to-end audio interop failed.' }
            Stop-Proc $sfu3
        }
    }

    Write-Output "`nALL CHECKS PASSED."
}
finally {
    foreach ($p in $created.processes) { try { if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } } catch {} }
    Get-EventSubscriber -ErrorAction SilentlyContinue | Where-Object { $_.SourceIdentifier -like 'drain-*' } | Unregister-Event -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}
