using System.Net;
using System.Text.RegularExpressions;
using Clinix.Application.Interfaces.UserRepo;
using Clinix.Application.Security;
using Clinix.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Clinix.Tests.Integration.Web;

/// <summary>Requests against the running application, in its production configuration.</summary>
[Collection(nameof(ClinixDatabaseCollection))]
public partial class WebAppTests
    {
    private readonly ClinixDatabaseFixture _fixture;
    private readonly ClinicBuilder _clinic;

    public WebAppTests(ClinixDatabaseFixture fixture)
        {
        _fixture = fixture;
        _clinic = new ClinicBuilder(fixture);
        }

    [SkippableTheory]
    [InlineData("/health/live")]
    [InlineData("/health/ready")]
    public async Task Health_probes_answer_over_plain_http(string path)
        {
        _fixture.SkipUnlessAvailable();
        using var client = Client("http://localhost");

        (await client.GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

    [SkippableFact]
    public async Task Pages_carry_security_headers_and_no_inline_scripts()
        {
        _fixture.SkipUnlessAvailable();
        using var client = Client();

        foreach (var path in new[] { "/", "/login", "/register" })
            {
            var response = await client.GetAsync(path);
            response.StatusCode.Should().Be(HttpStatusCode.OK, path);
            response.Headers.GetValues("Content-Security-Policy").Single().Should().Contain("script-src 'self';");
            response.Headers.GetValues("X-Content-Type-Options").Single().Should().Be("nosniff");

            var html = await response.Content.ReadAsStringAsync();
            InlineScript().IsMatch(html).Should().BeFalse($"{path} would break under the content security policy");
            }
        }

    [SkippableTheory]
    [InlineData("/user-management")]
    [InlineData("/patient/dashboard")]
    [InlineData("/appointments/1")]
    [InlineData("/inventory")]
    [InlineData("/account")]
    public async Task Private_pages_send_visitors_to_sign_in(string path)
        {
        _fixture.SkipUnlessAvailable();
        using var client = Client();

        var response = await client.GetAsync(path);

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.ToString().Should().Contain("/login");
        }

    [SkippableFact]
    public async Task Unknown_addresses_return_404()
        {
        _fixture.SkipUnlessAvailable();
        using var client = Client();

        (await client.GetAsync("/no-such-page")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

    [SkippableFact]
    public async Task Signing_in_opens_only_the_pages_for_that_role()
        {
        _fixture.SkipUnlessAvailable();
        var patient = await _clinic.PatientAsync();
        using var client = Client();

        (await SignInAsync(client, patient.Phone, ClinixDatabaseFixture.Password)).StatusCode.Should().Be(HttpStatusCode.Redirect);

        (await client.GetAsync("/patient/dashboard")).StatusCode.Should().Be(HttpStatusCode.OK);

        var refused = await client.GetAsync("/user-management");
        refused.Headers.Location!.ToString().Should().Contain("/access-denied");
        }

    [SkippableFact]
    public async Task Every_page_opens_for_the_people_it_is_meant_for()
        {
        _fixture.SkipUnlessAvailable();
        var doctor = await _clinic.DoctorAsync();
        var patient = await _clinic.PatientAsync();
        var booked = await _clinic.BookAsync(patient, doctor, ClinicBuilder.At(10));

        var other = await _clinic.PatientAsync();
        var visited = await _clinic.CompletedVisitAsync(other, doctor);
        var receptionist = await _clinic.StaffAsync(Roles.Receptionist);
        var chemist = await _clinic.StaffAsync(Roles.Chemist);
        long visitId;
        using (var scope = _fixture.CreateScope())
            visitId = await scope.ServiceProvider.GetRequiredService<ClinixDbContext>()
                .VisitRecords.Where(v => v.AppointmentId == visited).Select(v => v.Id).SingleAsync();

        await OpensAsync(receptionist.Phone,
            "/", "/account", "/front-desk", $"/appointments/schedule/{patient.RecordId}",
            $"/appointments/patient/{patient.RecordId}", $"/appointments/{booked.Id}", "/inventory");

        await OpensAsync(chemist.Phone, "/", "/account", "/pharmacy", $"/pharmacy/{visitId}", "/inventory");

        await OpensAsync(other.Phone, $"/appointments/{visited}/visit");

        await OpensAsync(patient.Phone,
            "/", "/account", "/patient/dashboard", "/patient/edit-profile", "/patient/complete-profile",
            "/appointments/patient", "/appointments/schedule", $"/appointments/{booked.Id}");

        await OpensAsync(doctor.Phone,
            "/", "/account", "/appointments/provider", "/provider/settings", $"/appointments/{booked.Id}",
            $"/appointments/{booked.Id}/visit", $"/appointments/{visited}/visit");

        await OpensAsync(ClinixDatabaseFixture.AdminPhone,
            "/", "/account", "/user-management", $"/user-details/{doctor.UserId}", $"/user-details/{patient.UserId}",
            $"/edit-user/{patient.UserId}", "/create-staff", "/admin/master-schedule", "/admin/symptom-mapping",
            $"/admin/doctor-schedule/{doctor.RecordId}", $"/appointments/provider/{doctor.RecordId}",
            $"/provider/settings/{doctor.RecordId}", $"/appointments/patient/{patient.RecordId}",
            $"/appointments/{booked.Id}", "/inventory", "/inventory/add", $"/appointments/{visited}/visit",
            "/front-desk", "/pharmacy", $"/pharmacy/{visitId}", "/admin/audit-log",
            $"/admin/audit-log?patient={other.RecordId}");
        }

    [SkippableTheory]
    [InlineData(Roles.Receptionist, "/front-desk")]
    [InlineData(Roles.Chemist, "/pharmacy")]
    public async Task Staff_start_where_they_work_and_cannot_open_each_others_pages(string position, string start)
        {
        _fixture.SkipUnlessAvailable();
        var person = await _clinic.StaffAsync(position);
        using var client = Client();

        var signedIn = await SignInAsync(client, person.Phone, ClinixDatabaseFixture.Password);
        signedIn.Headers.Location!.ToString().Should().Be(start);

        foreach (var path in new[] { "/front-desk", "/pharmacy", "/admin/audit-log", "/appointments/1/visit" }.Where(p => p != start))
            (await client.GetAsync(path)).Headers.Location!.ToString().Should().Contain("/access-denied", path);
        }

    private async Task OpensAsync(string phone, params string[] paths)
        {
        using var client = Client();
        await SignInAsync(client, phone, ClinixDatabaseFixture.Password);

        foreach (var path in paths)
            {
            var response = await client.GetAsync(path);
            response.StatusCode.Should().Be(HttpStatusCode.OK, path);

            var html = await response.Content.ReadAsStringAsync();
            html.Contains("Access Denied").Should().BeFalse($"{path} is meant for this person");
            html.Contains("Something went wrong on our side").Should().BeFalse($"{path} should load its data");
            InlineScript().IsMatch(html).Should().BeFalse($"{path} would break under the content security policy");
            }
        }

    [SkippableFact]
    public async Task The_configured_administrator_can_sign_in()
        {
        _fixture.SkipUnlessAvailable();
        using var client = Client();

        await SignInAsync(client, ClinixDatabaseFixture.AdminPhone, ClinixDatabaseFixture.Password);

        (await client.GetAsync("/user-management")).StatusCode.Should().Be(HttpStatusCode.OK);
        }

    [SkippableFact]
    public async Task Five_wrong_passwords_lock_the_account()
        {
        _fixture.SkipUnlessAvailable();
        var patient = await _clinic.PatientAsync();
        using var client = Client();

        for (var i = 0; i < 5; i++)
            (await SignInAsync(client, patient.Phone, "Wrong-Pass-1!")).StatusCode.Should().Be(HttpStatusCode.OK);

        (await SignInAsync(client, patient.Phone, ClinixDatabaseFixture.Password)).StatusCode
            .Should().Be(HttpStatusCode.OK, "the right password does not get in during a lockout");
        (await client.GetAsync("/patient/dashboard")).StatusCode.Should().Be(HttpStatusCode.Redirect);
        }

    [SkippableFact]
    public async Task Deactivating_a_user_ends_their_session()
        {
        _fixture.SkipUnlessAvailable();
        var patient = await _clinic.PatientAsync();
        using var client = Client();
        await SignInAsync(client, patient.Phone, ClinixDatabaseFixture.Password);

        using (var scope = _fixture.CreateScope())
            (await scope.ServiceProvider.GetRequiredService<IUserManagementService>()
                .DeleteUserAsync(patient.UserId)).IsSuccess.Should().BeTrue();

        (await client.GetAsync("/patient/dashboard")).StatusCode.Should().Be(HttpStatusCode.Redirect);
        }

    [SkippableFact]
    public async Task Sign_in_does_not_redirect_to_other_sites()
        {
        _fixture.SkipUnlessAvailable();
        var patient = await _clinic.PatientAsync();
        using var client = Client();

        var response = await SignInAsync(
            client, patient.Phone, ClinixDatabaseFixture.Password, "/login?ReturnUrl=https%3A%2F%2Fevil.example%2F");

        response.Headers.Location!.ToString().Should().NotContain("evil.example");
        }

    [SkippableFact]
    public async Task A_visitor_can_register_and_then_sign_in()
        {
        _fixture.SkipUnlessAvailable();
        var phone = ClinicBuilder.NextPhone();
        using var client = Client();

        var response = await PostFormAsync(client, "/register", new()
            {
            ["Input.FullName"] = "New Patient",
            ["Input.Email"] = $"new{phone}@example.com",
            ["Input.Phone"] = phone,
            ["Input.Password"] = ClinixDatabaseFixture.Password
            });

        response.StatusCode.Should().Be(HttpStatusCode.Redirect, await response.Content.ReadAsStringAsync());
        (await SignInAsync(client, phone, ClinixDatabaseFixture.Password)).StatusCode.Should().Be(HttpStatusCode.Redirect);
        }

    private HttpClient Client(string address = "https://localhost")
        => _fixture.App.CreateClient(new WebApplicationFactoryClientOptions
            {
            BaseAddress = new Uri(address),
            AllowAutoRedirect = false
            });

    private static Task<HttpResponseMessage> SignInAsync(
        HttpClient client, string phone, string password, string url = "/login")
        => PostFormAsync(client, url, new() { ["Input.Phone"] = phone, ["Input.Password"] = password });

    /// <summary>Loads the page first, as a browser does, to get its anti-forgery token and form name.</summary>
    private static async Task<HttpResponseMessage> PostFormAsync(
        HttpClient client, string url, Dictionary<string, string> fields)
        {
        var html = await client.GetStringAsync(url);

        foreach (Match hidden in HiddenField().Matches(html))
            fields.TryAdd(hidden.Groups[1].Value, WebUtility.HtmlDecode(hidden.Groups[2].Value));

        return await client.PostAsync(url, new FormUrlEncodedContent(fields));
        }

    [GeneratedRegex("<input type=\"hidden\" name=\"([^\"]+)\" value=\"([^\"]*)\"")]
    private static partial Regex HiddenField();

    [GeneratedRegex("<script(?![^>]*\\bsrc=)(?![^>]*type=\"importmap\")[^>]*>|\\son[a-z]+=\"", RegexOptions.IgnoreCase)]
    private static partial Regex InlineScript();
    }
