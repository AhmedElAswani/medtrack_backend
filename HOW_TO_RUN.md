# MedTrack local development

This guide runs the existing local Backend and the two independent Flutter apps.
It does not create or reset a database, apply migrations, provision accounts, or
change credentials.

## Current local configuration

- Backend: .NET 10 API, HTTP port `5098`.
- PostgreSQL: existing database `medtrack_local_dev_20261204`, expected container
  `meditrack-local-dev-db-20261204`, volume `medtrack_local_dev_data_20261204`,
  host binding `127.0.0.1:5434`.
- Compose project: `medtrack-local-dev-20261204`.
- Company App and Representative App share the Backend API but use different
  role-specific endpoints.
- The database is host-loopback-only. Do not change its binding or expose it to
  the LAN.

The checked-in HTTP launch profile uses port `5097`, while the verified local
Backend process listens on `5098`. Use `start-local.ps1` or an explicit
`ASPNETCORE_URLS` override for this local environment; do not stop or change an
unrelated service on port `5097`.

The checked-in `compose.yaml` has different default host ports (`5433` for the
database and `5097` for its API service). The local environment above is
different. The startup script therefore targets and verifies the named existing
database container directly; it never runs `docker compose up`, creates a
replacement container, or changes the volume.

## Prerequisites

- .NET SDK compatible with the API's `net10.0` target. Check with
  `dotnet --list-sdks` and `dotnet --version`.
- Docker Desktop for Windows or a Docker CLI connected to the existing
  Docker/WSL engine. Check with `docker version` and `docker ps`.
- Flutter and Dart. Check with `flutter --version` and `dart --version`.
- Android Studio and Android SDK for Android builds/emulators.
- Visual Studio with the Desktop development with C++ workload for Windows
  desktop builds.
- VS Code is optional.

Local Backend secrets are read through the configured ASP.NET Core Development
configuration/User Secrets. Do not paste their values into source files,
scripts, or chat.

## Start Docker Desktop and WSL

Check WSL without changing its configuration:

```powershell
wsl --status
wsl --list --verbose
```

If `Ubuntu-24.04` is stopped, open it with:

```powershell
wsl --distribution Ubuntu-24.04
```

Docker Desktop was not found at its standard install path during the latest
check, and no Windows Docker CLI, service, or process was available. If Docker
Desktop is installed elsewhere, start it from the Windows Start menu and wait
until it reports that the Engine is running. If it is not installed, install
Docker Desktop for Windows first. In Docker Desktop settings, use the WSL 2
engine and enable WSL integration for `Ubuntu-24.04`.

Verify the Engine from PowerShell before starting the local Backend:

```powershell
docker version
docker ps
```

`docker version` must show both Client and Server. Do not run `docker compose
up` for this environment; the startup script validates and uses only the
existing named database container and volume. If Docker is available only
inside Ubuntu, verify `docker version` there as well. A WSL Docker command
timed out during the latest check, so that path is not currently verified.

## Start the local Backend

Open PowerShell in the Backend repository:

```powershell
cd C:\Users\aswan\Downloads\MediTrack\MediTrack
powershell -ExecutionPolicy Bypass -File .\scripts\start-local.ps1
```

The script:

1. Checks whether this Backend is already responding on port `5098`. If so, it
   leaves that process alone and does not launch a duplicate.
2. Otherwise, verifies the existing container name, Compose project label, and
   mounted volume before it can run `docker start` on that container.
3. Waits for Docker to report the PostgreSQL health check as `healthy`, then
   checks `127.0.0.1:5434`.
4. Starts the existing Backend executable in Development mode. A newly started
   Backend binds to loopback and, only when Windows classifies the active Wi-Fi
   as Private, that Wi-Fi IPv4 address. It records only its own PID and start
   time for the matching stop script.

If Docker cannot be reached, the container identity differs, the health check
fails, or port `5098` belongs to another process, the script stops without
creating, replacing, or stopping a resource. It does not run migrations.

