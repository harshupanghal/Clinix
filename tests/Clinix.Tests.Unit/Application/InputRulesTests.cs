using Clinix.Application.Common;
using Clinix.Application.Services;
using FluentAssertions;

namespace Clinix.Tests.Unit.Application;

public class InputRulesTests
    {
    [Theory]
    [InlineData("98765 43210", "9876543210")]
    [InlineData(" +91 (98765) 43-210 ", "+919876543210")]
    [InlineData("no digits", "")]
    [InlineData(null, "")]
    public void Phone_numbers_have_one_form(string? typed, string stored)
        => PhoneNumbers.Normalize(typed).Should().Be(stored);

    [Theory]
    [InlineData("Short1!")]
    [InlineData("alllowercase1!")]
    [InlineData("ALLUPPERCASE1!")]
    [InlineData("NoNumbers!!")]
    [InlineData("NoSymbols11")]
    [InlineData(null)]
    public void Weak_passwords_are_refused(string? password)
        => PasswordPolicy.Validate(password).Should().NotBeNull();

    [Fact]
    public void A_password_meeting_every_rule_is_accepted()
        => PasswordPolicy.Validate("Correct-Horse-1").Should().BeNull();

    [Fact]
    public void Working_hours_cover_a_visit_only_when_all_of_it_fits()
        {
        var monday = new DateOnly(2030, 1, 7);
        var week = new WorkingWeek(new Dictionary<DayOfWeek, WorkingHours>
            {
            [DayOfWeek.Monday] = new(TimeSpan.FromHours(9), TimeSpan.FromHours(17))
            });

        DateTimeOffset At(DateOnly day, double hour) => ClinicTime.At(day, TimeSpan.FromHours(hour));

        week.Covers(At(monday, 9), At(monday, 9.5)).Should().BeTrue();
        week.Covers(At(monday, 16.5), At(monday, 17)).Should().BeTrue();
        week.Covers(At(monday, 16.75), At(monday, 17.25)).Should().BeFalse("it runs past closing");
        week.Covers(At(monday.AddDays(1), 10), At(monday.AddDays(1), 10.5)).Should().BeFalse("Tuesday is a day off");
        }
    }
