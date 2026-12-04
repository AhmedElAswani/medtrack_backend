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

The checked-in `compose.yaml` has different default host ports (`5433` for the
database and `5097` for its API service). The local environment above is
different. The startup script therefore targets and verifies the named existing
database container directly; it never runs `docker compose up`, creates a
replacement container, or changes the volume.

## Prerequisites

- .NET SDK compatible with the API's `net10.0` target. Check with
  `dotnet --list-sdks` and `dotnet --version`.
- Docker CLI connected to the existing Docker/WSL engine. Check with
  `docker version` and `docker ps`.
- Flutter and Dart. Check with `flutter --version` and `dart --version`.
- Android Studio and Android SDK for Android builds/emulators.
- Visual Studio with the Desktop development with C++ workload for Windows
  desktop builds.
- VS Code is optional.

Local Backend secrets are read through the configured ASP.NET Core Development
configuration/User Secrets. Do not paste their values into source files,
scripts, or chat.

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

The current checked environment has the API responding on port `5098`, but
Docker is not available from Windows PowerShell and WSL commands timed out.
When the API is already running, the script reports it without restarting it;
after it stops, make the Docker CLI/engine available before using the script to
start PostgreSQL.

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

4. From an elevated PowerShell, add an inbound rule limited to Private profile
   and the local subnet:

   ```powershell
   New-NetFirewallRule -DisplayName 'MedTrack API TCP 5098 - Private LAN' `
     -Direction Inbound -Action Allow -Protocol TCP -LocalPort 5098 `
     -Profile Private -RemoteAddress LocalSubnet
   ```

   Do not change an untrusted Wi-Fi network to Private. Do not add a Public
   profile rule. This rule is for the API only; PostgreSQL stays on
   `127.0.0.1:5434`.

5. Use `http://<LAPTOP_WIFI_IPV4>:5098` as the API URL on the phone. For the
   currently detected address, that is `http://192.168.1.20:5098`. The address
   may change when DHCP renews.
6. Run each app in Debug:

   ```powershell
   flutter run -d <phone-device-id> --dart-define=MEDTRACK_API_BASE_URL=http://192.168.1.20:5098
   ```

The Backend already runs as a Windows process and listens on `0.0.0.0:5098`,
so no WSL2 API port-forward is required. PostgreSQL's host listener is
`127.0.0.1:5434` and must remain loopback-only. The laptop successfully fetched
Swagger through its Wi-Fi address, but no real phone request has been received
or verified.

In the checked environment, Wi-Fi is currently classified as **Public**, the
PowerShell session is not elevated, and no matching inbound allow rule was
found. Therefore the Private-only firewall rule has **not** been installed and
physical-phone access is not ready yet. The rule above must be applied by an
administrator only after confirming the Wi-Fi is trusted and Windows reports
it as Private.

## Stop the Backend safely

```powershell
cd C:\Users\aswan\Downloads\MediTrack\MediTrack
powershell -ExecutionPolicy Bypass -File .\scripts\stop-local.ps1
```

The stop script only stops the exact Backend executable and PID recorded by
`start-local.ps1`, after checking its executable path and process start time.
If the Backend was already running before the start script was used, no state
file is created and the stop script will leave it alone. The PostgreSQL
container is not stopped.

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
