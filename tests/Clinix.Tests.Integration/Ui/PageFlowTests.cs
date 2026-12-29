using System.Security.Claims;
using Bunit;
using Clinix.Application.DTOs;
using Clinix.Application.Interfaces;
using Clinix.Domain.Entities.Inventory;
using Clinix.Domain.Enums;
using Clinix.Infrastructure.Persistence;
using Clinix.Web.Components.Pages.Admin;
using Clinix.Web.Components.Pages.Admin.Inventory;
using Clinix.Web.Components.Pages.Appointments;
using Clinix.Web.Components.Pages.Auth;
using Clinix.Web.Components.Pages.Patient;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Clinix.Tests.Integration.Ui;

/// <summary>
/// Clicks through the interactive pages. They run on the application's own
/// services and database; only the browser is simulated.
/// </summary>
[Collection(nameof(ClinixDatabaseCollection))]
public sealed class PageFlowTests : IDisposable
    {
    private readonly ClinixDatabaseFixture _fixture;
    private readonly ClinicBuilder _clinic;
    private readonly List<IDisposable> _open = [];

    public PageFlowTests(ClinixDatabaseFixture fixture)
        {
        _fixture = fixture;
        _clinic = new ClinicBuilder(fixture);
        }

    [SkippableFact]
    public async Task A_patient_finds_a_doctor_and_books_a_slot()
        {
        _fixture.SkipUnlessAvailable();
        var doctor = await _clinic.DoctorAsync();
        var patient = await _clinic.PatientAsync();
        var browser = SignedIn(patient.UserId, "Patient");
        var page = browser.Render<Schedule>();

        // Finding and typing in one step: the page redraws itself while it loads.
        await page.InvokeAsync(() => page.Find("input.search-input").Input(doctor.Phone));
        page.WaitForElement(".suggestion-item", TimeSpan.FromSeconds(10));
        await page.InvokeAsync(() => page.Find(".suggestion-item").Click());
        await page.Find("input[type=date]").ChangeAsync(new ChangeEventArgs { Value = ClinicBuilder.At(0).ToString("yyyy-MM-dd") });
        await page.Find(".load-slots-container button").ClickAsync(new());
        await page.WaitForElement(".slot-button", TimeSpan.FromSeconds(10)).ClickAsync(new());
        await page.Find("form").SubmitAsync();

        page.WaitForAssertion(() => Address(browser).Should().MatchRegex(@"/appointments/\d+$"), TimeSpan.FromSeconds(10));
        }

    [SkippableFact]
    public async Task A_patient_cancels_from_the_appointment_page()
        {
        _fixture.SkipUnlessAvailable();
        var doctor = await _clinic.DoctorAsync();
        var patient = await _clinic.PatientAsync();
        var booked = await _clinic.BookAsync(patient, doctor, ClinicBuilder.At(10));

        var page = SignedIn(patient.UserId, "Patient").Render<Appointments>(p => p.Add(a => a.Id, booked.Id));
        page.WaitForElement(".info-grid", TimeSpan.FromSeconds(10));
        await Button(page, "Cancel Appointment").ClickAsync(new());
        await Button(page, "Confirm Cancellation").ClickAsync(new());

        page.WaitForAssertion(
            () => page.Find(".status-badge").TextContent.Should().Be("Cancelled"), TimeSpan.FromSeconds(10));
        page.FindAll("button").Should().NotContain(b => b.TextContent.Contains("Reschedule"), "a closed appointment cannot be changed");
        }

    [SkippableFact]
    public async Task Another_patients_appointment_page_shows_nothing()
        {
        _fixture.SkipUnlessAvailable();
        var doctor = await _clinic.DoctorAsync();
        var owner = await _clinic.PatientAsync();
        var stranger = await _clinic.PatientAsync();
        var booked = await _clinic.BookAsync(owner, doctor, ClinicBuilder.At(10));

        var page = SignedIn(stranger.UserId, "Patient").Render<Appointments>(p => p.Add(a => a.Id, booked.Id));

        page.WaitForAssertion(() => page.Markup.Should().Contain("Access Denied"), TimeSpan.FromSeconds(10));
        page.Markup.Should().NotContain(owner.Phone);
        }

    [SkippableFact]
    public async Task A_doctor_approves_and_then_completes_a_visit()
        {
        _fixture.SkipUnlessAvailable();
        var doctor = await _clinic.DoctorAsync();
        var patient = await _clinic.PatientAsync();
        var booked = await _clinic.BookAsync(patient, doctor, ClinicBuilder.At(10));

        var schedule = SignedIn(doctor.UserId, "Doctor").Render<ProviderSchedule>();
        schedule.WaitForElements("input[type=date]", 2, TimeSpan.FromSeconds(10));
        var day = ClinicBuilder.At(0).ToString("yyyy-MM-dd");
        await schedule.FindAll("input[type=date]")[1].ChangeAsync(new ChangeEventArgs { Value = day });
        await schedule.FindAll("input[type=date]")[0].ChangeAsync(new ChangeEventArgs { Value = day });
        await schedule.Find("form").SubmitAsync();
        await schedule.WaitForElement("button[title=Approve]", TimeSpan.FromSeconds(10)).ClickAsync(new());
        schedule.WaitForAssertion(() => schedule.Markup.Should().Contain("Appointment approved."), TimeSpan.FromSeconds(10));

        var page = SignedIn(doctor.UserId, "Doctor").Render<Appointments>(p => p.Add(a => a.Id, booked.Id));
        page.WaitForElement(".info-grid", TimeSpan.FromSeconds(10));
        page.Find(".status-badge").TextContent.Should().Be("Confirmed");
        await Button(page, "Mark Complete").ClickAsync(new());

        page.WaitForAssertion(
            () => page.Find(".followup-table").TextContent.Should().Contain("Automatic follow-up"), TimeSpan.FromSeconds(10));
        }

    [SkippableFact]
    public async Task An_administrator_adds_a_doctor_who_can_then_be_booked()
        {
        _fixture.SkipUnlessAvailable();
        var phone = ClinicBuilder.NextPhone();
        var page = SignedIn(await AdminIdAsync(), "Admin").Render<CreateStaff>();

        await page.Find("input[placeholder='Enter full name']").ChangeAsync(new ChangeEventArgs { Value = "Dr New Arrival" });
        await page.Find("input[type=email]").ChangeAsync(new ChangeEventArgs { Value = $"{phone}@example.com" });
        await page.Find("input[placeholder='Enter phone number']").ChangeAsync(new ChangeEventArgs { Value = phone });
        await page.Find("input[type=password]").ChangeAsync(new ChangeEventArgs { Value = ClinixDatabaseFixture.Password });
        await page.Find("select").ChangeAsync(new ChangeEventArgs { Value = "Doctor" });
        await page.Find("input[placeholder^='e.g., Cardiology']").ChangeAsync(new ChangeEventArgs { Value = "Neurology" });
        await page.Find("input[placeholder='Enter license number']").ChangeAsync(new ChangeEventArgs { Value = $"L{phone}" });
        await page.Find("form").SubmitAsync();

        page.WaitForAssertion(
            () => page.Find("input[placeholder='Enter full name']").GetAttribute("value").Should().BeNullOrEmpty("the form clears after success"),
            TimeSpan.FromSeconds(10));

        using var scope = _fixture.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<IProviderAppService>()
            .RecommendAsync(new ProviderRecommendationRequest("Neurology", AppointmentType.Consultation, null)))
            .Should().Contain(p => p.Name.Contains("New Arrival"));
        }

    [SkippableFact]
    public async Task An_administrator_deactivates_a_user_from_the_list()
        {
        _fixture.SkipUnlessAvailable();
        var patient = await _clinic.PatientAsync();
        var page = SignedIn(await AdminIdAsync(), "Admin").Render<UserManagement>();

        page.WaitForElement("input[placeholder^='Search by name']", TimeSpan.FromSeconds(10))
            .Input(patient.Phone);
        page.WaitForAssertion(() => page.FindAll(".user-card").Should().ContainSingle(), TimeSpan.FromSeconds(10));
        await page.Find(".user-card .btn-outline-danger").ClickAsync(new());
        await page.Find(".modal .btn-danger").ClickAsync(new());

        page.WaitForAssertion(() => page.Find(".user-card").TextContent.Should().Contain("Deactivated"), TimeSpan.FromSeconds(10));
        }

    [SkippableFact]
    public async Task A_chemist_records_stock_and_is_stopped_from_overdrawing_it()
        {
        _fixture.SkipUnlessAvailable();
        int itemId;
        using (var scope = _fixture.CreateScope())
            {
            var db = scope.ServiceProvider.GetRequiredService<ClinixDbContext>();
            var item = new InventoryItem { Name = "Saline", Type = "Consumable", Category = "Fluids", Unit = "Bag", CurrentStock = 3, MinStock = 1 };
            db.InventoryItems.Add(item);
            await db.SaveChangesAsync();
            itemId = item.Id;
            }

        var page = SignedIn(await AdminIdAsync(), "Staff", "Chemist").Render<StockInOut>(p => p.Add(s => s.ItemId, itemId));
        page.WaitForElement("select", TimeSpan.FromSeconds(10)).Change("OUT");
        page.Find("input[type=number]").Change("5");
        await page.Find("form").SubmitAsync();

        page.WaitForElement(".alert-danger", TimeSpan.FromSeconds(10));
        using var check = _fixture.CreateScope();
        (await check.ServiceProvider.GetRequiredService<ClinixDbContext>().InventoryItems.SingleAsync(i => i.Id == itemId))
            .CurrentStock.Should().Be(3);
        }

    [SkippableFact]
    public async Task Changing_a_password_needs_the_current_one()
        {
        _fixture.SkipUnlessAvailable();
        var patient = await _clinic.PatientAsync();
        var browser = SignedIn(patient.UserId, "Patient");
        var page = browser.Render<Account>();

        await FillAsync("Wrong-Pass-1!");
        page.WaitForElement(".alert-danger", TimeSpan.FromSeconds(10));

        await FillAsync(ClinixDatabaseFixture.Password);
        page.WaitForAssertion(() => Address(browser).Should().Contain("/logout"), TimeSpan.FromSeconds(10));

        async Task FillAsync(string current)
            {
            await page.Find("#current").ChangeAsync(new ChangeEventArgs { Value = current });
            await page.Find("#new").ChangeAsync(new ChangeEventArgs { Value = "Brand-New-2!" });
            await page.Find("#confirm").ChangeAsync(new ChangeEventArgs { Value = "Brand-New-2!" });
            await page.Find("form").SubmitAsync();
            }
        }

    [SkippableFact]
    public async Task A_patient_completes_their_profile()
        {
        _fixture.SkipUnlessAvailable();
        var patient = await _clinic.PatientAsync();
        var page = SignedIn(patient.UserId, "Patient").Render<EditPatientProfile>();

        await page.WaitForElement("#allergies, [id*=llerg]", TimeSpan.FromSeconds(10)).ChangeAsync(new ChangeEventArgs { Value = "Penicillin" });
        await page.Find("form").SubmitAsync();

        page.WaitForAssertion(() =>
        {
            using var scope = _fixture.CreateScope();
            scope.ServiceProvider.GetRequiredService<ClinixDbContext>().Patients.Single(p => p.UserId == patient.UserId)
                .KnownAllergies.Should().Be("Penicillin");
        }, TimeSpan.FromSeconds(10));
        }

    public void Dispose()
        {
        foreach (var item in _open) item.Dispose();
        }

    private BunitContext SignedIn(long userId, params string[] roles)
        {
        var scope = _fixture.App.Services.CreateScope();
        var identity = new ClaimsIdentity(
            [new(ClaimTypes.NameIdentifier, userId.ToString()), new(ClaimTypes.Name, "Test"),
             .. roles.Select(r => new Claim(ClaimTypes.Role, r))],
            "Test");
        ((IHostEnvironmentAuthenticationStateProvider)scope.ServiceProvider.GetRequiredService<AuthenticationStateProvider>())
            .SetAuthenticationState(Task.FromResult(new AuthenticationState(new ClaimsPrincipal(identity))));

        var browser = new BunitContext();
        browser.JSInterop.Mode = JSRuntimeMode.Loose;
        browser.Services.AddSingleton(scope.ServiceProvider.GetRequiredService<AuthenticationStateProvider>());
        browser.Services.AddFallbackServiceProvider(scope.ServiceProvider);
        _open.Add(browser);
        _open.Add(scope);
        return browser;
        }

    private async Task<long> AdminIdAsync()
        {
        using var scope = _fixture.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ClinixDbContext>()
            .Users.Where(u => u.Role == "Admin").Select(u => u.Id).FirstAsync();
        }

    private static AngleSharp.Dom.IElement Button<T>(IRenderedComponent<T> page, string text) where T : IComponent
        => page.FindAll("button").First(b => b.TextContent.Contains(text));

    private static string Address(BunitContext browser)
        => browser.Services.GetRequiredService<NavigationManager>().Uri;
    }
