using Clinix.Application.Interfaces;
using Clinix.Application.Security;
using Clinix.Infrastructure.Background;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Clinix.Tests.Integration;

/// <summary>
/// Starts the real application against a throwaway database, so the tests cover
/// the same service wiring, migrations and middleware that production runs.
///
/// A real SQL Server is the point: the behaviour under test includes range locks
/// and a filtered unique index, which the in-memory provider does not have.
///
/// Set CLINIX_TEST_SQL to a server connection string (without a database name).
/// Without it, LocalDB is tried. If neither is reachable the tests are skipped,
/// unless CLINIX_TEST_REQUIRE_SQL is "true", as it is in CI.
/// </summary>
public sealed class ClinixDatabaseFixture : IAsyncLifetime
    {
    public const string Password = "Test-Only-1!";
    public const string AdminPhone = "9000000001";

    private readonly string _databaseName = $"ClinixTest_{Guid.NewGuid():N}";

    private readonly string _server =
        Environment.GetEnvironmentVariable("CLINIX_TEST_SQL")
        ?? @"Server=(localdb)\mssqllocaldb;Trusted_Connection=True;TrustServerCertificate=True;Connect Timeout=5";

    private string? _unavailableReason;

    public WebApplicationFactory<Program> App { get; private set; } = null!;

    public async Task InitializeAsync()
        {
        try
            {
            await ExecuteOnServerAsync($"CREATE DATABASE [{_databaseName}];");
            }
        catch (SqlException ex) when (Environment.GetEnvironmentVariable("CLINIX_TEST_REQUIRE_SQL") != "true")
            {
            _unavailableReason = ex.Message;
            return;
            }

        App = new WebApplicationFactory<Program>().WithWebHostBuilder(Configure);
        _ = App.Server; // starts the application, which migrates the database
        }

    private void Configure(IWebHostBuilder builder)
        {
        builder.UseEnvironment("Production");
        builder.UseSetting("ConnectionStrings:ClinixConnection", ConnectionString);
        builder.UseSetting("Database:MigrateOnStartup", "true");
        builder.UseSetting("SeedAdmin:Phone", AdminPhone);
        builder.UseSetting("SeedAdmin:Password", Password);
        builder.UseSetting("RateLimiting:CredentialAttemptsPerMinute", "1000");
        // Without a real port the HTTPS redirect does not know where to send people.
        builder.UseSetting("https_port", "443");

        builder.ConfigureTestServices(services =>
        {
            // Tests run the workers' steps themselves, one at a time.
            services.RemoveAll<Microsoft.Extensions.Hosting.IHostedService>();
            services.AddSingleton<OutboxProcessorWorker>();
            services.AddSingleton<FollowUpReminderWorker>();

            services.RemoveAll<INotificationSender>();
            services.AddSingleton<RecordingSender>();
            services.AddSingleton<INotificationSender>(p => p.GetRequiredService<RecordingSender>());

            // Service-level tests choose who is acting. Web requests keep the real provider.
            var real = services.Single(d => d.ServiceType == typeof(IActorProvider)).ImplementationType!;
            services.RemoveAll<IActorProvider>();
            services.AddScoped<ActingAs>();
            services.AddScoped<IActorProvider>(p =>
                p.GetRequiredService<ActingAs>() is { IsSet: true } chosen
                    ? chosen
                    : (IActorProvider)ActivatorUtilities.CreateInstance(p, real));
        });
        }

    private string ConnectionString
        => new SqlConnectionStringBuilder(_server) { InitialCatalog = _databaseName }.ConnectionString;

    public void SkipUnlessAvailable()
        => Skip.If(_unavailableReason is not null, $"No SQL Server: {_unavailableReason}");

    /// <summary>A scope of its own per caller, like a separate request. Acts as an administrator unless told otherwise.</summary>
    public IServiceScope CreateScope(Actor? actor = null)
        {
        var scope = App.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ActingAs>().Set(actor ?? new Actor(0, "Test admin", [Roles.Admin]));
        return scope;
        }

    /// <summary>Calls one service as one person, in a scope of its own.</summary>
    public async Task AsAsync<TService>(Actor actor, Func<TService, Task> act) where TService : notnull
        {
        using var scope = CreateScope(actor);
        await act(scope.ServiceProvider.GetRequiredService<TService>());
        }

    /// <inheritdoc cref="AsAsync{TService}(Actor, Func{TService, Task})"/>
    public async Task<T> AsAsync<TService, T>(Actor actor, Func<TService, Task<T>> act) where TService : notnull
        {
        using var scope = CreateScope(actor);
        return await act(scope.ServiceProvider.GetRequiredService<TService>());
        }

    public async Task DisposeAsync()
        {
        if (_unavailableReason is not null) return;

        await App.DisposeAsync();
        SqlConnection.ClearAllPools();

        try
            {
            await ExecuteOnServerAsync(
                $"ALTER DATABASE [{_databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_databaseName}];");
            }
        catch (SqlException)
            {
            // A leftover test database is not worth failing the run over.
            }
        }

    private async Task ExecuteOnServerAsync(string sql)
        {
        await using var connection = new SqlConnection(_server);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
        }
    }

/// <summary>The user a service-level test acts as.</summary>
public sealed class ActingAs : IActorProvider
    {
    private Actor? _actor;

    public bool IsSet { get; private set; }

    public void Set(Actor actor) => (_actor, IsSet) = (actor, true);

    public Task<Actor?> GetAsync(CancellationToken ct = default) => Task.FromResult(_actor);
    }

/// <summary>Keeps messages instead of sending them.</summary>
public sealed class RecordingSender : INotificationSender
    {
    public List<(string To, string Subject)> Emails { get; } = [];
    public List<string> Texts { get; } = [];
    public Exception? FailTextsWith { get; set; }

    public Task SendEmailAsync(string to, string subject, string body, CancellationToken ct = default)
        {
        Emails.Add((to, subject));
        return Task.CompletedTask;
        }

    public Task SendSmsAsync(string to, string message, CancellationToken ct = default)
        {
        if (FailTextsWith is not null) throw FailTextsWith;
        Texts.Add(to);
        return Task.CompletedTask;
        }
    }

[CollectionDefinition(nameof(ClinixDatabaseCollection))]
public sealed class ClinixDatabaseCollection : ICollectionFixture<ClinixDatabaseFixture>;
