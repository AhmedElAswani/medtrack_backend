using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using MediTrack.Api.Data;
using MediTrack.Api.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace MediTrack.Api.Services;

public sealed class DevelopmentCompanyAdminBootstrapper(
    ApplicationDbContext context,
    UserManager<ApplicationUser> userManager,
    IConfiguration configuration,
    IHostEnvironment environment)
{
    private const int LocalPostgresPort = 5434;

    public async System.Threading.Tasks.Task RunAsync()
    {
        if (!environment.IsDevelopment())
        {
            throw new InvalidOperationException(
                "Company bootstrap is available only in the Development environment.");
        }

        if (!bool.TryParse(configuration["Bootstrap:Enabled"], out var enabled)
            || !enabled)
        {
            throw new InvalidOperationException(
                "Company bootstrap is disabled. Explicitly enable Bootstrap:Enabled for this local run.");
        }

        var statePath = GetStatePath();
        if (File.Exists(statePath))
        {
            throw new InvalidOperationException(
                "The one-time company bootstrap has already completed on this machine.");
        }

        var connectionString = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException(
                "ConnectionStrings:DefaultConnection is not configured.");
        var connection = new NpgsqlConnectionStringBuilder(connectionString);
        var expectedDatabase = RequiredSetting("Bootstrap:ExpectedDatabase");
        ValidateLocalDatabaseTarget(connection, expectedDatabase);

        var companyName = RequiredSetting("Bootstrap:CompanyName").Trim();
        var timeZoneId = RequiredSetting("Bootstrap:TimeZoneId").Trim();
        var email = RequiredSetting("Bootstrap:AdminEmail").Trim();
        var fullName = RequiredSetting("Bootstrap:AdminFullName").Trim();
        var password = RequiredSetting("Bootstrap:InitialPassword");
        var expectedSecret = RequiredSetting("Bootstrap:Secret");
        ValidateProvisioningDetails(companyName, timeZoneId, email, fullName, password);
        if (expectedSecret.Length < 32)
        {
            throw new InvalidOperationException(
                "Bootstrap:Secret must contain at least 32 characters.");
        }

        var enteredSecret = ReadSecret();
        if (!SecretsMatch(expectedSecret, enteredSecret))
        {
            throw new InvalidOperationException("The bootstrap secret did not match.");
        }

        var databaseIdentity = await VerifyDatabaseIdentityAsync(
            connection,
            expectedDatabase);
        Console.WriteLine(
            $"Verified local PostgreSQL database '{databaseIdentity.Database}' " +
            $"as role '{databaseIdentity.User}' on server {databaseIdentity.ServerAddress ?? "local"}.");

        if (await CompanyExistsAsync(companyName))
        {
            throw new InvalidOperationException(
                "A company with that name already exists. No records were changed.");
        }

        if (await userManager.FindByEmailAsync(email) is not null)
        {
            throw new InvalidOperationException(
                "An account with that email already exists. No records were changed.");
        }

        var backupPath = await CreateAndVerifyBackupAsync(connection);
        Console.WriteLine($"Verified pre-provisioning backup: {backupPath}");
        PrepareStateDirectory(statePath);

        int companyId;
        var commitStarted = false;
        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            try
            {
                var companyLock = companyName.ToUpperInvariant();
                var emailLock = $"email:{email.ToUpperInvariant()}";
                await context.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT pg_advisory_xact_lock(hashtextextended({companyLock}, 0))");
                await context.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT pg_advisory_xact_lock(hashtextextended({emailLock}, 0))");

                if (await CompanyExistsAsync(companyName))
                {
                    throw new InvalidOperationException(
                        "A company with that name already exists. No records were changed.");
                }

                if (await userManager.FindByEmailAsync(email) is not null)
                {
                    throw new InvalidOperationException(
                        "An account with that email already exists. No records were changed.");
                }

                var now = DateTime.UtcNow;
                var company = new Company
                {
                    Name = companyName,
                    TimeZoneId = timeZoneId,
                    IsActive = true,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                };
                context.Companies.Add(company);
                await context.SaveChangesAsync();
                companyId = company.Id;

                var user = new ApplicationUser
                {
                    UserName = email,
                    Email = email,
                    EmailConfirmed = true,
                    FullName = fullName,
                    CompanyId = companyId,
                    Role = "CompanyAdmin",
                    IsActive = true,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                };

                var createResult = await userManager.CreateAsync(user, password);
                if (!createResult.Succeeded)
                {
                    var errorCodes = string.Join(
                        ", ",
                        createResult.Errors.Select(error => error.Code));
                    throw new InvalidOperationException(
                        $"Identity rejected the Company Admin account ({errorCodes}).");
                }

                commitStarted = true;
                await transaction.CommitAsync();
            }
            catch
            {
                if (!commitStarted)
                {
                    await transaction.RollbackAsync();
                    context.ChangeTracker.Clear();
                }

                throw;
            }
        }

        WriteCompletionMarker(statePath, databaseIdentity.Database, companyId, email);
        configuration["Bootstrap:Enabled"] = "false";

        context.ChangeTracker.Clear();
        var createdCompany = await context.Companies.AsNoTracking()
            .SingleOrDefaultAsync(company => company.Id == companyId);
        var createdAdmin = await userManager.FindByEmailAsync(email);
        if (createdCompany is null
            || createdAdmin is null
            || createdAdmin.Role != "CompanyAdmin"
            || createdAdmin.CompanyId != companyId
            || !await userManager.CheckPasswordAsync(createdAdmin, password))
        {
            throw new InvalidOperationException(
                "Provisioning committed, but post-write verification failed. Bootstrap is disabled.");
        }

        Console.WriteLine($"Created company ID: {companyId}");
        Console.WriteLine($"Created Company Admin email: {email}");
        Console.WriteLine("Bootstrap disabled by the one-time completion marker.");
    }

    private string RequiredSetting(string key) =>
        string.IsNullOrWhiteSpace(configuration[key])
            ? throw new InvalidOperationException($"{key} is required.")
            : configuration[key]!;

    private static void ValidateLocalDatabaseTarget(
        NpgsqlConnectionStringBuilder connection,
        string expectedDatabase)
    {
        var hostIsLoopback = string.Equals(
            connection.Host,
            "localhost",
            StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(connection.Host, out var address)
                && IPAddress.IsLoopback(address));
        if (!hostIsLoopback
            || connection.Port != LocalPostgresPort
            || !string.Equals(
                connection.Database,
                expectedDatabase,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Bootstrap requires a loopback PostgreSQL connection on port {LocalPostgresPort} " +
                "and an explicitly matching Bootstrap:ExpectedDatabase.");
        }
    }

    private static void ValidateProvisioningDetails(
        string companyName,
        string timeZoneId,
        string email,
        string fullName,
        string password)
    {
        if (companyName.Length is < 2 or > 200)
        {
            throw new InvalidOperationException(
                "Bootstrap:CompanyName must be between 2 and 200 characters.");
        }

        try
        {
            _ = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        }
        catch (TimeZoneNotFoundException)
        {
            throw new InvalidOperationException(
                "Bootstrap:TimeZoneId is not recognized.");
        }
        catch (InvalidTimeZoneException)
        {
            throw new InvalidOperationException(
                "Bootstrap:TimeZoneId is invalid.");
        }

        if (email.Length is 0 or > 256)
        {
            throw new InvalidOperationException(
                "Bootstrap:AdminEmail must be a valid email address of at most 256 characters.");
        }

        try
        {
            if (new MailAddress(email).Address != email)
            {
                throw new InvalidOperationException(
                    "Bootstrap:AdminEmail must be a valid email address.");
            }
        }
        catch (FormatException)
        {
            throw new InvalidOperationException(
                "Bootstrap:AdminEmail must be a valid email address.");
        }

        if (fullName.Length is 0 or > 150)
        {
            throw new InvalidOperationException(
                "Bootstrap:AdminFullName must be between 1 and 150 characters.");
        }

        if (string.IsNullOrWhiteSpace(password))
        {
            throw new InvalidOperationException(
                "Bootstrap:InitialPassword is required.");
        }
    }

    private static string ReadSecret()
    {
        if (Console.IsInputRedirected)
        {
            throw new InvalidOperationException(
                "Run the bootstrap from an interactive terminal to enter the secret securely.");
        }

        Console.Error.Write("Enter the separate bootstrap secret: ");
        var characters = new List<char>();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.Error.WriteLine();
                break;
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (characters.Count > 0)
                {
                    characters.RemoveAt(characters.Count - 1);
                }

                continue;
            }

            if (!char.IsControl(key.KeyChar))
            {
                characters.Add(key.KeyChar);
            }
        }

        return new string(characters.ToArray());
    }

    private static bool SecretsMatch(string expected, string entered)
    {
        var expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        var enteredHash = SHA256.HashData(Encoding.UTF8.GetBytes(entered));
        try
        {
            return CryptographicOperations.FixedTimeEquals(expectedHash, enteredHash);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(expectedHash);
            CryptographicOperations.ZeroMemory(enteredHash);
        }
    }

    private async Task<DatabaseIdentity> VerifyDatabaseIdentityAsync(
        NpgsqlConnectionStringBuilder connection,
        string expectedDatabase)
    {
        await using var database = new NpgsqlConnection(connection.ConnectionString);
        try
        {
            await database.OpenAsync();
            await using var command = database.CreateCommand();
            command.CommandText =
                """
                SELECT current_database(),
                       current_user,
                       inet_server_addr()::text
                """;
            await using var reader = await command.ExecuteReaderAsync();
            if (!await reader.ReadAsync())
            {
                throw new InvalidOperationException(
                    "PostgreSQL returned no database identity.");
            }

            var name = reader.GetString(0);
            var user = reader.GetString(1);
            var serverAddress = reader.IsDBNull(2) ? null : reader.GetString(2);
            if (!string.Equals(name, expectedDatabase, StringComparison.Ordinal)
                || !string.Equals(user, connection.Username, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "Connected PostgreSQL database identity did not match the explicit target.");
            }

            return new DatabaseIdentity(name, user, serverAddress);
        }
        catch (NpgsqlException exception)
        {
            throw new InvalidOperationException(
                $"PostgreSQL identity verification failed ({exception.GetType().Name}); no database writes were made.");
        }
    }

    private async Task<bool> CompanyExistsAsync(string companyName) =>
        await context.Companies.AsNoTracking().AnyAsync(company =>
            company.Name.ToUpper() == companyName.ToUpper());

    private async Task<string> CreateAndVerifyBackupAsync(
        NpgsqlConnectionStringBuilder connection)
    {
        var host = connection.Host
            ?? throw new InvalidOperationException(
                "The PostgreSQL host is missing; no database writes were made.");
        var userName = connection.Username
            ?? throw new InvalidOperationException(
                "The PostgreSQL user is missing; no database writes were made.");
        var databaseName = connection.Database
            ?? throw new InvalidOperationException(
                "The PostgreSQL database name is missing; no database writes were made.");
        var localData = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localData))
        {
            throw new InvalidOperationException(
                "The local application-data directory is unavailable; no database writes were made.");
        }

        var backupDirectory = Path.Combine(localData, "MedTrack", "backups");
        Directory.CreateDirectory(backupDirectory);
        var timestamp = DateTime.UtcNow.ToString(
            "yyyyMMdd'T'HHmmssfff'Z'",
            CultureInfo.InvariantCulture);
        var backupPath = Path.Combine(
            backupDirectory,
            $"{databaseName}-before-company-bootstrap-{timestamp}.dump");

        try
        {
            await RunPostgresToolAsync(
                "pg_dump",
                [
                    "--format=custom",
                    "--file", backupPath,
                    "--host", host,
                    "--port", connection.Port.ToString(CultureInfo.InvariantCulture),
                    "--username", userName,
                    "--dbname", databaseName,
                    "--no-password"
                ],
                connection.Password);

            await using (var stream = File.OpenRead(backupPath))
            {
                var signature = new byte[5];
                var bytesRead = await stream.ReadAsync(signature);
                if (bytesRead != signature.Length
                    || Encoding.ASCII.GetString(signature) != "PGDMP")
                {
                    throw new InvalidOperationException(
                        "pg_dump output did not have a valid custom-archive signature.");
                }
            }

            var listing = await RunPostgresToolAsync(
                "pg_restore",
                ["--list", backupPath],
                null);
            if (!listing.Contains("Archive created at", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "pg_restore could not verify the database backup archive.");
            }

            return backupPath;
        }
        catch (Exception exception) when (
            exception is IOException
                or InvalidOperationException
                or System.ComponentModel.Win32Exception)
        {
            if (File.Exists(backupPath))
            {
                File.Delete(backupPath);
            }

            throw new InvalidOperationException(
                $"A verified database backup could not be created ({exception.GetType().Name}); no database writes were made.");
        }
    }

    private static async Task<string> RunPostgresToolAsync(
        string executable,
        IReadOnlyList<string> arguments,
        string? databasePassword)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.Environment["PGPASSWORD"] = databasePassword ?? string.Empty;
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException(
                $"Could not start {executable}.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await outputTask;
        _ = await errorTask;
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"{executable} failed with exit code {process.ExitCode}.");
        }

        return output;
    }

    private static string GetStatePath()
    {
        var localData = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localData))
        {
            throw new InvalidOperationException(
                "The local application-data directory is unavailable.");
        }

        return Path.Combine(
            localData,
            "MedTrack",
            "bootstrap",
            "company-admin-bootstrap.completed");
    }

    private static void PrepareStateDirectory(string statePath)
    {
        var directory = Path.GetDirectoryName(statePath)
            ?? throw new InvalidOperationException(
                "Could not resolve the local bootstrap state directory.");
        Directory.CreateDirectory(directory);
        var probePath = Path.Combine(directory, $".write-test-{Guid.NewGuid():N}");
        using (File.Create(probePath))
        {
        }
        File.Delete(probePath);
    }

    private static void WriteCompletionMarker(
        string statePath,
        string database,
        int companyId,
        string adminEmail)
    {
        try
        {
            using var stream = new FileStream(
                statePath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None);
            using var writer = new StreamWriter(stream);
            writer.WriteLine($"Database={database}");
            writer.WriteLine($"CompanyId={companyId}");
            writer.WriteLine($"AdminEmail={adminEmail}");
            writer.WriteLine($"CompletedUtc={DateTime.UtcNow:O}");
        }
        catch (IOException exception)
        {
            throw new InvalidOperationException(
                $"Provisioning committed, but the one-time bootstrap marker could not be written ({exception.GetType().Name}). " +
                "Disable Bootstrap:Enabled and remove the bootstrap secrets immediately; duplicate guards remain active.");
        }
    }

    private sealed record DatabaseIdentity(
        string Database,
        string User,
        string? ServerAddress);
}
