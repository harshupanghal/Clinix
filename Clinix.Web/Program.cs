using Blazored.Toast;
using Clinix.Application.Interfaces;
using Clinix.Application.Interfaces.Functionalities;
using Clinix.Application.Interfaces.UserRepo;
using Clinix.Application.Options;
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
using Clinix.Web.Helpers;
using Clinix.Web.Services;
using FluentValidation;
using FluentValidation.AspNetCore;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using MudBlazor.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHttpContextAccessor();
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents()
    .AddCircuitOptions(options =>
    {
        options.DetailedErrors = builder.Environment.IsDevelopment();
    });

builder.Services.AddSignalR();

var connectionString = builder.Configuration.GetConnectionString("ClinixConnection")
                       ?? "Server=(localdb)\\mssqllocaldb;Database=ClxDb;Trusted_Connection=True;MultipleActiveResultSets=true;";

builder.Services.AddDbContext<ClinixDbContext>(options =>
{
    // NOTE: EnableRetryOnFailure is deliberately OFF.
    //
    // A retrying execution strategy refuses user-initiated transactions unless
    // every one of them is wrapped in strategy.ExecuteAsync. Twenty call sites
    // (DataSeeder, RegistrationService, UserManagementService,
    // PatientDashboardService) still open transactions directly, so switching it
    // on breaks them at runtime rather than at compile time.
    //
    // IUnitOfWork.ExecuteInTransactionAsync already routes through
    // CreateExecutionStrategy, so it keeps working unchanged once those callers
    // are migrated and this is turned back on.
    options.UseSqlServer(connectionString);

    // Captures domain events into the outbox inside the caller's transaction.
    options.AddInterceptors(new DomainEventSaveChangesInterceptor());
});

builder.Services.AddScoped<ISeedStatusRepository, SeedStatusRepository>();

builder.Services.Configure<NotificationsOptions>(builder.Configuration.GetSection("Notifications"));
builder.Services.Configure<ReminderOptions>(builder.Configuration.GetSection("Reminders"));

builder.Services.AddScoped<IUserRepository, UserRepository>();
builder.Services.AddScoped<IPatientRepository, PatientRepository>();
builder.Services.AddScoped<IDoctorRepository, DoctorRepository>();
builder.Services.AddScoped<IStaffRepository, StaffRepository>();
builder.Services.AddScoped<IAppointmentRepository, AppointmentRepository>();
builder.Services.AddScoped<IFollowUpRepository, FollowUpRepository>();
builder.Services.AddScoped<IProviderRepository, ProviderRepository>();
builder.Services.AddScoped<IDoctorScheduleRepository, DoctorScheduleRepository>();
builder.Services.AddScoped<IUnitOfWork, UnitOfWork>();

// Core services
builder.Services.AddScoped<IInventoryService, InventoryService>();
builder.Services.AddScoped<IPatientDashboardService, PatientDashboardService>();
builder.Services.AddScoped<IRegistrationService, RegistrationService>();
builder.Services.AddScoped<IAuthenticationService, AuthenticationService>();
builder.Services.AddScoped<IUserManagementService, UserManagementService>();

// Appointment & Follow-up services
builder.Services.AddScoped<IAppointmentAppService, AppointmentAppService>();
builder.Services.AddScoped<IFollowUpAppService, FollowUpAppService>();
builder.Services.AddScoped<IProviderAppService, ProviderAppService>();
builder.Services.AddScoped<IDoctorActionsAppService, DoctorActionsAppService>();
builder.Services.AddScoped<IAdminScheduleAppService, AdminScheduleAppService>();

// Notification sender (Email/SMS)
builder.Services.AddSingleton<INotificationSender, RealNotificationSender>();

// Contact provider (gets patient/doctor email/phone from DB)
builder.Services.AddScoped<DbContactProvider>();
builder.Services.AddScoped<IContactProvider, DbContactProvider>();

// Notification handlers (processes domain events)
builder.Services.AddScoped<NotificationHandlers>();

