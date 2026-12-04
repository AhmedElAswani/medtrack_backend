$ErrorActionPreference = 'Stop'

$BackendRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$ApiPort = 5098
$DatabasePort = 5434
$DatabaseContainer = 'meditrack-local-dev-db-20261204'
$ComposeProject = 'medtrack-local-dev-20261204'
$DatabaseVolume = 'medtrack_local_dev_data_20261204'
$StateDirectory = Join-Path $env:LOCALAPPDATA 'MedTrack\local-server'
$StatePath = Join-Path $StateDirectory 'backend-process.json'
$ApiExecutable = Join-Path $BackendRoot 'bin\Debug\net10.0\MediTrack.Api.exe'

function Get-ApiListeners {
    @(Get-NetTCPConnection -State Listen -LocalPort $script:ApiPort -ErrorAction SilentlyContinue)
}

function Test-ApiReady {
    try {
        $response = Invoke-WebRequest -Uri "http://127.0.0.1:$script:ApiPort/swagger" -TimeoutSec 4 -UseBasicParsing
        return [int]$response.StatusCode -eq 200
    } catch {
        return $false
    }
}

function Test-DatabasePort {
    $result = Test-NetConnection -ComputerName 127.0.0.1 -Port $script:DatabasePort -WarningAction SilentlyContinue
    return $result.TcpTestSucceeded
}

function Get-WifiEndpoint {
    $address = Get-NetIPAddress -AddressFamily IPv4 -AddressState Preferred -ErrorAction SilentlyContinue |
        Where-Object { $_.InterfaceAlias -match 'Wi-Fi|WLAN' -and $_.IPAddress -notlike '169.254*' } |
        Select-Object -First 1
    if ($null -eq $address) {
        return $null
    }

    $profile = Get-NetConnectionProfile -InterfaceAlias $address.InterfaceAlias -ErrorAction SilentlyContinue |
        Select-Object -First 1
    [pscustomobject]@{
        Address = $address.IPAddress
        Category = if ($null -eq $profile) { 'Unknown' } else { [string]$profile.NetworkCategory }
    }
}

function Invoke-Docker {
    param([Parameter(Mandatory = $true)][string[]]$DockerArguments)

    $docker = Get-Command docker -ErrorAction SilentlyContinue
    if ($null -ne $docker) {
        $output = & $docker.Source @DockerArguments 2>$null
    } else {
        $wsl = Get-Command wsl.exe -ErrorAction SilentlyContinue
        if ($null -eq $wsl) {
            throw 'Docker CLI is unavailable. No container was created or changed.'
        }
        $runningDistributions = (& $wsl.Source --list --running --quiet 2>$null | Out-String) -replace "`0", ''
        if ($LASTEXITCODE -ne 0 -or $runningDistributions -notmatch 'Ubuntu-24\.04') {
            throw 'Ubuntu-24.04 is not running. Start it with: wsl --distribution Ubuntu-24.04'
        }
        $output = & $wsl.Source -d 'Ubuntu-24.04' --exec docker @DockerArguments 2>$null
    }

    if ($LASTEXITCODE -ne 0) {
        throw "Docker '$($DockerArguments[0])' failed. No container or volume was created or replaced."
    }
    return (($output | Out-String) -replace "`0", '').Trim()
}

function Ensure-ExistingDatabase {
    $template = '{{.Name}}|{{index .Config.Labels "com.docker.compose.project"}}|{{.State.Status}}|{{if .State.Health}}{{.State.Health.Status}}{{else}}no-healthcheck{{end}}|{{range .Mounts}}{{.Name}};{{end}}'
    $metadata = Invoke-Docker -DockerArguments @('inspect', '--format', $template, $script:DatabaseContainer)
    $parts = $metadata -split '\|', 5

    if ($parts.Count -ne 5 -or $parts[0].TrimStart('/') -ne $script:DatabaseContainer) {
        throw "Expected existing database container '$script:DatabaseContainer' was not verified."
    }
    if ($parts[1] -ne $script:ComposeProject -or $parts[4] -notlike "*$script:DatabaseVolume*") {
        throw 'Database container project or volume identity did not match; it was not started.'
    }

    if ($parts[2] -ne 'running') {
        $null = Invoke-Docker -DockerArguments @('start', $script:DatabaseContainer)
    }

    $deadline = (Get-Date).AddSeconds(120)
    do {
        Start-Sleep -Seconds 2
        $health = Invoke-Docker -DockerArguments @(
            'inspect',
            '--format',
            '{{if .State.Health}}{{.State.Health.Status}}{{else}}no-healthcheck{{end}}',
            $script:DatabaseContainer
        )
        if ($health -eq 'healthy') {
            break
        }
        if ($health -eq 'no-healthcheck') {
            throw 'The verified database container has no Docker health check; startup stopped.'
        }
    } while ((Get-Date) -lt $deadline)

    if ($health -ne 'healthy') {
        throw "PostgreSQL did not report healthy within 120 seconds (state: $health)."
    }
    if (-not (Test-DatabasePort)) {
        throw "PostgreSQL is healthy in Docker but host port 127.0.0.1:$script:DatabasePort is not reachable."
    }
    Write-Host "PostgreSQL container $script:DatabaseContainer reports healthy; host port 127.0.0.1:$script:DatabasePort is reachable."
}

