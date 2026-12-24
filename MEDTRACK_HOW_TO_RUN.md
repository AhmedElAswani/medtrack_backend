# MedTrack — How to Run the Complete System

> **Superseded for the current workspace:** This older walkthrough refers to a
> different set of repository paths and describes creating a separate database.
> Do not follow its database setup steps for the current project. Use
> [HOW_TO_RUN.md](./HOW_TO_RUN.md) for the existing local database, current
> repository paths, safe startup scripts, and verified network limitations.
> This file is retained to preserve the earlier walkthrough.

This guide is for a first-time recipient of the three independent MedTrack repositories. It explains how to prepare a **new local development database**, configure and run the Backend, launch both Flutter apps, create local accounts, and demonstrate the implemented workflows.

> **Current workspace status:** The configured PostgreSQL test container is stopped, there are no verified demo login credentials, and the Backend is not currently serving HTTP. The launch URLs below come from the checked-in launch configuration; they describe how to run the application, not a currently running service.

## A. Project overview

| Project | Purpose |
|---|---|
| **MedTrack Backend** | ASP.NET Core Web API. Authenticates users, enforces roles/company ownership, applies business rules, and reads/writes PostgreSQL records. |
| **MedTrack Company App** | Flutter app for Company Admins to manage representatives, clients, medicines, tasks, and report reviews. |
| **MedTrack Representative App** | Flutter app for Representatives to view assigned tasks, conduct visits, submit reports, and view report history and performance. |

Both apps call the same Backend; neither Flutter app connects directly to PostgreSQL:

```text
Company App --------------------> Backend API --------------------> PostgreSQL
Representative App --------------> Backend API --------------------> PostgreSQL
                         HTTPS/HTTP JSON + JWT
```

In this workspace the repository roots are:

- Backend: `C:\Users\aswan\Downloads\MediTrack\MediTrack`
- Company App: `C:\Users\aswan\Downloads\CapstoneProject\medtrack_company_app`
- Representative App: `C:\Users\aswan\Downloads\CapstoneProject\medtrack_representative_app`

They are separate Git repositories. Open each folder as its own VS Code workspace folder or use a separate terminal at each root.

## B. Prerequisites

Install the SDKs and tools for the target you plan to run. The two apps require Dart `^3.14.0`; Flutter bundles Dart, so a separate Dart installation is not normally needed.