// Background workers, hosted properly so they get a real shutdown signal and
// can finish in-flight work instead of being torn down mid-send.
builder.Services.AddHostedService<OutboxProcessorWorker>();
builder.Services.AddHostedService<FollowUpReminderWorker>();

// UI SERVICES
builder.Services.AddScoped<IRegistrationUiService, RegistrationUiService>();
builder.Services.AddScoped<ISafeNavigationService, SafeNavigationService>();
builder.Services.AddScoped<IPatientDashboardUiService, PatientDashboardUiService>();
builder.Services.AddScoped<ICurrentUserService, CurrentUserService>();

// TOAST NOTIFICATIONS
builder.Services.AddBlazoredToast();

// VALIDATION
builder.Services.AddValidatorsFromAssemblyContaining<LoginModelValidator>();
builder.Services.AddFluentValidationAutoValidation();
builder.Services.AddFluentValidationClientsideAdapters();
builder.Services.AddValidatorsFromAssemblyContaining<RegisterPatientRequestValidator>();

// ANTIFORGERY
builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "X-CSRF-TOKEN";
    options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.IsEssential = true;
});

// RATE LIMITING - blunts credential stuffing against the phone-number login.
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    options.AddFixedWindowLimiter("login", limiter =>
    {
        limiter.PermitLimit = 10;
        limiter.Window = TimeSpan.FromMinutes(1);
        limiter.QueueLimit = 0;
    });
});

builder.Services.AddHttpClient();

// AUTHENTICATION & AUTHORIZATION
const string AuthScheme = "clx-auth";
const string AuthCookie = "clx-cookie";

builder.Services.AddAuthentication(AuthScheme)
    .AddCookie(AuthScheme, options =>
    {
        options.Cookie.Name = AuthCookie;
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
    });

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("AdminOnly", policy => policy.RequireRole("Admin"));
    options.AddPolicy("DoctorOnly", policy => policy.RequireRole("Doctor"));
    options.AddPolicy("PatientOnly", policy => policy.RequireRole("Patient"));
    options.AddPolicy("ReceptionistOnly", policy => policy.RequireRole("Receptionist"));
    options.AddPolicy("ChemistOnly", policy => policy.RequireRole("Chemist"));
    options.AddPolicy("StaffOnly", policy => policy.RequireRole("Receptionist", "Chemist"));

    // NOTE: the fail-closed default for routable components is applied in
    // Components/Pages/_Imports.razor via [Authorize], not as an endpoint
    // FallbackPolicy - an endpoint-level fallback would also gate the initial
    // render of /login and produce a redirect loop.
});

builder.Services.AddScoped<AuthenticationStateProvider, ServerAuthenticationStateProvider>();

builder.Services.AddRazorPages();
builder.Services.AddMudServices();
builder.Services.AddControllers();

// BUILD APPLICATION
var app = builder.Build();

using (var scope = app.Services.CreateScope())
    {
    var seedLogger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();

    try
        {
        seedLogger.LogInformation("Starting database seeding...");
        await DataSeeder.SeedAsync(scope.ServiceProvider);
        seedLogger.LogInformation("Database seeding completed.");
        }
    catch (Exception ex)
        {
        // Demo data is not worth failing startup over.
        seedLogger.LogError(ex, "Seeding failed: {Message}", ex.Message);
        }
    }

// MIDDLEWARES
if (!app.Environment.IsDevelopment())
    {
    app.UseExceptionHandler("/Error");
    app.UseHsts();
    }
else
    {
    app.UseDeveloperExceptionPage();
    }

// Baseline security headers.
app.Use(async (context, next) =>
{
    var headers = context.Response.Headers;
    headers["X-Content-Type-Options"] = "nosniff";
    headers["X-Frame-Options"] = "DENY";
    headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    headers["Permissions-Policy"] = "geolocation=(), microphone=(), camera=()";

    await next();
});

app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseRouting();

app.UseRateLimiter();

app.UseAuthentication();
app.UseAuthorization();

app.UseAntiforgery();

app.MapControllers();

app.MapRazorComponents<App>()
   .AddInteractiveServerRenderMode();

app.Logger.LogInformation("Clinix HMS started.");
app.Run();