At the latest check, the existing `MediTrack.Api.exe` was listening on
`0.0.0.0:5098`; Swagger returned HTTP `200` from both loopback and the laptop's
Wi-Fi address. The checked-in launch profile sets `Development` and port
`5097`; the active process environment was not independently inspected. The
startup script explicitly sets `Development` and the selected port when it
starts a new process. Host port `127.0.0.1:5434` accepted TCP and is owned by
WSL's `wslrelay.exe`, but this does not verify PostgreSQL health or database
identity.
The Docker container, volume, and database identity/health remain **unverified**:
the Windows Docker CLI/Desktop was unavailable, and a Docker command executed
through the running WSL distro timed out. The start script detects this already
running Backend and leaves it untouched. Before the Backend needs to be started
again, make Docker available using the steps above; then rerun the script so it
can validate the existing container and volume.

## Verify PostgreSQL and the API

```powershell
Test-NetConnection 127.0.0.1 -Port 5434
Invoke-WebRequest http://127.0.0.1:5098/swagger -UseBasicParsing
```

Swagger should return HTTP `200`. The checked-in server currently uses
`http://127.0.0.1:5098/swagger`. Do not infer database health solely from
Swagger; when Docker is available, the startup script checks the container's
PostgreSQL health status.

Unauthenticated requests to protected routes should return `401`:

```powershell
Invoke-WebRequest http://127.0.0.1:5098/api/company-admin/dashboard -UseBasicParsing
Invoke-WebRequest http://127.0.0.1:5098/api/representative/tasks -UseBasicParsing
```

Both routes returned `401 UNAUTHENTICATED` during local verification. Use
authorized accounts for authenticated workflows; this guide does not provide
invented credentials.

## Authorized test accounts

No usable demo or test-account credentials were found in the current
documentation. The Backend's company-provisioning endpoint requires an existing
`SystemAdmin` account, and representative creation requires an authorized
`CompanyAdmin` account. These endpoints do not provide a bootstrap login, and
no users were created during verification.

To run authenticated workflows, use valid existing `CompanyAdmin` and
`Representative` credentials, or have an authorized `SystemAdmin` provision
the required non-production company/account after the database identity is
verified. Keep credentials in an approved local secret store; do not paste
them into source code or chat.

## One-time Development company bootstrap

The Backend includes a local console-only bootstrap for creating the first
Company and Company Admin. It does not expose an HTTP endpoint and never runs
during normal API startup. The command refuses to run outside `Development`,
unless explicitly enabled, or if its local completion marker already exists.
It uses `UserManager.CreateAsync(user, password)` so ASP.NET Identity stores
only the password hash, and creates the Company and Company Admin in one
transaction.

Before running it:

1. Start Docker Desktop and verify the existing database container is healthy,
   its Compose project and mounted volume match the existing local environment,
   and `127.0.0.1:5434` is reachable. Do not create/recreate a container,
   volume, or database.
2. Configure the existing `ConnectionStrings:DefaultConnection` and these
   `Bootstrap` settings through ASP.NET User Secrets or environment variables:
   `Enabled`, `ExpectedDatabase`, `CompanyName`, `TimeZoneId`, `AdminEmail`,
   `AdminFullName`, `InitialPassword`, and `Secret`.
3. Use the existing target database name for `ExpectedDatabase`. The runner
   requires a loopback connection on port `5434` and checks the live database
   name and database user before proceeding. It stops if the expected database
   does not match.
4. Ensure PostgreSQL client tools `pg_dump` and `pg_restore` are installed and
   available in `PATH`. Before any database write, the command creates a
   custom-format backup under
   `%LOCALAPPDATA%\MedTrack\backups` and verifies it with `pg_restore --list`.
   If identity verification or backup verification fails, no database writes
   are made.
5. Set `Bootstrap:Secret` to a separate random secret of at least 32
   characters. The command prompts for it without echoing input. Keep the
   initial password and bootstrap secret out of command history, source files,
   and logs. A company name or admin email conflict stops without modifying
   existing records.

Run the command from an interactive PowerShell terminal in the Backend
repository:

