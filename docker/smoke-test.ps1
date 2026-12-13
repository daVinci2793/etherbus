param(
    [Parameter(Mandatory)]
    [string]$Image
)

$ErrorActionPreference = "Stop"
$container = (docker run --detach --rm $Image).Trim()
if ($LASTEXITCODE -ne 0 -or -not $container) { throw "Container startup failed." }
try {
    $ready = $false
    for ($attempt = 0; $attempt -lt 30; $attempt++) {
        docker exec $container /app/EtherBus.Service --health-check 2>$null | Out-Null
        if ($LASTEXITCODE -eq 0) { $ready = $true; break }
        if ((docker inspect --format '{{.State.Running}}' $container 2>$null) -ne "true") {
            throw "The daemon exited before becoming ready."
        }
        Start-Sleep -Milliseconds 250
    }
    if (-not $ready) { throw "The daemon did not become ready within the bounded startup window." }

    docker exec $container sh -c 'gid=$(getent group etherbus | cut -d: -f3); setpriv --reuid=10001 --regid=10001 --groups="$gid" /app/EtherBus.Service --health-check'
    if ($LASTEXITCODE -ne 0) { throw "Supplementary etherbus group member could not use IPC." }
    docker exec --user 10002:10002 $container /app/EtherBus.Service --health-check 2>$null | Out-Null
    if ($LASTEXITCODE -eq 0) { throw "Unrelated user unexpectedly accessed IPC." }
    docker exec $container sh -c 'gid=$(getent group etherbus | cut -d: -f3); setpriv --reuid=10001 --regid=10001 --groups="$gid" test ! -r /var/lib/etherbus/gamepad.key'
    if ($LASTEXITCODE -ne 0) { throw "IPC group member could read the pairing key." }
    $socketMode = (docker exec $container stat --format=%a /run/etherbus/control.sock).Trim()
    $keyMode = (docker exec $container stat --format=%a /var/lib/etherbus/gamepad.key).Trim()
    if ($socketMode -ne "660" -or $keyMode -ne "600") { throw "Unexpected socket or key permissions." }
    Write-Output "Linux IPC: supplementary group accepted, unrelated user rejected, pairing key private."
}
finally {
    docker stop --time 10 $container | Out-Null
}
