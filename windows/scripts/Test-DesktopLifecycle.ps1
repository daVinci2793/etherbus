param(
    [Parameter(Mandatory)]
    [string]$ExecutablePath,
    [ValidateRange(1, 20)]
    [int]$Iterations = 3,
    [ValidateRange(0, 60)]
    [int[]]$DwellSeconds = @(0, 4)
)

$ErrorActionPreference = 'Stop'
$executable = (Resolve-Path -LiteralPath $ExecutablePath).Path
if (Get-Process EtherBus.UI -ErrorAction SilentlyContinue) {
    throw 'Close existing EtherBus windows before running desktop lifecycle acceptance.'
}

foreach ($dwell in $DwellSeconds) {
    for ($iteration = 1; $iteration -le $Iterations; $iteration++) {
        $process = Start-Process -FilePath $executable -PassThru
        try {
            $deadline = [DateTime]::UtcNow.AddSeconds(20)
            do {
                $process.Refresh()
                if ($process.HasExited) { throw "Desktop startup failed with exit code $($process.ExitCode)." }
                if ($process.MainWindowHandle -ne [IntPtr]::Zero) { break }
                Start-Sleep -Milliseconds 100
            } until ([DateTime]::UtcNow -ge $deadline)
            if ($process.MainWindowHandle -eq [IntPtr]::Zero -or -not $process.WaitForInputIdle(10000)) {
                throw 'The desktop window did not become responsive.'
            }
            if ($dwell -gt 0) { Start-Sleep -Seconds $dwell }
            $timer = [Diagnostics.Stopwatch]::StartNew()
            if (-not $process.CloseMainWindow() -or -not $process.WaitForExit(15000)) {
                throw "Desktop process $($process.Id) did not close within 15 seconds."
            }
            if ($process.ExitCode -ne 0) {
                throw "Desktop shutdown crashed with exit code $($process.ExitCode)."
            }
            [pscustomobject]@{
                Iteration = $iteration
                DwellSeconds = $dwell
                CloseMilliseconds = $timer.ElapsedMilliseconds
                ExitCode = $process.ExitCode
            }
        } finally {
            if (-not $process.HasExited) {
                $null = $process.CloseMainWindow()
                if (-not $process.WaitForExit(15000)) {
                    Write-Warning "Desktop process $($process.Id) remains open; investigate it before continuing."
                }
            }
            $process.Dispose()
        }
    }
}
