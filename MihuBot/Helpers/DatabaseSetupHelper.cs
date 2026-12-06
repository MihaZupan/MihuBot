using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MihuBot.DB;

#nullable disable

namespace MihuBot.Helpers;

public static class DatabaseSetupHelper
{
    private static readonly TaskCompletionSource s_migrationsCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Completes once <see cref="DbServiceCollectionExtensions.RunDatabaseMigrations"/> is done.
    /// Anything writing to a database on startup has to wait for it, the tables may not exist yet.
    /// </summary>
    public static Task MigrationsCompleted => s_migrationsCompleted.Task;

    public static void NotifyMigrationsCompleted() => s_migrationsCompleted.TrySetResult();

    public static void AddPooledDbContextFactory<TDbContext>(IServiceCollection services, string databasePath)
        where TDbContext : DbContext
    {
        services.AddPooledDbContextFactory<TDbContext>(options =>
        {
            options.UseSqlite($"Data Source={databasePath}");

            if (typeof(TDbContext) == typeof(MollyDbContext) || typeof(TDbContext) == typeof(MihuBotDbContext))
            {
                options.AddInterceptors(new SqliteSecureDeleteInterceptor());
            }

            if (!OperatingSystem.IsLinux())
            {
                options.EnableSensitiveDataLogging();
            }
        });
    }

    public static async Task MigrateRemoteServerAsync<TDbContext>(IHost host)
        where TDbContext : DbContext
    {
        using IServiceScope scope = host.Services.CreateScope();

        Console.WriteLine($"Applying {typeof(TDbContext).Name} migrations ...");

        IDbContextFactory<TDbContext> factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<TDbContext>>();
        await using TDbContext db = factory.CreateDbContext();

        // Migrations may build indexes over large existing tables, which takes far longer than the default command timeout.
        db.Database.SetCommandTimeout(TimeSpan.FromHours(2));

        for (int attempt = 1; attempt <= 5; attempt++)
        {
            try
            {
                await db.Database.MigrateAsync();
                return;
            }
            catch (Exception ex) when (attempt < 3)
            {
                Console.WriteLine($"Migration attempt {attempt} failed: {ex.Message}");
                await Task.Delay(TimeSpan.FromSeconds(15 * attempt));
            }
        }

        Console.WriteLine($"Migrated {typeof(TDbContext).Name}");
    }

    public static async Task MigrateAsync<TDbContext>(IHost host, string databasePath)
        where TDbContext : DbContext
    {
        using IServiceScope scope = host.Services.CreateScope();

        Console.WriteLine($"Applying {typeof(TDbContext).Name} migrations ...");

        IDbContextFactory<TDbContext> factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<TDbContext>>();
        await using TDbContext db = factory.CreateDbContext();

        await MigrateSqliteAsync(db, databasePath);

        if (Random.Shared.Next(10) == 0)
        {
            Console.WriteLine($"Vacuuming {typeof(TDbContext).Name} ...");
            await db.Database.ExecuteSqlRawAsync("VACUUM;");

            Console.WriteLine($"Optimizing {typeof(TDbContext).Name} ...");
            await db.Database.ExecuteSqlRawAsync("PRAGMA optimize=0x10002;");
        }
    }

    private static async Task MigrateSqliteAsync<TDbContext>(TDbContext db, string databasePath)
        where TDbContext : DbContext
    {
        string tempCopyPath = null;

        if (OperatingSystem.IsWindows() && File.Exists(databasePath))
        {
            Console.WriteLine("DEBUG: Deleting existing database ...");
            //await db.Database.EnsureDeletedAsync();
        }

        if (File.Exists(databasePath))
        {
            if (!(await db.Database.GetPendingMigrationsAsync()).Any())
            {
                Console.WriteLine("No pending migrations");
                return;
            }

            tempCopyPath = $"{Path.ChangeExtension(databasePath, null)}-copy.tmp";

            if (File.Exists(tempCopyPath))
            {
                throw new InvalidOperationException($"Backup copy already exists: {tempCopyPath}");
            }

            Console.WriteLine($"Creating a backup copy of {Path.GetFileName(databasePath)}");
            File.Copy(databasePath, tempCopyPath, true);
        }

        await db.Database.MigrateAsync();

        Console.WriteLine($"Migrated {typeof(TDbContext).Name}");

        if (tempCopyPath is not null)
        {
            Console.WriteLine($"Deleting backup copy ({tempCopyPath})");
            File.Delete(tempCopyPath);
        }
    }

    private sealed class SqliteSecureDeleteInterceptor : DbConnectionInterceptor
    {
        public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
        {
            using DbCommand command = connection.CreateCommand();
            command.CommandText = "PRAGMA secure_delete = ON;";
            command.ExecuteNonQuery();
        }

        public override async Task ConnectionOpenedAsync(
            DbConnection connection,
            ConnectionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            await using DbCommand command = connection.CreateCommand();
            command.CommandText = "PRAGMA secure_delete = ON;";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}
