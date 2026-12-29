using Clinix.Infrastructure.Background;
using Clinix.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Clinix.Tests.Integration.Messaging;

[Collection(nameof(ClinixDatabaseCollection))]
public class OutboxTests
    {
    private readonly ClinixDatabaseFixture _fixture;
    private readonly ClinicBuilder _clinic;

    public OutboxTests(ClinixDatabaseFixture fixture)
        {
        _fixture = fixture;
        _clinic = new ClinicBuilder(fixture);
        }

    [SkippableFact]
    public async Task A_failed_text_message_is_retried_without_emailing_twice()
        {
        _fixture.SkipUnlessAvailable();
        var worker = _fixture.App.Services.GetRequiredService<OutboxProcessorWorker>();
        var sender = _fixture.App.Services.GetRequiredService<RecordingSender>();
        await ResetAsync();

        var doctor = await _clinic.DoctorAsync();
        var patient = await _clinic.PatientAsync();
        await _clinic.BookAsync(patient, doctor, ClinicBuilder.At(10));

        sender.Emails.Clear();
        sender.FailTextsWith = new HttpRequestException("gateway down");
        await worker.ProcessBatchAsync(default);

        sender.Emails.Should().HaveCount(2, "the patient and the doctor are both told");
        var waiting = await SingleMessageAsync();
        waiting.Processed.Should().BeFalse();
        waiting.AttemptCount.Should().Be(1);

        sender.FailTextsWith = null;
        await MakeDueAsync();
        await worker.ProcessBatchAsync(default);

        sender.Emails.Should().HaveCount(2, "emails already delivered are not sent again");
        sender.Texts.Should().NotBeEmpty();
        (await SingleMessageAsync()).Processed.Should().BeTrue();
        }

    private async Task ResetAsync()
        {
        using var scope = _fixture.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ClinixDbContext>().OutboxMessages.ExecuteDeleteAsync();
        }

    private async Task MakeDueAsync()
        {
        using var scope = _fixture.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ClinixDbContext>().OutboxMessages.ExecuteUpdateAsync(s => s
            .SetProperty(m => m.NextAttemptAtUtc, DateTime.UtcNow.AddMinutes(-1)));
        }

    private async Task<Domain.Entities.OutboxMessage> SingleMessageAsync()
        {
        using var scope = _fixture.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ClinixDbContext>().OutboxMessages.AsNoTracking().SingleAsync();
        }
    }
