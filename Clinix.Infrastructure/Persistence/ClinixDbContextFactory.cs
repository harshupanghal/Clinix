using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.Configuration;

namespace Clinix.Infrastructure.Persistence;

/// <summary>
/// Design-time factory for EF Core migrations.
/// Prevents background services from starting during migration operations.
/// </summary>
public class ClinixDbContextFactory : IDesignTimeDbContextFactory<ClinixDbContext>
    {
    // Matches UserSecretsId in Clinix.Web.csproj, where the local connection string is kept.
    private const string WebProjectSecretsId = "2e50ca97-1757-4ca3-956d-df1421c84613";

    public ClinixDbContext CreateDbContext(string[] args)
        {
        var environment = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "Development";

        var configuration = new ConfigurationBuilder()
            .SetBasePath(Directory.GetCurrentDirectory())
            .AddJsonFile("appsettings.json", optional: true)
            .AddJsonFile($"appsettings.{environment}.json", optional: true)
            .AddUserSecrets(WebProjectSecretsId, reloadOnChange: false)
            .AddEnvironmentVariables()
            .Build();

        var connectionString = configuration.GetConnectionString("ClinixConnection")
            ?? throw new InvalidOperationException(
                "Connection string 'ClinixConnection' not found. Set it with: dotnet user-secrets set \"ConnectionStrings:ClinixConnection\" \"...\" --project Clinix.Web");

        var optionsBuilder = new DbContextOptionsBuilder<ClinixDbContext>();
        optionsBuilder.UseSqlServer(connectionString);

        return new ClinixDbContext(optionsBuilder.Options);
        }
    }
