using Blazored.Toast;
using Clinix.Application.Interfaces;
using Clinix.Application.Interfaces.Functionalities;
using Clinix.Application.Interfaces.UserRepo;
using Clinix.Application.Options;
using Clinix.Application.Security;
using Clinix.Application.Services;
using Clinix.Application.Validators;
using Clinix.Domain.Interfaces;
using Clinix.Infrastructure.Background;
using Clinix.Infrastructure.Contacts;
using Clinix.Infrastructure.Data;
using Clinix.Infrastructure.Messaging;
using Clinix.Infrastructure.Notifications;
using Clinix.Infrastructure.Persistence;
using Clinix.Infrastructure.Repositories;
using Clinix.Infrastructure.Services;
using Clinix.Web.Components;
using Clinix.Web.Security;
using Clinix.Web.Services;
using FluentValidation;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);
var services = builder.Services;
var configuration = builder.Configuration;

services.AddRazorComponents()
    .AddInteractiveServerComponents(options => options.DetailedErrors = builder.Environment.IsDevelopment());

// DATABASE
services.AddDbContext<ClinixDbContext>((provider, options) =>
{
    // Read when first used, not while this file runs, so tests can supply their own.
    var connectionString = provider.GetRequiredService<IConfiguration>().GetConnectionString("ClinixConnection");
    if (string.IsNullOrWhiteSpace(connectionString))
        throw new InvalidOperationException(
            "No database is configured. Set ConnectionStrings:ClinixConnection with 'dotnet user-secrets' locally, " +
            "or the environment variable ConnectionStrings__ClinixConnection when deployed.");

    options.UseSqlServer(connectionString, sql => sql.EnableRetryOnFailure());

    // Captures domain events into the outbox inside the caller's transaction.
    // The second one logs who changed what.
    options.AddInterceptors(new DomainEventSaveChangesInterceptor(), new AuditSaveChangesInterceptor(provider));
});

services.AddDataProtection()
    .SetApplicationName("Clinix")
    .PersistKeysToDbContext<ClinixDbContext>();

// OPTIONS
services.Configure<NotificationsOptions>(configuration.GetSection("Notifications"));
services.Configure<ReminderOptions>(configuration.GetSection("Reminders"));

services.AddSingleton(TimeProvider.System);

// REPOSITORIES
services.AddScoped<IUserRepository, UserRepository>();
services.AddScoped<IPatientRepository, PatientRepository>();
services.AddScoped<IDoctorRepository, DoctorRepository>();
services.AddScoped<IStaffRepository, StaffRepository>();
services.AddScoped<IAppointmentRepository, AppointmentRepository>();
services.AddScoped<IFollowUpRepository, FollowUpRepository>();
services.AddScoped<IProviderRepository, ProviderRepository>();
services.AddScoped<IDoctorScheduleRepository, DoctorScheduleRepository>();
services.AddScoped<ITimeOffRepository, TimeOffRepository>();
services.AddScoped<IUnitOfWork, UnitOfWork>();

// APPLICATION SERVICES
services.AddScoped<IActorProvider, ActorProvider>();
services.AddScoped<AccessGuard>();
services.AddSingleton<IAccessLog, AccessLog>();
services.AddScoped<ProviderAvailability>();
services.AddScoped<IAuthenticationService, AuthenticationService>();
services.AddScoped<IAccountService, AccountService>();
services.AddScoped<IRegistrationService, RegistrationService>();
services.AddScoped<IUserManagementService, UserManagementService>();
services.AddScoped<IPatientDashboardService, PatientDashboardService>();
services.AddScoped<IInventoryService, InventoryService>();
services.AddScoped<IAppointmentAppService, AppointmentAppService>();
services.AddScoped<IFollowUpAppService, FollowUpAppService>();
services.AddScoped<IProviderAppService, ProviderAppService>();
services.AddScoped<IDoctorActionsAppService, DoctorActionsAppService>();
services.AddScoped<IAdminScheduleAppService, AdminScheduleAppService>();
services.AddScoped<ITimeOffAppService, TimeOffAppService>();
services.AddScoped<IVisitService, VisitService>();
services.AddScoped<IPharmacyService, PharmacyService>();
services.AddScoped<IFrontDeskService, FrontDeskService>();
services.AddScoped<IAuditLogService, AuditLogService>();

// NOTIFICATIONS
services.AddSingleton<INotificationSender, RealNotificationSender>();
services.AddScoped<DbContactProvider>();
services.AddScoped<NotificationHandlers>();
services.AddHostedService<OutboxProcessorWorker>();
services.AddHostedService<FollowUpReminderWorker>();

// UI
services.AddScoped<ICurrentUserService, CurrentUserService>();
services.AddBlazoredToast();
services.AddValidatorsFromAssemblyContaining<LoginModelValidator>();

// SECURITY
services.AddMemoryCache();
services.AddSingleton<SessionValidator>();
services.AddScoped<AuthenticationStateProvider, CircuitSessionRevalidator>();
services.AddCascadingAuthenticationState();
services.AddCredentialRateLimiting(configuration);

services.AddAntiforgery(options =>
{
    options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.IsEssential = true;
});

services.AddAuthentication(AuthConstants.Scheme)
    .AddCookie(AuthConstants.Scheme, options =>
    {
        options.Cookie.Name = AuthConstants.Cookie;
        options.LoginPath = "/login";
        options.AccessDeniedPath = "/access-denied";
        options.LogoutPath = "/logout";
        options.Cookie.HttpOnly = true;
        // Always, not SameAsRequest: the auth cookie must never travel in clear text.
        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.Cookie.IsEssential = true;
        options.ExpireTimeSpan = TimeSpan.FromDays(1);
        options.SlidingExpiration = true;
        options.Events.OnValidatePrincipal = SessionValidator.ValidateCookieAsync;
    });

// The fail-closed default for pages is the [Authorize] in Components/Pages/_Imports.razor.
services.AddAuthorization();

services.AddHealthChecks()
    .AddDbContextCheck<ClinixDbContext>("database", tags: ["ready"]);

var app = builder.Build();

// DATABASE SETUP
if (configuration.GetValue("Database:MigrateOnStartup", false))
    {
    // Safe with several instances: EF Core holds a database lock while migrating.
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<ClinixDbContext>().Database.MigrateAsync();
    }

try
    {
    await DataSeeder.SeedAsync(app.Services);
    }
catch (Exception ex)
    {
    // Not worth refusing to start over: existing users can still work.
    app.Logger.LogError(ex, "Database seeding failed");
    }

// PIPELINE
if (app.Environment.IsDevelopment())
    {
    app.UseDeveloperExceptionPage();
    }
else
    {
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
    }

// Before the HTTPS redirect, because container health probes use plain HTTP.
// "live" only says the process answers. "ready" also needs the database.
app.UseHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.UseHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") });

app.UseHttpsRedirection();
app.UseSecurityHeaders();
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);

app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode(options =>
        // Set by UseSecurityHeaders for every response, not only these.
        options.ContentSecurityFrameAncestorsPolicy = null);

app.Run();

/// <summary>Visible to the test project, which starts the real application.</summary>
public partial class Program;
