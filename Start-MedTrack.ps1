$ErrorActionPreference = 'Stop'

$BackendRoot = $PSScriptRoot
$DatabaseContainer = 'meditrack-local-dev-db-20261204'
$ComposeProject = 'medtrack-local-dev-20261204'
$DatabaseVolume = 'medtrack_local_dev_data_20261204'
$DatabasePort = 5434
$ApiPort = 5098
$ApiUrl = "http://0.0.0.0:$ApiPort"
$SwaggerUrl = "http://127.0.0.1:$ApiPort/swagger"
$ApiDll = Join-Path $BackendRoot 'bin\Debug\net10.0\MediTrack.Api.dll'
$WslDistribution = 'Ubuntu-24.04'
$LogDirectory = Join-Path $env:LOCALAPPDATA 'MedTrack\local-server'

function Invoke-WslDocker {
    param([Parameter(Mandatory = $true)][string[]]$DockerArguments)

    $output = & wsl.exe -d $script:WslDistribution --exec docker @DockerArguments 2>&1
    if ($LASTEXITCODE -ne 0) {
        $message = (($output | Out-String) -replace "`0", '').Trim()
        throw "Docker '$($DockerArguments[0])' failed through WSL. $message"
    }

    return (($output | Out-String) -replace "`0", '').Trim()
}

function Ensure-WslHostActive {
    $keepalive = @(Get-CimInstance Win32_Process -ErrorAction SilentlyContinue |
        Where-Object {
            $_.Name -eq 'wsl.exe' -and
            $_.CommandLine -match [regex]::Escape($script:WslDistribution) -and
            $_.CommandLine -match '/bin/sleep infinity'
        })
    if ($keepalive.Count -gt 0) {
        return
    }

    $process = Start-Process `
        -FilePath 'wsl.exe' `
        -ArgumentList "-d $WslDistribution --exec /bin/sleep infinity" `
        -WindowStyle Hidden `
        -PassThru
    Start-Sleep -Seconds 2
    if ($process.HasExited) {
        throw 'Could not keep the WSL Docker host active for PostgreSQL.'
    }
}

function Get-DatabaseMetadata {
    $template = '{{.Name}}|{{json .Config.Labels}}|{{.State.Status}}|{{if .State.Health}}{{.State.Health.Status}}{{else}}no-healthcheck{{end}}|{{range .Mounts}}{{.Name}};{{end}}'
    $metadata = Invoke-WslDocker -DockerArguments @(
        'inspect',
        '--format',
        $template,
        $script:DatabaseContainer
    )
    $parts = $metadata -split '\|', 5

    if ($parts.Count -ne 5 -or $parts[0].TrimStart('/') -ne $script:DatabaseContainer) {
        throw "The existing PostgreSQL container '$script:DatabaseContainer' could not be verified."
    }
    $labels = $parts[1] | ConvertFrom-Json
    if ($labels.'com.docker.compose.project' -ne $script:ComposeProject -or $parts[4] -notlike "*$script:DatabaseVolume*") {
        throw 'The PostgreSQL container project or volume did not match the expected local Development database. No container was started.'
    }

    return @($parts[0], $labels.'com.docker.compose.project', $parts[2], $parts[3], $parts[4])
}

function Test-ApiReady {
    try {
        $response = Invoke-WebRequest -Uri $script:SwaggerUrl -TimeoutSec 4 -UseBasicParsing
        return [int]$response.StatusCode -eq 200
    } catch {
        return $false
    }
}

function Test-DatabasePort {
    return [bool](Test-NetConnection -ComputerName 127.0.0.1 `
        -Port $script:DatabasePort `
        -InformationLevel Quiet `
        -WarningAction SilentlyContinue)
}

try {
    Ensure-WslHostActive
    $container = Get-DatabaseMetadata
    if ($container[2] -ne 'running') {
        Write-Host "Starting existing PostgreSQL container '$DatabaseContainer'..."
        $null = Invoke-WslDocker -DockerArguments @('start', $DatabaseContainer)
    }

    $deadline = (Get-Date).AddSeconds(120)
    do {
        Start-Sleep -Seconds 2
        $container = Get-DatabaseMetadata
        if ($container[2] -eq 'running' -and $container[3] -eq 'healthy' -and (Test-DatabasePort)) {
            break
        }
    } while ((Get-Date) -lt $deadline)

    if ($container[2] -ne 'running' -or $container[3] -ne 'healthy') {
        throw "PostgreSQL container did not become healthy within 120 seconds (state: $($container[2]), health: $($container[3]))."
    }
    if (-not (Test-DatabasePort)) {
        throw "PostgreSQL is healthy in Docker, but 127.0.0.1:$DatabasePort is not reachable."
    }
    Write-Host "PostgreSQL is healthy and accepting connections on 127.0.0.1:$DatabasePort."

    $listeners = @(Get-NetTCPConnection -State Listen -LocalPort $ApiPort -ErrorAction SilentlyContinue)
    if ($listeners.Count -gt 0) {
        if (-not (Test-ApiReady)) {
            throw "Port $ApiPort is occupied, but Swagger is not responding. The existing process was left untouched."
        }
        Write-Host "Backend already responds on port $ApiPort; reusing the existing process."
        Start-Process $SwaggerUrl
        return
    }

    if (-not (Test-Path -LiteralPath $ApiDll -PathType Leaf)) {
        throw "Backend DLL not found: $ApiDll. Build the Debug API before running this script."
    }

    New-Item -ItemType Directory -Path $LogDirectory -Force | Out-Null
    $stdoutLog = Join-Path $LogDirectory 'backend.stdout.log'
    $stderrLog = Join-Path $LogDirectory 'backend.stderr.log'
    $previousAspNetCoreEnvironment = $env:ASPNETCORE_ENVIRONMENT
    $previousDotNetEnvironment = $env:DOTNET_ENVIRONMENT
    try {
        $env:ASPNETCORE_ENVIRONMENT = 'Development'
        $env:DOTNET_ENVIRONMENT = 'Development'
        $backendProcess = Start-Process `
            -FilePath 'dotnet.exe' `
            -ArgumentList "`"$ApiDll`" --urls `"$ApiUrl`"" `
            -WorkingDirectory $BackendRoot `
            -WindowStyle Hidden `
            -RedirectStandardOutput $stdoutLog `
            -RedirectStandardError $stderrLog `
            -PassThru
    } finally {
        $env:ASPNETCORE_ENVIRONMENT = $previousAspNetCoreEnvironment
        $env:DOTNET_ENVIRONMENT = $previousDotNetEnvironment
    }

    $deadline = (Get-Date).AddSeconds(60)
    do {
        Start-Sleep -Seconds 1
        $backendProcess.Refresh()
        if ($backendProcess.HasExited) {
            throw "Backend exited during startup (exit code $($backendProcess.ExitCode)). Logs: $stdoutLog and $stderrLog"
        }
        $ready = Test-ApiReady
    } while (-not $ready -and (Get-Date) -lt $deadline)

    if (-not $ready) {
        throw "Backend did not respond at Swagger within 60 seconds. It was not stopped. Logs: $stdoutLog and $stderrLog"
    }

    Write-Host "Backend started in Development mode (PID $($backendProcess.Id))."
    Write-Host "Swagger is ready at $SwaggerUrl"
    Start-Process $SwaggerUrl
} catch {
    Write-Error "MedTrack startup failed: $($_.Exception.Message)"
    exit 1
}