| Tool | Project requirement / recommended version | Download |
|---|---|---|
| .NET SDK | Backend targets `net10.0`; install the .NET 10 SDK. | [.NET 10 downloads](https://dotnet.microsoft.com/download/dotnet/10.0) |
| PostgreSQL | PostgreSQL 17 is the version used by the repository’s PostgreSQL container configuration. | [PostgreSQL downloads](https://www.postgresql.org/download/) |
| PostgreSQL client | `psql` and `pg_isready` are useful for safe connection checks. | Included with the PostgreSQL installer/client packages. |
| Flutter | Flutter release that bundles Dart 3.14 or newer; this workspace was checked with Flutter 3.50.0 and Dart 3.14.0. | [Flutter install](https://docs.flutter.dev/get-started/install) |
| Dart | `^3.14.0`, bundled with Flutter. | [Dart installation information](https://dart.dev/get-dart) |
| Android Studio | Required only for Android SDK/emulator development. Install Android SDK Platform Tools and accept Android SDK licenses. | [Android Studio](https://developer.android.com/studio) |
| Visual Studio | Required for Windows desktop builds; install the **Desktop development with C++** workload. VS Code alone does not provide the Windows C++ toolchain. | [Visual Studio downloads](https://visualstudio.microsoft.com/downloads/) |
| VS Code | Optional editor. | [VS Code downloads](https://code.visualstudio.com/download) |

Check installations in PowerShell:

```powershell
dotnet --list-sdks
dotnet --version
psql --version
pg_isready --version
flutter --version
dart --version
flutter doctor -v
flutter devices
code --version
```

`psql`/`pg_isready` may not be on `PATH` immediately after PostgreSQL installation; reopen the terminal or use the PostgreSQL installation's SQL Shell. The current checked environment has .NET SDK 11.0.100 and Flutter 3.50.0/Dart 3.14.0; Windows and browser devices were detected. PostgreSQL client tools were not detected on Windows or WSL.

For Android, `flutter doctor -v` should show Android toolchain readiness and `flutter devices` should show an emulator or connected device. For Windows desktop, Flutter Doctor must show Visual Studio with C++ tooling.

## C. Database setup — use a new local database only

### Safety first

- Never connect this walkthrough to a production, shared, or existing development database.
- Do not use `docker compose up` for first-time setup. The Backend's checked-in `compose.yaml` maps PostgreSQL to host port `5433` and declares the `postgres_data` named-volume key (Compose may prefix the actual volume name with the project name); using it may attach existing data.
- Do not start or modify the old test/development containers or volumes. The prior isolated test container is stopped and is not required for a separate local demo database.
- If a proposed database or role name already exists, **do not drop or reset it**. Choose a new unique name.

### Install/start a local PostgreSQL service

Install PostgreSQL 17 from the official installer and start the PostgreSQL service using the installer/service manager. The steps below create a separate database named `medtrack_local_dev` and a dedicated login role. They do not use Docker or any existing MedTrack volume.

Open an interactive PowerShell terminal and connect to the local PostgreSQL maintenance database. `-W` prompts for the PostgreSQL administrator password:

```powershell
psql -h 127.0.0.1 -p 5432 -U postgres -d postgres -W
```

At the `psql` prompt, create a new role, set its password using `psql`'s hidden prompt, and create a new database owned by that role:

```sql
CREATE ROLE medtrack_local_dev LOGIN;
\password medtrack_local_dev
CREATE DATABASE medtrack_local_dev OWNER medtrack_local_dev;
\q
```

If either `CREATE` statement says the name already exists, stop and choose a different new role/database name. Do not delete the existing object.

Verify the new connection. `-W` prompts for the role password; the query only reads connection identity:

```powershell
psql -h 127.0.0.1 -p 5432 -U medtrack_local_dev -d medtrack_local_dev -W -c "SELECT current_database(), current_user;"
```

Expected output identifies `medtrack_local_dev` as the database and `medtrack_local_dev` as the user.

### Backend database settings

The Backend reads:

- `ConnectionStrings:DefaultConnection` (`ConnectionStrings__DefaultConnection` as an environment variable)
- `Jwt:SigningKey` (`Jwt__SigningKey` as an environment variable)

The Backend project already has a `UserSecretsId`. For a private local development machine, .NET User Secrets keeps settings outside the repository. User Secrets are not an encrypted production secret manager; do not use them as a substitute for a managed secret store on shared machines or in deployment.

Set these keys in an approved local secret manager, or use .NET User Secrets from the Backend root. Supply the connection string for the **new** database and a strong, randomly generated JWT signing key locally; this guide intentionally contains no secret values:

```powershell
dotnet user-secrets set "ConnectionStrings:DefaultConnection" "<locally supplied connection string>"
dotnet user-secrets set "Jwt:SigningKey" "<locally generated signing key>"
```

Do not paste actual values into this document, source files, screenshots, or shared chat. User Secrets are loaded by the ASP.NET Core Development configuration. If you use environment variables instead, inject them into the same process environment that runs `dotnet` and never print them.

If using a PostgreSQL container in a separately authorized environment, the official image recognizes `POSTGRES_DB`, `POSTGRES_USER`, and `POSTGRES_PASSWORD`; do not reuse the existing MedTrack Compose volume for this purpose.

### Apply and verify migrations

From the Backend repository root, restore packages and list the active EF Core migrations:

```powershell
dotnet restore .\MediTrack.Api.csproj
dotnet ef migrations list --project .\MediTrack.Api.csproj --context ApplicationDbContext
```

If `dotnet ef` is not installed, install the EF Core 10 CLI tool:

```powershell
dotnet tool install --global dotnet-ef --version 10.0.14
```

Apply migrations **only after confirming the connection points to the new `medtrack_local_dev` database**:

```powershell
dotnet ef database update --project .\MediTrack.Api.csproj --context ApplicationDbContext
```

Verify migration history with a read-only query:

```powershell
psql -h 127.0.0.1 -p 5432 -U medtrack_local_dev -d medtrack_local_dev -W -c 'SELECT "MigrationId" FROM "__EFMigrationsHistory" ORDER BY "MigrationId";'
```

The active migrations are PostgreSQL migrations under `Migrations/`. `Migrations/SqlServerArchive/` is historical reference material and is not applied.

The integration test database is separate from the demo database. The test suite uses `MEDITRACK_TEST_CONNECTION_STRING`; visit-start tests specifically require loopback port `55433` and database `meditrack_isolated_test`. Tests write test data, so do not point them at the demo, development, or production database.

## D. Backend setup

1. Open a terminal at `C:\Users\aswan\Downloads\MediTrack\MediTrack`.
2. Confirm .NET 10 (or compatible later) is installed and restore packages:

   ```powershell
   dotnet --list-sdks
   dotnet restore .\MediTrack.Api.csproj
   ```

3. Configure `ConnectionStrings:DefaultConnection` and `Jwt:SigningKey` through the local secret manager as described above. The app uses `Npgsql` and the `ApplicationDbContext`.
4. Confirm the configured connection points to your newly created local database. Apply migrations with the command in section C; never apply them to an existing shared database.
5. Start the API using the checked-in HTTP launch profile:

   ```powershell
   dotnet run --project .\MediTrack.Api.csproj --launch-profile http
   ```

   The `http` launch profile sets `ASPNETCORE_ENVIRONMENT=Development` and listens at **`http://localhost:5097`**. The HTTPS profile is `https://localhost:7048` plus `http://localhost:5097`.

6. In a second terminal, verify OpenAPI and Swagger:

   ```powershell
   Invoke-WebRequest -UseBasicParsing http://localhost:5097/openapi/v1.json
   ```

   Open `http://localhost:5097/swagger` in a browser. Swagger/OpenAPI is enabled in Development. If the HTTP profile does not start, use the console output and section I; do not assume an open port means the API is healthy.

### Create the first local account

There are **no stable, seeded demo accounts**. After migrations, use the interactive bootstrap tool against the new, empty `medtrack_local_dev` database:

```powershell
dotnet run --project .\tools\MediTrack.AdminBootstrap -- create
```

The tool reads the same Backend configuration, displays the target database name for confirmation, prompts for an email/full name/password, requires a password confirmation, requires all migrations to be applied, and refuses if `AspNetUsers` is not empty. It also refuses the protected database name `MediTrack`. The Identity password minimum is 10 characters; choose a unique, non-production email and password locally.

The SystemAdmin account is then used to create a Company and its first Company Admin through `POST /api/system-admin/companies` (also available in Development Swagger):

1. In Swagger, submit `POST /api/Auth/login` using the SystemAdmin email and password. Use the returned access token in Swagger's **Authorize** dialog as a Bearer token.
2. Submit `POST /api/system-admin/companies` with the required fields `companyName`, `timeZoneId`, `adminEmail`, `adminFullName`, and `adminInitialPassword`. Choose a valid time zone and new local account details yourself; do not put the password in this guide.
3. Sign in to the Company App using the Company Admin email/password you just supplied. Create the Representative there and choose its local email/password.

No account is created by this documentation task.

### Seed repeatable local demo records

For the existing local Development database only, the Backend provides an opt-in demo seed command:

```powershell
$env:ASPNETCORE_ENVIRONMENT = 'Development'
dotnet run --project .\MediTrack.Api.csproj -- --seed-demo-data
```

The command requires all migrations to be applied and reuses the existing active Development demo company, Company Admins, and Representatives. It incrementally adds missing demo customers toward a target of 100 and scheduled/cancelled tasks toward 298 (100 past-due, 20 today, 150 upcoming, and 28 cancelled). Existing completed-visit tasks and legacy demo customers are preserved, so totals may exceed those targets. It removes the old `Demo Verification -` label only from customers matching a seeded name and phone, and removes the old `Demo task` prefix from seeded task-notification messages without changing customer IDs, task relationships, or notification records. Other customer records are left unchanged. It identifies repeat runs by seeded customer names while checking their contact data. It creates missing per-admin preferences without overwriting existing choices and writes task notifications for Company Admins through the existing preference-aware helper. Submitted visit reports create `system`-category Company Admin notifications, independent of task-notification preferences; rerunning the seed repairs this category on existing demo report notifications. The Representative API does not currently provide notifications. The seed does not create companies or accounts, change passwords, or fabricate completed visits/reports: completing a visit and submitting its report requires the representative's real location permission and an acceptable live GPS reading through the normal workflow. Existing demo visits and reports are left intact. The seed is Development-only, transactional, and idempotent. Create additional companies and accounts through the authenticated System Admin and Company Admin workflows. Do not run this command against production or a shared database.

To diagnose configured local demo credentials without making login attempts or changing failed-login counters, run this Development-only, read-only command:

```powershell
$env:ASPNETCORE_ENVIRONMENT = 'Development'
dotnet run --project .\MediTrack.Api.csproj -- --verify-demo-accounts
```

It validates the configured account password hashes with ASP.NET Identity's password hasher and reports only role/account-state flags and counts. If a configured email is absent, it reports the same-role password-hash match count without exposing account identifiers or hashes. It never prints emails, passwords, hashes, or tokens.

## E. Company App setup

1. Open a terminal at `C:\Users\aswan\Downloads\CapstoneProject\medtrack_company_app`.
2. Check Flutter/target tooling, then fetch the dependencies declared in `pubspec.yaml`:

   ```powershell
   flutter --version
   flutter doctor -v
   flutter pub get
   ```

3. Run on Windows desktop (Visual Studio with Desktop development with C++ required):

   ```powershell
   flutter run -d windows --dart-define=MEDTRACK_API_BASE_URL=http://127.0.0.1:5097
   ```

   The default API URL is `http://127.0.0.1:5097`. `MEDTRACK_API_BASE_URL` overrides it at build/run time; otherwise a saved SharedPreferences value under `medtrack_api_base_url` can be used.

4. For Android Studio's emulator, find its device ID with `flutter devices`, then use the host emulator alias:

   ```powershell
   flutter run -d <android-device-id> --dart-define=MEDTRACK_API_BASE_URL=http://10.0.2.2:5097
   ```

   A physical Android device needs a host LAN address reachable from the device and appropriate private-network firewall access; `localhost` on the phone is the phone itself.

5. Sign in with the Company Admin created by the local SystemAdmin. No Company Admin demo email/password is supplied or verified.

Main Company Admin features:

- Dashboard/navigation and company settings
- List/manage Representatives and assign medicines
- List/manage clients (stored as the Backend's Customer records)
- Create/manage tasks and assignments
- Review pending Representative reports, approve with an evaluation, or request a revision

**Demo-only/not API-backed:** Company performance analytics use local mock performance data when running in mock mode; the Backend has no Company Admin performance endpoint. Notifications do not have a Backend API. Do not present these as live persisted analytics/notifications.

## F. Representative App setup

1. Open a terminal at `C:\Users\aswan\Downloads\CapstoneProject\medtrack_representative_app`.
2. Check Flutter/target tooling and fetch packages:

   ```powershell
   flutter --version
   flutter doctor -v
   flutter pub get
   ```

3. Run on Windows desktop:

   ```powershell
   flutter run -d windows --dart-define=MEDTRACK_API_BASE_URL=http://127.0.0.1:5097
   ```

   The default API URL is `http://localhost:5097`; `MEDTRACK_API_BASE_URL` overrides it.

4. To run on Android Studio's emulator, find the device ID using `flutter devices` and point to the host through `10.0.2.2`:

   ```powershell
   flutter run -d <android-device-id> --dart-define=MEDTRACK_API_BASE_URL=http://10.0.2.2:5097
   ```

5. Sign in with the Representative created by the Company Admin. No Representative demo email/password is supplied or verified.

Main Representative features:

- View assigned tasks and task details
- Start a scheduled visit, record its workflow, and submit a report
- View paginated report history/details and persisted Representative performance
- Clear local private session data when logging out

The Backend requires the visit to match its assigned Representative/company and scheduled-date rules. Report submission is the workflow that completes a visit. Backend JWTs expire after 15 minutes; the API currently exposes login/current-user routes but no refresh-token or server-side logout/revocation endpoint. Re-authenticate after an expired token. Notifications and password reset do not have Backend endpoints.

Both repositories contain Android, iOS, Linux, macOS, Windows, and Web runner folders. Only the current Windows/Chrome/Edge devices were detected in this workspace; platform builds/device workflows other than the verified Flutter test suites have not been verified here. iOS/macOS require macOS and Xcode; Android requires Android SDK/emulator tooling; Windows requires Visual Studio C++ tools. A Web runner exists, but the Backend has no configured CORS policy, so browser-to-API operation is not established.

## Account and login credential availability

No default account/password pair is shipped as a stable demo login. The test suite creates dynamic test identities; those are not demo accounts, and the database currently cannot be checked because its test container is stopped. Do not use test fixture credentials as project demo accounts.

| Application | Role | Email / Username | Password | Purpose / availability |
|---|---|---|---|---|
| Backend bootstrap / Swagger | System Admin | Not pre-seeded; choose locally during bootstrap | Not pre-seeded; choose locally during bootstrap | Create only in a new, empty, local database with the interactive AdminBootstrap tool. |
| Company App | Company Admin | Not pre-seeded; provision locally through the SystemAdmin API | Not pre-seeded; provide locally during provisioning | Sign in after the SystemAdmin creates a Company and its Company Admin. |
| Representative App | Representative | Not pre-seeded; create locally in the Company App | Not pre-seeded; provide locally when creating the Representative | Sign in after Company Admin account creates a Representative. |

The bootstrap-created SystemAdmin is email-confirmed and active. The API-created Company Admin and Representative are also created as active/confirmed. Account passwords must meet the configured minimum length of 10 characters. Keep account credentials in a private local password manager; do not add them to this guide or source control.

## Run the Complete MedTrack System

1. **Start an authorized local PostgreSQL service** and connect only to the new database you created. Do not start an existing Docker container or use `compose.yaml` for this walkthrough.
2. **Configure Backend settings** through local User Secrets or a secret manager: `ConnectionStrings__DefaultConnection` and `Jwt__SigningKey`.
3. **Apply migrations** to the new local database and bootstrap the first SystemAdmin as described above.
4. **Start the Backend** from its repository root:

   ```powershell
   dotnet run --project .\MediTrack.Api.csproj --launch-profile http
   ```

5. **Verify the API** before launching either client:

   ```powershell
   Invoke-WebRequest -UseBasicParsing http://localhost:5097/openapi/v1.json
   ```

6. **Run the Company App** from its root:

   ```powershell
   flutter pub get
   flutter run -d windows --dart-define=MEDTRACK_API_BASE_URL=http://127.0.0.1:5097
   ```

7. **Run the Representative App** from its root in another terminal:

   ```powershell
   flutter pub get
   flutter run -d windows --dart-define=MEDTRACK_API_BASE_URL=http://127.0.0.1:5097
   ```

8. Log in to the Company App with the Company Admin, create the Representative and assign work, then log in to the Representative App with that Representative. Both apps must point to the same API URL.

## Demo walkthrough and verification status

### Practical workflow

1. Bootstrap the SystemAdmin and use Development Swagger to create a new local Company and Company Admin.
2. Sign in to the Company App. Add a Representative, client, and medicine; assign medicine to the Representative; create a task for that Representative/client/date.
3. Sign in to the Representative App. Open the assigned task and start the visit on its scheduled company-local date. Grant location permission and use a test device/emulator location appropriate for the client.
4. Submit a report for the visit. Report submission completes the visit.
5. Return to the Company App and open pending reports. Approve with the supported evaluation or request a revision with a reason.
6. In the Representative App, refresh report history and performance; confirm the newly stored report and visit metrics appear.
7. Log out of each app and verify its local private session is cleared.
8. If testing ownership boundaries, create a second Company and separate accounts; an account must not retrieve another company's/Representative's records by changing an ID.

### Evidence and limitations

- **Automated Flutter tests:** Company App **36 passed**; Representative App **35 passed**. They exercise UI/repository behavior with test adapters, not live API or PostgreSQL.
- **Formatting/analyzer:** Flutter format checks passed (0 files changed). Analysis passed with 7 informational lints in Company App and 1 in Representative App.
- **Backend build:** Previously passed for API and test projects. The latest database-independent Backend checks passed 2/2.
- **Backend full suite:** The last completed full run before the recent regression fixes reported 119 passed and 2 failed. The failures were corrected in source/tests, but the full suite has not been rerun because the isolated DB is stopped.
- **Live API/database:** Not verified in the current snapshot. The isolated test container is stopped; no Backend process currently serves the configured HTTP port. The old Windows port-5097 listener did not return API HTTP responses.
- **Company analytics:** Company performance is local mock/demo data; there is no Company Admin performance endpoint.
- **Notifications/password reset:** No corresponding Backend API endpoints. App notification state is not a live persisted notification service.

Run Flutter checks from each app root:

```powershell
flutter test
dart format --output=none --set-exit-if-changed lib test
flutter analyze --no-fatal-infos
```

Run the Backend build from its root:

```powershell
dotnet build .\tests\MediTrack.Api.Tests\MediTrack.Api.Tests.csproj
```

Run the database-backed Backend suite only when the approved isolated test database is available. Set `MEDITRACK_TEST_CONNECTION_STRING` through a secure local environment mechanism; the visit-start fixture accepts only loopback, port `55433`, and database `meditrack_isolated_test`. Never aim tests at the demo database.

## I. Troubleshooting

### PostgreSQL connection failure

- Confirm the local PostgreSQL service is running and that the chosen host/port/database/user match the new database you created.
- Check service readiness without supplying a password in the command:

  ```powershell
  pg_isready -h 127.0.0.1 -p 5432
  ```

- Test a login interactively with `psql -W` and a read-only `SELECT current_database(), current_user;`.
- Do not switch to the existing Compose database/volume as a shortcut.

### Wrong connection string or migration target

- Confirm `ConnectionStrings:DefaultConnection` / `ConnectionStrings__DefaultConnection` is set for the Backend process.
- Confirm the database name is the new local database and not `MediTrack`, an existing development DB, or the test DB.
- Use `dotnet ef migrations list --project .\MediTrack.Api.csproj --context ApplicationDbContext` to check active migrations.
- Do not run `database drop`, reset, truncate, or volume cleanup commands.

### API does not respond / Swagger is missing

- Run `dotnet run --project .\MediTrack.Api.csproj --launch-profile http` from the Backend root and read its startup output.
- Check `http://localhost:5097/openapi/v1.json`; Swagger UI is at `http://localhost:5097/swagger` only in Development.
- `Get-NetTCPConnection -State Listen -LocalPort 5097` shows a listener, not proof that the API is serving HTTP. Verify with an actual HTTP request.
- To use an alternate port without changing launch settings, set Development in the same terminal and run:

  ```powershell
  $env:ASPNETCORE_ENVIRONMENT = 'Development'
  dotnet run --project .\MediTrack.Api.csproj --no-launch-profile -- --urls http://127.0.0.1:5098
  ```

  Then pass `http://127.0.0.1:5098` as `MEDTRACK_API_BASE_URL` to both Flutter apps.

### Port already in use

- Inspect the owner first:

  ```powershell
  Get-NetTCPConnection -State Listen -LocalPort 5097
  ```

- Do not terminate an unfamiliar process. Use the alternate-port command above and update both apps' API base URL to match.

### Wrong API base URL

- Windows desktop on the same PC: `http://127.0.0.1:5097` (or the chosen alternate port).
- Android Studio emulator: use `http://10.0.2.2:5097` (or alternate port) to reach the host PC.
- Physical phone: use the host's reachable private LAN address and allow access only on the trusted private network.
- Ensure Backend and app use the same port. A saved Company App SharedPreferences URL may be overridden using `MEDTRACK_API_BASE_URL`.

### Flutter package errors or missing SDK

- Run commands from the correct app repository root.
- Check `flutter --version`, `dart --version`, and `flutter doctor -v`.
- Run `flutter pub get`; address the SDK/toolchain issue reported by Doctor before retrying.
- For Windows desktop, install Visual Studio's Desktop development with C++ workload. For Android, install Android Studio/SDK and accept licenses.

### Authentication failure (401) or forbidden (403)

- There are no default demo credentials. Create the local accounts in the sequence described above.
- Use the Company Admin account in the Company App and the Representative account in the Representative App.
- A `401` means the token/account is missing, invalid, expired, inactive, or login details are wrong. Check that the Backend URL is correct and sign in again; do not repeatedly guess credentials (Identity locks after five failed attempts for 15 minutes).
- A `403` usually means the signed-in role or company scope is not allowed for that resource. Use the correct role and the account's own company.

### Database migration errors

- Confirm the Backend is configured for the intended new database and its dedicated owner role.
- Ensure PostgreSQL is reachable and the role can create the schema objects.
- Review `dotnet ef migrations list` and the full migration error before retrying.
- Never resolve migration errors by dropping/resetting an existing DB, changing an existing volume, or running migrations against production/shared data.

## Related documentation

- Backend project: [README.md](README.md)
- Company App project: the `README.md` in the Company App repository
- Representative App project: the `README.md` in the Representative App repository
