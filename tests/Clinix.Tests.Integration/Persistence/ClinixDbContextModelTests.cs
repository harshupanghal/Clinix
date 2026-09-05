using Clinix.Domain.Entities;
using Clinix.Domain.Entities.ApplicationUsers;
using Clinix.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace Clinix.Tests.Integration.Persistence;

/// <summary>
/// Validates the EF Core model without needing a live database. Building the
/// model runs every OnModelCreating rule, so mapping mistakes surface here
/// rather than at first request. Real database round-trips arrive with
/// Testcontainers in a later phase.
/// </summary>
public class ClinixDbContextModelTests
    {
    private static ClinixDbContext CreateContext()
        {
        var options = new DbContextOptionsBuilder<ClinixDbContext>()
            .UseSqlServer("Server=none;Database=none;Trusted_Connection=True;")
            .Options;

        return new ClinixDbContext(options);
        }

    [Fact]
    public void The_model_builds_without_error()
        {
        using var db = CreateContext();

        var act = () => db.Model.GetEntityTypes().ToList();

        act.Should().NotThrow();
        }

    [Fact]
    public void Every_expected_entity_is_mapped()
        {
        using var db = CreateContext();

        var mapped = db.Model.GetEntityTypes().Select(e => e.ClrType).ToList();

        mapped.Should().Contain(new[]
        {
            typeof(User), typeof(Patient), typeof(Doctor), typeof(Staff),
            typeof(Appointment), typeof(FollowUp), typeof(Provider), typeof(OutboxMessage)
        });
        }

    [Fact]
    public void Phone_numbers_are_unique()
        {
        using var db = CreateContext();

        var unique = db.Model.FindEntityType(typeof(User))!
            .GetIndexes()
            .Where(i => i.IsUnique)
            .SelectMany(i => i.Properties)
            .Select(p => p.Name);

        unique.Should().Contain(nameof(User.Phone));
        }

    [Fact]
    public void Appointments_are_indexed_for_the_provider_conflict_lookup()
        {
        using var db = CreateContext();

        var indexedProperties = db.Model.FindEntityType(typeof(Appointment))!
            .GetIndexes()
            .Select(i => string.Join(",", i.Properties.Select(p => p.Name)))
            .ToList();

        indexedProperties.Should().Contain(i => i.Contains(nameof(Appointment.ProviderId)));
        }

    [Fact]
    public void The_appointment_window_is_mapped_as_an_owned_value_object()
        {
        using var db = CreateContext();

        var when = db.Model.FindEntityType(typeof(Appointment))!
            .FindNavigation(nameof(Appointment.When));

        when.Should().NotBeNull("DateRange is persisted as an owned type");
        when!.TargetEntityType.IsOwned().Should().BeTrue();
        }

    [Fact]
    public void The_outbox_is_indexed_for_the_relay_query()
        {
        using var db = CreateContext();

        var indexes = db.Model.FindEntityType(typeof(OutboxMessage))!
            .GetIndexes()
            .Select(i => string.Join(",", i.Properties.Select(p => p.Name)))
            .ToList();

        indexes.Should().Contain(i => i.Contains(nameof(OutboxMessage.Processed)));
        }
    }
