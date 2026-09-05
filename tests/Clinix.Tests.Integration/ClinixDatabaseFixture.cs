using Clinix.Application.Interfaces;
using Clinix.Application.Interfaces.Functionalities;
using Clinix.Application.Services;
using Clinix.Domain.Interfaces;
using Clinix.Infrastructure.Data;
using Clinix.Infrastructure.Persistence;
using Clinix.Infrastructure.Repositories;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Clinix.Tests.Integration;

/// <summary>
/// Spins up a throwaway LocalDB database, applies every migration to it, and
/// exposes a service provider wired the same way the web app wires itself.
///
/// A real database is the point: the behaviour under test is the range lock and
/// the unique filtered index, neither of which the in-memory provider has.
/// </summary>
public sealed class ClinixDatabaseFixture : IAsyncLifetime
    {
    private const string MasterConnection =
        "Server=(localdb)\\mssqllocaldb;Database=master;Trusted_Connection=True;TrustServerCertificate=True;";

    public string DatabaseName { get; } = $"ClinixTest_{Guid.NewGuid():N}";

    public string ConnectionString =>
        $"Server=(localdb)\\mssqllocaldb;Database={DatabaseName};Trusted_Connection=True;" +
        "MultipleActiveResultSets=true;TrustServerCertificate=True;";

    public ServiceProvider Services { get; private set; } = null!;

    /// <summary>True when LocalDB could not be reached, so tests can skip rather than fail spuriously.</summary>
    public bool IsAvailable { get; private set; }

    public string? UnavailableReason { get; private set; }

    public async Task InitializeAsync()
        {
        try
            {
            await using (var connection = new SqlConnection(MasterConnection))
                {
                await connection.OpenAsync();
                await using var create = connection.CreateCommand();
                create.CommandText = $"CREATE DATABASE [{DatabaseName}];";
                await create.ExecuteNonQueryAsync();
                }

            Services = BuildServices();

            using (var scope = Services.CreateScope())
                {
                var db = scope.ServiceProvider.GetRequiredService<ClinixDbContext>();
                await db.Database.MigrateAsync();
                }

            IsAvailable = true;
            }
        catch (Exception ex)
            {
            IsAvailable = false;
            UnavailableReason = ex.Message;
            }
        }

    public async Task DisposeAsync()
        {
        if (Services is not null) await Services.DisposeAsync();

        try
            {
            SqlConnection.ClearAllPools();

            await using var connection = new SqlConnection(MasterConnection);
            await connection.OpenAsync();
            await using var drop = connection.CreateCommand();
            drop.CommandText =
                $"IF DB_ID('{DatabaseName}') IS NOT NULL BEGIN " +
                $"ALTER DATABASE [{DatabaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; " +
                $"DROP DATABASE [{DatabaseName}]; END";
            await drop.ExecuteNonQueryAsync();
            }
        catch
            {
            // A leftover test database is not worth failing the run over.
            }
        }

    private ServiceProvider BuildServices()
        {
        var services = new ServiceCollection();

        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));

        services.AddDbContext<ClinixDbContext>(options =>
        {
            // Mirrors Program.cs: retry-on-failure stays off while manual
            // transactions remain in the codebase.
            options.UseSqlServer(ConnectionString);

            options.AddInterceptors(new DomainEventSaveChangesInterceptor());
        }, ServiceLifetime.Scoped);

        services.AddScoped<IUnitOfWork, UnitOfWork>();
        services.AddScoped<IAppointmentRepository, AppointmentRepository>();
        services.AddScoped<IFollowUpRepository, FollowUpRepository>();
        services.AddScoped<IProviderRepository, ProviderRepository>();
        services.AddScoped<IAppointmentAppService, AppointmentAppService>();

        return services.BuildServiceProvider();
        }
    }

[CollectionDefinition(nameof(ClinixDatabaseCollection))]
public sealed class ClinixDatabaseCollection : ICollectionFixture<ClinixDatabaseFixture>;