```powershell
cd C:\Users\aswan\Downloads\MediTrack\MediTrack
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:Bootstrap__Enabled = 'true'
dotnet run --project .\MediTrack.Api.csproj -- --bootstrap-company-admin
```

The command reports the verified database identity and backup path before
provisioning. On success it prints the new company ID and admin email (never
the password or secret), writes a machine-local completion marker under
`%LOCALAPPDATA%\MedTrack\bootstrap`, and refuses future bootstrap attempts.
Immediately remove `Bootstrap:Enabled`, `Bootstrap:Secret`, and
`Bootstrap:InitialPassword` from local configuration after success. No
migrations are applied. Do not run this command until Docker, database
identity, and backup prerequisites are independently confirmed.

## Representative invitations and password setup

An authenticated Company Admin can add a representative with their name and
email from the Company App. The API creates a pending account and a
single-use invitation that expires after 48 hours. The representative sets
their password on the Backend-hosted page; no password is sent by email.
Invitation state is stored in the existing ASP.NET Identity user-token table,
so this workflow does not require a database migration.

For local Development, the password setup page is
`http://127.0.0.1:5098/invitation/`. If SMTP is not configured, the API reports
that delivery is manual and returns the one-time link only in Development; the
Company App displays it for secure delivery to the intended representative.
Do not share that link in logs, tickets, or public channels. Outside
Development, no manual link is returned.

The loopback URL is reachable only from the laptop. For a Development
invitation opened on a physical phone, set `InvitationEmail:BaseUrl` to
`http://<LAPTOP_WIFI_IPV4>:5098/invitation` and ensure the laptop API is safely
reachable over the trusted LAN as described in **Run on a physical Android
phone**. Do not send the loopback link to a phone.

To enable email, configure these ASP.NET Core settings using User Secrets for
local development or the host's approved secret manager/environment variables:

- `InvitationEmail:Smtp:Host`
- `InvitationEmail:Smtp:Port` (defaults to `587`)
- `InvitationEmail:Smtp:UserName` (if required by the provider)
- `InvitationEmail:Smtp:Password` (if required; keep it in a secret store)
- `InvitationEmail:Smtp:EnableSsl` (defaults to `true`; authenticated SMTP
  requires TLS)
- `InvitationEmail:FromAddress`
- `InvitationEmail:FromName` (optional; defaults to `MedTrack`)
- `InvitationEmail:BaseUrl`

Set `InvitationEmail:BaseUrl` to the public password-setup page URL. It must
use HTTPS outside Development. Do not put SMTP credentials in `appsettings`,
source control, command history, or chat. Email is not considered delivered
unless the API reports `sent`; configure and verify a real provider before
relying on email delivery.

## Run the apps on Windows

In separate PowerShell terminals:

```powershell
cd C:\projects\medtrack_company_app
flutter pub get
flutter run -d windows --dart-define=MEDTRACK_API_BASE_URL=http://127.0.0.1:5098
```

```powershell
cd C:\projects\medtrack_representative_app
flutter pub get
flutter run -d windows --dart-define=MEDTRACK_API_BASE_URL=http://127.0.0.1:5098
```

The `--dart-define` value takes priority over each app's default. No credentials
are required to reach the login screen; authenticated API calls still require
valid authorized credentials.

## Run on an Android Emulator

Start an emulator in Android Studio or with `flutter emulators`, then check its
device ID with `flutter devices`. `10.0.2.2` is the Android Emulator's special
address for the host computer; it is not the physical-phone address.

```powershell
cd C:\projects\medtrack_company_app
flutter run -d <emulator-id> --dart-define=MEDTRACK_API_BASE_URL=http://10.0.2.2:5098
```

```powershell
cd C:\projects\medtrack_representative_app
flutter run -d <emulator-id> --dart-define=MEDTRACK_API_BASE_URL=http://10.0.2.2:5098
```

Use Debug builds for local HTTP testing. Android cleartext access is enabled in
Debug manifests only; Release remains subject to Android's normal cleartext
policy.

## Run on a physical Android phone

