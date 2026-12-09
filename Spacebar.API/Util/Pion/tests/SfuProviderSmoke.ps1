#!/usr/bin/env pwsh
# Smoke test for the native SFU provider wiring: builds Spacebar.Sfu, starts it on a
# temporary AF_UNIX socket, then drives the real PionIpcClient/PionSignalingAdapter through
# Spacebar.Pion.Verify. It asserts (a) a ping/pong round trip and (b) that the compact offer
# answer uses the SFU answer's candidate port (not the configured port) and its codec.
# No media is negotiated, so no aiortc is needed.
[CmdletBinding()]
param([string]$Configuration = "Debug", [string]$SfuDll = "")

$ErrorActionPreference = "Stop"

# tests -> Pion -> Util -> API -> spacebar-cs-snapshot
$root = (Resolve-Path (Join-Path $PSScriptRoot "../../../..")).Path
$work = Join-Path ([System.IO.Path]::GetTempPath()) ("sfu" + [guid]::NewGuid().ToString("N").Substring(0, 8))
New-Item -ItemType Directory -Path $work | Out-Null
$socket = Join-Path $work "ipc.sock"
$sfuProcess = $null
# Deliberately outside the SFU's range: the compact answer must not keep this value.
$configuredPort = 5000
$portMin = 52000
$portMax = 52100
try {
    if ($SfuDll) {
        $sfuDllPath = (Resolve-Path $SfuDll -ErrorAction Stop).Path
        Write-Host "Using prebuilt Spacebar.Sfu: $sfuDllPath"
    }
    else {
        Write-Host "Building Spacebar.Sfu ($Configuration) ..."
        dotnet build (Join-Path $root "Spacebar.Sfu/Spacebar.Sfu.csproj") -c $Configuration --artifacts-path (Join-Path $work "sfu-artifacts") | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Spacebar.Sfu build failed." }
        $sfuDllPath = (Get-ChildItem -Path (Join-Path $work "sfu-artifacts") -Recurse -Filter "Spacebar.Sfu.dll" | Select-Object -First 1).FullName
    }
    Write-Host "Building the Pion verify harness ($Configuration) ..."
    dotnet build (Join-Path $root "Spacebar.API/Util/Pion/tests/Spacebar.Pion.Verify/Spacebar.Pion.Verify.csproj") -c $Configuration --artifacts-path (Join-Path $work "harness-artifacts") | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Spacebar.Pion.Verify build failed." }

    $harnessDll = Get-ChildItem -Path (Join-Path $work "harness-artifacts") -Recurse -Filter "Spacebar.Pion.Verify.dll" | Select-Object -First 1
    if (-not $sfuDllPath -or -not $harnessDll) { throw "Could not locate the built assemblies." }

    $sfuOut = Join-Path $work "sfu.out"
    $sfuErr = Join-Path $work "sfu.err"
    $sfuProcess = Start-Process -FilePath "dotnet" -PassThru -WindowStyle Hidden `
        -ArgumentList @($sfuDllPath, "--ipc", $socket, "--public-ip", "127.0.0.1", "--port-min", "$portMin", "--port-max", "$portMax") `
        -RedirectStandardOutput $sfuOut -RedirectStandardError $sfuErr

    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    while (-not (Test-Path $socket)) {
        if ($sfuProcess.HasExited) { throw "Spacebar.Sfu exited before creating the IPC socket:`n$(Get-Content $sfuOut -Raw -ErrorAction SilentlyContinue)`n$(Get-Content $sfuErr -Raw -ErrorAction SilentlyContinue)" }
        if ([DateTime]::UtcNow -gt $deadline) { throw "Timed out waiting for the IPC socket at $socket." }
        Start-Sleep -Milliseconds 200
    }

    $offerSdp = @(
        'v=0'
        'o=- 1 1 IN IP4 0.0.0.0'
        's=-'
        't=0 0'
        'a=ice-ufrag:abcd'
        'a=ice-pwd:abcdefghijklmnopqrstuvwx'
        'a=fingerprint:sha-256 AA:BB:CC:DD'
        'a=setup:actpass'
        'm=audio 9 UDP/TLS/RTP/SAVPF 111'
        'a=mid:0'
        'a=sendrecv'
        'a=rtpmap:111 opus/48000/2'
        'm=video 9 UDP/TLS/RTP/SAVPF 103 104'
        'a=mid:1'
        'a=sendrecv'
        'a=rtpmap:103 H264/90000'
        'a=rtpmap:104 rtx/90000'
        'a=fmtp:104 apt=103'
    ) -join "`n"

    $commands = @(
        (@{ cmd = 'ping'; id = 'probe' } | ConvertTo-Json -Compress),
        (@{ cmd = 'join'; id = 'join'; room = 'r1'; user = 'u1'; type = 'guild-voice' } | ConvertTo-Json -Compress),
        (@{ cmd = 'offer'; id = 'offer'; sdp = $offerSdp; codecs = @(
            @{ name = 'opus'; payloadType = 111 },
            @{ name = 'H264'; payloadType = 103; rtxPayloadType = 104 }
        ) } | ConvertTo-Json -Compress -Depth 5)
    )
    $commandsFile = Join-Path $work "commands.ndjson"
    $commands | Set-Content -Path $commandsFile -Encoding utf8
    $harnessErr = Join-Path $work "harness.err"
    $output = Get-Content $commandsFile | & dotnet $harnessDll.FullName $socket 127.0.0.1 $configuredPort 2> $harnessErr
    $replies = @($output | Where-Object { $_ -and $_.Trim() } | ForEach-Object { $_ | ConvertFrom-Json })
    $detail = ($replies | ConvertTo-Json -Depth 5 -Compress)

    $pingReply = $replies | Where-Object { $_.id -eq 'probe' } | Select-Object -First 1
    if (-not $pingReply -or $pingReply.pong -ne 'pong') {
        throw "PionIpcClient did not receive a pong. Replies: $detail`nHarness stderr:`n$(Get-Content $harnessErr -Raw -ErrorAction SilentlyContinue)`nSFU log:`n$(Get-Content $sfuOut -Raw -ErrorAction SilentlyContinue)`n$(Get-Content $sfuErr -Raw -ErrorAction SilentlyContinue)"
    }

    $offerReply = $replies | Where-Object { $_.id -eq 'offer' } | Select-Object -First 1
    if (-not $offerReply -or -not $offerReply.sdp) {
        throw "Offer did not return a compact answer. Replies: $detail`nHarness stderr:`n$(Get-Content $harnessErr -Raw -ErrorAction SilentlyContinue)`nSFU log:`n$(Get-Content $sfuOut -Raw -ErrorAction SilentlyContinue)`n$(Get-Content $sfuErr -Raw -ErrorAction SilentlyContinue)"
    }

    $mAudio = [regex]::Match($offerReply.sdp, 'm=audio (\d+) ICE/SDP')
    $candidate = [regex]::Match($offerReply.sdp, 'a=candidate:\S+ \d+ \w+ \d+ \S+ (\d+) typ host')
    $rtcp = [regex]::Match($offerReply.sdp, 'a=rtcp:(\d+)')
    if (-not $mAudio.Success -or -not $candidate.Success -or -not $rtcp.Success) { throw "Compact answer is missing m=audio/rtcp/candidate: $($offerReply.sdp)" }

    $answerPort = [int]$mAudio.Groups[1].Value
    $candidatePort = [int]$candidate.Groups[1].Value
    if ($answerPort -ne $candidatePort) { throw "Compact m=audio port $answerPort != candidate port $candidatePort." }
    if ($answerPort -eq $configuredPort) { throw "Compact answer still used the configured port $configuredPort instead of the SFU candidate port." }
    if ($answerPort -lt $portMin -or $answerPort -gt $portMax) { throw "Compact answer port $answerPort is outside the SFU range $portMin-$portMax." }
    if ([int]$rtcp.Groups[1].Value -ne $answerPort) { throw "a=rtcp port $($rtcp.Groups[1].Value) != m=audio port $answerPort." }
    if ($offerReply.selectedVideoCodec -ne 'H264') { throw "Expected H264 from the answer's video rtpmap, got '$($offerReply.selectedVideoCodec)'." }

    Write-Host "PASS: ping/pong round trip; compact answer used SFU candidate port $answerPort (not $configuredPort) and codec $($offerReply.selectedVideoCodec)."
}
finally {
    if ($sfuProcess -and -not $sfuProcess.HasExited) { Stop-Process -Id $sfuProcess.Id -Force -ErrorAction SilentlyContinue }
    Remove-Item -Path $work -Recurse -Force -ErrorAction SilentlyContinue
}