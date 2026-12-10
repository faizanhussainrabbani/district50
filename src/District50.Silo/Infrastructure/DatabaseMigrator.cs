using DbUp;
using Microsoft.Extensions.Logging;

namespace District50.Silo.Infrastructure;

/// <summary>
/// Forward-only PostgreSQL SQL migrator using DbUp (ADR-002).
/// Executes infra/scripts/migrations/001_initial_schema.sql and 002_orleans_membership_reminders.sql.
/// </summary>
public static partial class DatabaseMigrator
{
    public static void RunMigrations(string connectionString, string migrationsDirectory, ILogger logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(migrationsDirectory);

        if (!Directory.Exists(migrationsDirectory))
        {
            throw new DirectoryNotFoundException($"SQL migrations directory not found: '{migrationsDirectory}'.");
        }

        EnsureDatabase.For.PostgresqlDatabase(connectionString);

        var upgrader = DeployChanges.To
            .PostgresqlDatabase(connectionString)
            .WithScriptsFromFileSystem(migrationsDirectory)
            .WithVariablesDisabled()
            .WithTransactionPerScript()
            .LogToConsole()
            .Build();

        var result = upgrader.PerformUpgrade();
        if (!result.Successful)
        {
            MigrationFailed(logger, result.Error);
            throw new InvalidOperationException($"Database migration failed: {result.Error.Message}", result.Error);
        }

        if (logger.IsEnabled(LogLevel.Information))
        {
            var appliedCount = result.Scripts.Count();
            MigrationSucceeded(logger, appliedCount);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "PostgreSQL DbUp migration failed.")]
    private static partial void MigrationFailed(ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Information, Message = "PostgreSQL DbUp migrations succeeded ({Count} scripts applied).")]
    private static partial void MigrationSucceeded(ILogger logger, int count);
}