1. Connect the phone and laptop to the same trusted private Wi-Fi network.
2. Check the laptop address:

   ```powershell
   Get-NetIPAddress -AddressFamily IPv4 |
     Where-Object { $_.InterfaceAlias -match 'Wi-Fi|WLAN' -and $_.IPAddress -notlike '169.254*' }
   ```

3. Confirm Windows classifies that trusted network as `Private`:

   ```powershell
   Get-NetConnectionProfile | Select-Object InterfaceAlias,NetworkCategory
   ```

4. Only after you confirm the Wi-Fi is trusted, Windows reports `Private`, and
   you explicitly authorize this change, use elevated PowerShell to add an
   inbound rule limited to the Private profile and local subnet:

   ```powershell
   New-NetFirewallRule -DisplayName 'MedTrack API TCP 5098 - Private LAN' `
     -Direction Inbound -Action Allow -Protocol TCP -LocalPort 5098 `
     -Profile Private -RemoteAddress LocalSubnet
   ```

   Do not run this command without that confirmation and authorization. Do not
   change an untrusted Wi-Fi network to Private or add a Public-profile rule.
   This rule is for the API only; PostgreSQL stays on `127.0.0.1:5434`.

5. Use `http://<LAPTOP_WIFI_IPV4>:5098` as the API URL on the phone. For the
   currently detected address, that is `http://192.168.1.20:5098`. The address
   may change when DHCP renews.
6. Run each app in Debug:

   ```powershell
   flutter run -d <phone-device-id> --dart-define=MEDTRACK_API_BASE_URL=http://192.168.1.20:5098
   ```

The Backend already runs as a Windows process and listens on `0.0.0.0:5098`,
so no WSL2 API port-forward is required. PostgreSQL's host listener is
`127.0.0.1:5434` and must remain loopback-only. Swagger returned HTTP `200`
when requested from this laptop through its Wi-Fi address; that is not a
physical-phone test, and no real phone request has been received or verified.

The latest check found Wi-Fi IPv4 `192.168.1.20/24`, classified as **Public**.
The Public firewall profile is enabled with inbound traffic blocked by default,
but two enabled inbound rules named `meditrack.api.exe` also exist for this
Backend executable. Both apply to the **Public** profile and allow TCP or UDP
on any local port/address from any remote address. These broad exceptions
override the default block for this application; do not treat the current
Public network as protected by the default alone.

Before any phone testing, an administrator must review and disable those two
Public-profile rules for the exact Backend executable, then add only the
Private-profile, LocalSubnet-only TCP rule shown above after the network is
confirmed trusted and the change is explicitly authorized. The current
PowerShell session is not elevated. No Firewall or profile changes were made,
so physical-phone access is **not ready**.

For an authorized administrator to review the existing exceptions, open
`wf.msc`, select **Inbound Rules**, and inspect both `meditrack.api.exe` rules.
Confirm the Program path is this repository's `MediTrack.Api.exe`, the Profile
is Public, and the rules allow TCP/UDP with unrestricted ports and addresses.
Disable those exact Public-profile rules before allowing the API on a Private
LAN. Do not disable unrelated rules.

If you confirm that this is a trusted Wi-Fi network and explicitly authorize
changing its profile, first have an administrator review the existing
`meditrack.api.exe` rules. Then run this from elevated PowerShell and verify
the profile before adding the Private-only API rule above:

```powershell
Set-NetConnectionProfile -InterfaceAlias 'Wi-Fi' -NetworkCategory Private
Get-NetConnectionProfile -InterfaceAlias 'Wi-Fi'
```

## Stop the Backend safely

```powershell
cd C:\Users\aswan\Downloads\MediTrack\MediTrack
powershell -ExecutionPolicy Bypass -File .\scripts\stop-local.ps1
```

The stop script only stops the exact Backend executable and PID recorded by
`start-local.ps1`, after checking its executable path and process start time.
If the Backend was already running before the start script was used, no state
file is created and the stop script will leave it alone. The PostgreSQL
container is not stopped by default. The optional `-StopDatabase` switch stops
only the named container after verifying its Compose project and mounted
volume; it preserves the volume. Do not use that switch until Docker is
available and the container identity has been confirmed.

