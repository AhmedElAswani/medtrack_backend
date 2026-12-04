param([switch]$StopDatabase)

$ErrorActionPreference = 'Stop'

$BackendRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$ExpectedExecutable = [IO.Path]::GetFullPath(
    (Join-Path $BackendRoot 'bin\Debug\net10.0\MediTrack.Api.exe')
)
$StatePath = Join-Path $env:LOCALAPPDATA 'MedTrack\local-server\backend-process.json'
$DatabaseContainer = 'meditrack-local-dev-db-20261204'
$ComposeProject = 'medtrack-local-dev-20261204'
$DatabaseVolume = 'medtrack_local_dev_data_20261204'

function Invoke-Docker {
    param([Parameter(Mandatory = $true)][string[]]$DockerArguments)

    $docker = Get-Command docker -ErrorAction SilentlyContinue
    if ($null -ne $docker) {
        $output = & $docker.Source @DockerArguments 2>$null
    } else {
        $wsl = Get-Command wsl.exe -ErrorAction SilentlyContinue
        if ($null -eq $wsl) {
            throw 'Docker CLI is unavailable. No database container was stopped.'
        }
        $runningDistributions = (& $wsl.Source --list --running --quiet 2>$null | Out-String) -replace "`0", ''
        if ($LASTEXITCODE -ne 0 -or $runningDistributions -notmatch 'Ubuntu-24\.04') {
            throw 'Ubuntu-24.04 is not running. Start it with: wsl --distribution Ubuntu-24.04'
        }
        $output = & $wsl.Source -d 'Ubuntu-24.04' --exec docker @DockerArguments 2>$null
    }

    if ($LASTEXITCODE -ne 0) {
        throw "Docker '$($DockerArguments[0])' failed. No container or volume was deleted."
    }
    return (($output | Out-String) -replace "`0", '').Trim()
}

if (-not (Test-Path -LiteralPath $StatePath)) {
    Write-Host 'No Backend process started by start-local.ps1 is recorded. No Backend process was stopped.'
} else {
    $state = Get-Content -LiteralPath $StatePath -Raw | ConvertFrom-Json
    if ([string]$state.Executable -ne $ExpectedExecutable) {
        throw 'The recorded executable does not match this Backend repository. No process was stopped.'
    }

    $process = Get-Process -Id ([int]$state.ProcessId) -ErrorAction SilentlyContinue
    if ($null -eq $process) {
        Remove-Item -LiteralPath $StatePath -Force
        Write-Host 'The recorded Backend process is already stopped; stale state was removed.'
    } elseif ([IO.Path]::GetFullPath($process.Path) -ne $ExpectedExecutable -or
        $process.StartTime.ToUniversalTime().Ticks -ne [long]$state.StartTimeUtcTicks) {
        throw 'The recorded PID no longer identifies the Backend process started by this workflow. No process was stopped.'
    } else {
        Stop-Process -Id $process.Id
        Remove-Item -LiteralPath $StatePath -Force
        Write-Host "Stopped only Backend PID $($process.Id), which was started by start-local.ps1."
    }
}

if ($StopDatabase) {
    $template = '{{.Name}}|{{index .Config.Labels "com.docker.compose.project"}}|{{.State.Status}}|{{range .Mounts}}{{.Name}};{{end}}'
    $metadata = Invoke-Docker -DockerArguments @('inspect', '--format', $template, $DatabaseContainer)
    $parts = $metadata -split '\|', 4
    if ($parts.Count -ne 4 -or $parts[0].TrimStart('/') -ne $DatabaseContainer -or
        $parts[1] -ne $ComposeProject -or $parts[3] -notlike "*$DatabaseVolume*") {
        throw 'The named database container did not match the expected project and volume. It was not stopped.'
    }
    if ($parts[2] -eq 'running') {
        $null = Invoke-Docker -DockerArguments @('stop', $DatabaseContainer)
        Write-Host "Stopped existing database container $DatabaseContainer. Its volume was preserved."
    } else {
        Write-Host "Database container $DatabaseContainer is already stopped."
    }
    Write-Host 'Keep Ubuntu-24.04 active while Docker/WSL is needed; stopping this container does not stop WSL or remove its volume.'
}