function Write-ServiceUrls {
    param($WifiEndpoint)

    Write-Host "Windows API:          http://127.0.0.1:$script:ApiPort"
    Write-Host "Android Emulator API: http://10.0.2.2:$script:ApiPort"
    if ($null -ne $WifiEndpoint) {
        if ($WifiEndpoint.Category -eq 'Private') {
            Write-Host "Physical phone API:   http://$($WifiEndpoint.Address):$script:ApiPort"
        } else {
            Write-Warning "Wi-Fi is classified as $($WifiEndpoint.Category). Phone access is disabled until a trusted Wi-Fi network is classified Private."
        }
    } else {
        Write-Warning 'No Wi-Fi IPv4 address was found; no physical-phone URL is available.'
    }
    Write-Host "Swagger:              http://127.0.0.1:$script:ApiPort/swagger"
}

$listeners = @(Get-ApiListeners)
if ($listeners.Count -gt 0) {
    $listenerProcess = Get-CimInstance Win32_Process -Filter "ProcessId=$($listeners[0].OwningProcess)" -ErrorAction SilentlyContinue
    $expectedExecutable = [IO.Path]::GetFullPath($ApiExecutable)
    $actualExecutable = if ($null -eq $listenerProcess) { '' } else { [string]$listenerProcess.ExecutablePath }

    if ($actualExecutable -ne $expectedExecutable -or -not (Test-ApiReady)) {
        throw "Port $ApiPort is already in use by another or unverified process. It was left untouched."
    }

    if (Test-DatabasePort) {
        Write-Host "PostgreSQL host port 127.0.0.1:$DatabasePort accepts TCP connections."
        if (Get-Command docker -ErrorAction SilentlyContinue) {
            try {
                Ensure-ExistingDatabase
            } catch {
                Write-Warning "Docker health could not be verified: $($_.Exception.Message)"
            }
        } else {
            Write-Warning 'Docker health could not be inspected because the Windows Docker CLI is unavailable; the existing API was left untouched.'
        }
    } else {
        Write-Warning "PostgreSQL host port 127.0.0.1:$DatabasePort is not reachable."
    }
    Write-Warning "Backend PID $($listenerProcess.ProcessId) was already running; it was not restarted and is not owned by this script."
    Write-ServiceUrls -WifiEndpoint (Get-WifiEndpoint)
    return
}

Ensure-ExistingDatabase

$wifi = Get-WifiEndpoint
$urls = @("http://127.0.0.1:$ApiPort")
if ($null -ne $wifi -and $wifi.Category -eq 'Private') {
    $urls += "http://$($wifi.Address):$ApiPort"
} elseif ($null -ne $wifi) {
    Write-Warning "Wi-Fi is classified as $($wifi.Category); binding only to loopback to avoid exposing the API on that network."
}

if (-not (Test-Path -LiteralPath $ApiExecutable)) {
    & dotnet build (Join-Path $BackendRoot 'MediTrack.Api.csproj') --configuration Debug
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $ApiExecutable)) {
        throw 'Backend build failed; the API was not started.'
    }
}

if (Test-Path -LiteralPath $StatePath) {
    throw "A local server state file already exists at '$StatePath'. Run stop-local.ps1 and inspect that state before starting another instance."
}

$previousEnvironment = @{
    Environment = $env:ASPNETCORE_ENVIRONMENT
    Urls = $env:ASPNETCORE_URLS
}
try {
    $env:ASPNETCORE_ENVIRONMENT = 'Development'
    $env:ASPNETCORE_URLS = $urls -join ';'
    $process = Start-Process -FilePath $ApiExecutable -WorkingDirectory $BackendRoot -WindowStyle Hidden -PassThru
} finally {
    $env:ASPNETCORE_ENVIRONMENT = $previousEnvironment.Environment
    $env:ASPNETCORE_URLS = $previousEnvironment.Urls
}

$deadline = (Get-Date).AddSeconds(45)
do {
    Start-Sleep -Seconds 1
    $process.Refresh()
    if ($process.HasExited) {
        throw "Backend exited during startup (exit code $($process.ExitCode))."
    }
    $ready = Test-ApiReady
} while (-not $ready -and (Get-Date) -lt $deadline)

if (-not $ready) {
    Stop-Process -Id $process.Id -ErrorAction SilentlyContinue
    throw 'Backend did not respond at Swagger within 45 seconds; its exact started PID was stopped.'
}

New-Item -ItemType Directory -Path $StateDirectory -Force | Out-Null
$state = [pscustomobject]@{
    ProcessId = $process.Id
    StartTimeUtcTicks = $process.StartTime.ToUniversalTime().Ticks
    Executable = [IO.Path]::GetFullPath($ApiExecutable)
}
$state | ConvertTo-Json | Set-Content -LiteralPath $StatePath -Encoding UTF8

Write-Host 'Backend started in Development mode and Swagger returned HTTP 200.'
Write-ServiceUrls -WifiEndpoint $wifi