## What must remain running

- The existing PostgreSQL container and its existing volume.
- The Backend API process.
- For a phone test, the laptop must remain awake, connected to the same trusted
  Wi-Fi network, and reachable at its current Wi-Fi IPv4 address.
- Docker/WSL must remain available if PostgreSQL needs to be started.

The laptop is only a local development server; the API is not guaranteed to be
available after it sleeps, shuts down, disconnects, or stops WSL/Docker.

## App branding

The supplied source logo images are:

- Company App: `C:\projects\medtrack_company_app\assets\branding\company_logo.png`
- Representative App: `C:\projects\medtrack_representative_app\assets\branding\representative_logo.png`

Each app's Android launcher images are under
`android\app\src\main\res\mipmap-*`; Windows uses
`windows\runner\resources\app_icon.ico`. These are separate app identities.

## Build outputs

Windows Release executables:

- Company App:
  `C:\projects\medtrack_company_app\build\windows\x64\runner\Release\medtrack_company_app.exe`
- Representative App:
  `C:\projects\medtrack_representative_app\build\windows\x64\runner\Release\medtrack_representative_app.exe`

Android Debug APKs (use these for local HTTP testing):

- Company App:
  `C:\projects\medtrack_company_app\build\app\outputs\flutter-apk\app-debug.apk`
- Representative App:
  `C:\projects\medtrack_representative_app\build\app\outputs\flutter-apk\app-debug.apk`

These APKs were built without `MEDTRACK_API_BASE_URL`; Android's source default
is therefore the Emulator host URL `10.0.2.2:5098` (the Company App can also
retain a previously saved URL). To run on a physical phone, use the explicit
Wi-Fi URL in the commands above; `flutter run` rebuilds and installs with that
define. Alternatively, build a phone-specific Debug APK with
`flutter build apk --debug --dart-define=MEDTRACK_API_BASE_URL=http://<LAPTOP_WIFI_IPV4>:5098`.
No phone-specific APK has been built or tested.

Existing Android Release APKs:

- Company App:
  `C:\projects\medtrack_company_app\build\app\outputs\flutter-apk\app-release.apk`
- Representative App:
  `C:\projects\medtrack_representative_app\build\app\outputs\flutter-apk\app-release.apk`

The existing Release APKs were not rebuilt for the supplied logo update. The
Windows Release executables and Android Debug APKs above were built with the
current app assets.

Release builds do not enable cleartext HTTP. Use HTTPS for Release distribution;
use Debug builds for the local HTTP URLs above.

## Troubleshooting

- **API connection refused:** Check `http://127.0.0.1:5098/swagger`, the
  Backend process, and port `5098`. Do not stop or change an unrelated process
  on port `5097`.
- **Phone cannot connect:** Confirm both devices share the same trusted Wi-Fi,
  Windows reports `Private`, the current Wi-Fi IPv4 is correct, the Private +
  LocalSubnet firewall rule exists, and the Backend has a Wi-Fi binding.
  `10.0.2.2` is for the emulator only.
- **Unexpected inbound access:** The checked system had broad Public-profile
  `meditrack.api.exe` allow rules. Have an administrator review and disable
  those exact rules before exposing the API on a trusted Private LAN; do not
  add a Public-profile rule.
- **Database unavailable:** Check host TCP port `5434` and Docker health. The
  configured container/volume must match the expected existing identities;
  never use `docker compose up` against the checked-in defaults for this
  environment.
- **401 Unauthorized:** The app reached an authenticated route without a valid
  session. Sign in with an authorized account; do not bypass auth.
- **403 Forbidden:** The account is authenticated but lacks permission for
  that action or resource.
- **Release APK cannot call local HTTP:** Expected; Release has no development
  cleartext exception. Use Debug for local testing and HTTPS for Release.
- **Missing Windows device/build tools:** Run `flutter doctor -v` and install
  the Windows desktop C++ workload in Visual Studio.
