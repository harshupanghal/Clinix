using Clinix.Domain.ValueObjects;
using FluentAssertions;

namespace Clinix.Tests.Unit.Domain;

/// <summary>
/// DateRange.Overlaps is the predicate the whole scheduling system relies on to
/// decide whether two appointments collide, so its boundary behaviour is pinned
/// down here explicitly.
/// </summary>
public class DateRangeTests
    {
    private static readonly DateTimeOffset Base = new(2026, 3, 1, 9, 0, 0, TimeSpan.Zero);

    private static DateRange Range(int startHour, int endHour) =>
        new(Base.AddHours(startHour), Base.AddHours(endHour));

    [Fact]
    public void Constructor_throws_when_end_precedes_start()
        {
        var act = () => new DateRange(Base.AddHours(2), Base.AddHours(1));

        act.Should().Throw<ArgumentException>();
        }

    [Fact]
    public void Constructor_allows_a_zero_length_range()
        {
        var act = () => new DateRange(Base, Base);

        act.Should().NotThrow();
        }

    [Fact]
    public void Duration_is_the_span_between_start_and_end()
        {
        Range(0, 2).Duration.Should().Be(TimeSpan.FromHours(2));
        }

    [Fact]
    public void Partially_overlapping_ranges_overlap()
        {
        Range(0, 2).Overlaps(Range(1, 3)).Should().BeTrue();
        }

    [Fact]
    public void Overlap_is_symmetric()
        {
        var a = Range(0, 2);
        var b = Range(1, 3);

        a.Overlaps(b).Should().Be(b.Overlaps(a));
        }

    [Fact]
    public void A_range_fully_containing_another_overlaps_it()
        {
        Range(0, 5).Overlaps(Range(1, 2)).Should().BeTrue();
        Range(1, 2).Overlaps(Range(0, 5)).Should().BeTrue();
        }

    [Fact]
    public void Adjacent_ranges_do_not_overlap()
        {
        // A 09:00-10:00 slot and a 10:00-11:00 slot are back-to-back bookings,
        // not a conflict. Half-open intervals are what make that work.
        Range(0, 1).Overlaps(Range(1, 2)).Should().BeFalse();
        }

    [Fact]
    public void Disjoint_ranges_do_not_overlap()
        {
        Range(0, 1).Overlaps(Range(5, 6)).Should().BeFalse();
        }

    [Fact]
    public void WithNewStart_and_WithNewEnd_leave_the_original_untouched()
        {
        var original = Range(0, 2);

        var movedStart = original.WithNewStart(Base.AddHours(1));
        var movedEnd = original.WithNewEnd(Base.AddHours(3));

        original.Start.Should().Be(Base);
        original.End.Should().Be(Base.AddHours(2));
        movedStart.Start.Should().Be(Base.AddHours(1));
        movedStart.End.Should().Be(original.End);
        movedEnd.Start.Should().Be(original.Start);
        movedEnd.End.Should().Be(Base.AddHours(3));
        }
    }
