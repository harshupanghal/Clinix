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
using Clinix.Web.Components.Pages.Clinic;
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

        await TypeAsync(page, "input.search-input", doctor.Phone);
        await ClickAsync(page, ".suggestion-item");
        await ChangeAsync(page, "input[type=date]", ClinicBuilder.At(0).ToString("yyyy-MM-dd"));
        await ClickAsync(page, ".load-slots-container button");
        await ClickAsync(page, ".slot-button");
        await SubmitAsync(page);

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
        await ClickButtonAsync(page, "Cancel Appointment");
        await ClickButtonAsync(page, "Confirm Cancellation");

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
        await ChangeAsync(schedule, "input[type=date]", day, index: 1);
        await ChangeAsync(schedule, "input[type=date]", day, index: 0);
        await SubmitAsync(schedule);
        await ClickAsync(schedule, "button[title=Approve]");
        schedule.WaitForAssertion(() => schedule.Markup.Should().Contain("Appointment approved."), TimeSpan.FromSeconds(10));

        var page = SignedIn(doctor.UserId, "Doctor").Render<Appointments>(p => p.Add(a => a.Id, booked.Id));
        page.WaitForElement(".info-grid", TimeSpan.FromSeconds(10));
        page.Find(".status-badge").TextContent.Should().Be("Confirmed");
        await ClickButtonAsync(page, "Mark Complete");

        page.WaitForAssertion(
            () => page.Find(".followup-table").TextContent.Should().Contain("Automatic follow-up"), TimeSpan.FromSeconds(10));
        }

    [SkippableFact]
    public async Task An_administrator_adds_a_doctor_who_can_then_be_booked()
        {
        _fixture.SkipUnlessAvailable();
        var phone = ClinicBuilder.NextPhone();
        var page = SignedIn(await AdminIdAsync(), "Admin").Render<CreateStaff>();

        await ChangeAsync(page, "input[placeholder='Enter full name']", "Dr New Arrival");
        await ChangeAsync(page, "input[type=email]", $"{phone}@example.com");
        await ChangeAsync(page, "input[placeholder='Enter phone number']", phone);
        await ChangeAsync(page, "input[type=password]", ClinixDatabaseFixture.Password);
        await ChangeAsync(page, "select", "Doctor");
        await ChangeAsync(page, "input[placeholder^='e.g., Cardiology']", "Neurology");
        await ChangeAsync(page, "input[placeholder='Enter license number']", $"L{phone}");
        await SubmitAsync(page);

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

        await TypeAsync(page, "input[placeholder^='Search by name']", patient.Phone);
        page.WaitForAssertion(() => page.FindAll(".user-card").Should().ContainSingle(), TimeSpan.FromSeconds(10));
        await ClickAsync(page, ".user-card .btn-outline-danger");
        await ClickAsync(page, ".modal .btn-danger");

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
        await ChangeAsync(page, "select", "OUT");
        await ChangeAsync(page, "input[type=number]", "5");
        await SubmitAsync(page);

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
            await ChangeAsync(page, "#current", current);
            await ChangeAsync(page, "#new", "Brand-New-2!");
            await ChangeAsync(page, "#confirm", "Brand-New-2!");
            await SubmitAsync(page);
            }
        }

    [SkippableFact]
    public async Task A_patient_completes_their_profile()
        {
        _fixture.SkipUnlessAvailable();
        var patient = await _clinic.PatientAsync();
        var page = SignedIn(patient.UserId, "Patient").Render<EditPatientProfile>();

        await ChangeAsync(page, "#allergies, [id*=llerg]", "Penicillin");
        await SubmitAsync(page);

        page.WaitForAssertion(() =>
        {
            using var scope = _fixture.CreateScope();
            scope.ServiceProvider.GetRequiredService<ClinixDbContext>().Patients.Single(p => p.UserId == patient.UserId)
                .KnownAllergies.Should().Be("Penicillin");
        }, TimeSpan.FromSeconds(10));
        }

    [SkippableFact]
    public async Task A_doctor_writes_a_visit_and_the_chemist_hands_out_the_medicine()
        {
        _fixture.SkipUnlessAvailable();
        var doctor = await _clinic.DoctorAsync();
        var patient = await _clinic.PatientAsync();
        var chemist = await _clinic.StaffAsync("Chemist");
        var medicine = $"Medicine {ClinicBuilder.NextPhone()}";
        var stockId = await _clinic.StockAsync(medicine, 20);
        var booked = await _clinic.BookAsync(patient, doctor, ClinicBuilder.At(10));

        var visit = SignedIn(doctor.UserId, "Doctor").Render<Visit>(p => p.Add(v => v.Id, booked.Id));
        await ChangeAsync(visit, "#diagnosis", "Migraine");
        await ClickButtonAsync(visit, "Add medicine");
        await ChangeAsync(visit, ".medicine-line input", medicine, index: 0);
        await ChangeAsync(visit, ".medicine-line input", "1 a day", index: 1);
        await ChangeAsync(visit, ".medicine-line input", "6", index: 3);
        await ClickButtonAsync(visit, "Save and complete visit");
        visit.WaitForAssertion(() => visit.Markup.Should().Contain("Visit completed."), TimeSpan.FromSeconds(10));

        var queue = SignedIn(chemist.UserId, "Staff", "Chemist").Render<Pharmacy>();
        await ChangeAsync(queue, "#search", patient.Phone);
        await SubmitAsync(queue);
        queue.WaitForAssertion(() => queue.FindAll("tbody tr").Should().ContainSingle(), TimeSpan.FromSeconds(10));
        var visitId = long.Parse(queue.Find("tbody a").GetAttribute("href")!.Split('/')[^1]);

        var counter = SignedIn(chemist.UserId, "Staff", "Chemist").Render<Dispense>(p => p.Add(d => d.VisitId, visitId));
        await ClickButtonAsync(counter, "Hand out");
        counter.WaitForAssertion(() => counter.Markup.Should().Contain("6 of 6 handed out"), TimeSpan.FromSeconds(10));

        using var check = _fixture.CreateScope();
        (await check.ServiceProvider.GetRequiredService<ClinixDbContext>().InventoryItems.SingleAsync(i => i.Id == stockId))
            .CurrentStock.Should().Be(14);
        }

    [SkippableFact]
    public async Task Reception_registers_a_walk_in_and_books_for_them()
        {
        _fixture.SkipUnlessAvailable();
        var doctor = await _clinic.DoctorAsync();
        var receptionist = await _clinic.StaffAsync("Receptionist");
        var phone = ClinicBuilder.NextPhone();

        var browser = SignedIn(receptionist.UserId, "Staff", "Receptionist");
        var desk = browser.Render<FrontDesk>();
        await ClickButtonAsync(desk, "New patient");
        await ChangeAsync(desk, "#new-name", "Walk In");
        await ChangeAsync(desk, "#new-phone", phone);
        await SubmitAsync(desk, "form:has(#new-name)");
        desk.WaitForAssertion(() => Address(browser).Should().MatchRegex(@"/appointments/schedule/\d+$"), TimeSpan.FromSeconds(10));
        var patientId = long.Parse(Address(browser).Split('/')[^1]);

        browser = SignedIn(receptionist.UserId, "Staff", "Receptionist");
        var page = browser.Render<Schedule>(p => p.Add(s => s.PatientId, patientId));
        page.WaitForAssertion(() => page.Markup.Should().Contain("Booking for Walk In"), TimeSpan.FromSeconds(10));
        await TypeAsync(page, "input.search-input", doctor.Phone);
        await ClickAsync(page, ".suggestion-item");
        await ChangeAsync(page, "input[type=date]", ClinicBuilder.At(0).ToString("yyyy-MM-dd"));
        await ClickAsync(page, ".load-slots-container button");
        await ClickAsync(page, ".slot-button");
        await SubmitAsync(page);
        page.WaitForAssertion(() => Address(browser).Should().MatchRegex(@"/appointments/\d+$"), TimeSpan.FromSeconds(10));

        using var check = _fixture.CreateScope();
        (await check.ServiceProvider.GetRequiredService<ClinixDbContext>().Appointments.CountAsync(a => a.PatientId == patientId))
            .Should().Be(1);
        }

    [SkippableFact]
    public async Task A_doctor_is_asked_before_time_off_cancels_appointments()
        {
        _fixture.SkipUnlessAvailable();
        var doctor = await _clinic.DoctorAsync();
        await _clinic.BookAsync(await _clinic.PatientAsync(), doctor, ClinicBuilder.At(10));
        var day = ClinicBuilder.At(0).ToString("yyyy-MM-dd");

        var page = SignedIn(doctor.UserId, "Doctor").Render<ProviderSettings>();
        await ChangeAsync(page, "#off-to", day);
        await ChangeAsync(page, "#off-from", day);
        await SubmitAsync(page, "#time-off form");
        page.WaitForAssertion(() => page.Markup.Should().Contain("1 appointment(s) are booked"), TimeSpan.FromSeconds(10));
        await ClickButtonAsync(page, "Cancel them and add time off");

        page.WaitForAssertion(() => page.Markup.Should().Contain("1 appointment(s) were cancelled"), TimeSpan.FromSeconds(10));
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

    // A page redraws itself while it loads, and an element found just before a
    // redraw no longer has its event handler. So each step waits for the element,
    // then finds it again and fires the event as one unit on the page's own thread.
    // As in a browser, a disabled button cannot be pressed and its form not submitted.

    private static Task ChangeAsync<T>(IRenderedComponent<T> page, string selector, string value, int index = 0) where T : IComponent
        => FireAsync(page, () => page.FindAll(selector).ElementAtOrDefault(index), e => e.ChangeAsync(new ChangeEventArgs { Value = value }), selector);

    private static Task TypeAsync<T>(IRenderedComponent<T> page, string selector, string value) where T : IComponent
        => FireAsync(page, () => page.FindAll(selector).FirstOrDefault(), e => e.InputAsync(new ChangeEventArgs { Value = value }), selector);

    private static Task ClickAsync<T>(IRenderedComponent<T> page, string selector) where T : IComponent
        => FireAsync(page, () => page.FindAll(selector).FirstOrDefault(IsEnabled), e => e.ClickAsync(new()), selector);

    private static Task ClickButtonAsync<T>(IRenderedComponent<T> page, string text) where T : IComponent
        => FireAsync(page, () => page.FindAll("button").FirstOrDefault(b => IsEnabled(b) && b.TextContent.Contains(text)), e => e.ClickAsync(new()), $"button '{text}'");

    private static Task SubmitAsync<T>(IRenderedComponent<T> page, string selector = "form") where T : IComponent
        => FireAsync(page, () => page.FindAll(selector).FirstOrDefault(f => f.QuerySelectorAll("[type=submit]").All(IsEnabled)), e => e.SubmitAsync(), selector);

    private static bool IsEnabled(AngleSharp.Dom.IElement element) => !element.HasAttribute("disabled");

    private static async Task FireAsync<T>(
        IRenderedComponent<T> page, Func<AngleSharp.Dom.IElement?> find,
        Func<AngleSharp.Dom.IElement, Task> fire, string what) where T : IComponent
        {
        page.WaitForAssertion(() => find().Should().NotBeNull($"the page should show {what}"), TimeSpan.FromSeconds(10));
        await page.InvokeAsync(() => fire(find()!));
        }

    private static string Address(BunitContext browser)
        => browser.Services.GetRequiredService<NavigationManager>().Uri;
    }
