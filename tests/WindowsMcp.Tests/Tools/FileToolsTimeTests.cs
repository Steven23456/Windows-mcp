using System.ComponentModel;
using System.Reflection;
using FluentAssertions;
using WindowsMcp.Tools;
using Xunit;

namespace WindowsMcp.Tests.Tools;

/// <summary>
/// P2 step 2 (WMCP-05, docs/plans/P2-file-search-and-edit.md): <see cref="FileTools.ParseCutoffUtc"/>
/// turns <c>modified_since</c> into a UTC instant. Two strings that describe the same instant give
/// the same result on any host zone; a string with no offset is local time in the zone passed
/// (decision 2: the host's, in production); the spring-forward gap is refused and the fall-back
/// hour takes the earlier instant. The zone is passed in, so nothing here depends on the host.
/// </summary>
[Trait("Category", "Unit")]
public class FileToolsTimeTests
{
    private static TimeZoneInfo Zone(string windowsId) => TimeZoneInfo.FindSystemTimeZoneById(windowsId);

    private static TimeZoneInfo Eastern => Zone("Eastern Standard Time");

    private static DateTime Utc(int year, int month, int day, int hour, int minute = 0) =>
        new(year, month, day, hour, minute, 0, DateTimeKind.Utc);

    /// <summary>The Astra repro's three spellings of 15:00Z, under three host zones.</summary>
    [Theory]
    [InlineData("2026-12-01T15:00:00Z", "Eastern Standard Time")]
    [InlineData("2026-12-01T10:00:00-05:00", "Eastern Standard Time")]
    [InlineData("2026-12-01T16:00:00+01:00", "Eastern Standard Time")]
    [InlineData("2026-12-01T15:00:00Z", "Tokyo Standard Time")]
    [InlineData("2026-12-01T10:00:00-05:00", "Tokyo Standard Time")]
    [InlineData("2026-12-01T16:00:00+01:00", "UTC")]
    [InlineData("2026-12-01T15:00:00+00:00", "Eastern Standard Time")]
    [InlineData("2026-12-01T15:00:00.0000000Z", "Tokyo Standard Time")]
    public void Equivalent_instants_parse_equal(string text, string zone)
    {
        var parsed = FileTools.ParseCutoffUtc(text, Zone(zone));

        parsed.Should().Be(Utc(2026, 12, 1, 15));
        parsed.Kind.Should().Be(DateTimeKind.Utc, "the service asserts the kind");
    }

    /// <summary>Decision 2 (recommended, decided): no offset means local time in the zone passed.</summary>
    [Theory]
    [InlineData("2026-12-01T10:00", "Eastern Standard Time", 15, 0)]
    [InlineData("2026-12-01T10:00:00", "Eastern Standard Time", 15, 0)]
    [InlineData("2026-12-01T10:00", "Tokyo Standard Time", 1, 0)]
    [InlineData("2026-12-01T10:00", "UTC", 10, 0)]
    [InlineData("2026-07-01T10:00", "Eastern Standard Time", 14, 0)]   // summer: -04:00
    public void No_offset_is_local_time(string text, string zone, int utcHour, int utcMinute)
    {
        var parsed = FileTools.ParseCutoffUtc(text, Zone(zone));

        var day = text.StartsWith("2026-07", StringComparison.Ordinal) ? (7, 1) : (12, 1);
        parsed.Should().Be(Utc(2026, day.Item1, day.Item2, utcHour, utcMinute));
        parsed.Kind.Should().Be(DateTimeKind.Utc);
    }

    /// <summary>A date alone is local midnight: 2026-12-01 in Eastern is 05:00Z.</summary>
    [Fact]
    public void A_date_alone_is_local_midnight()
    {
        var parsed = FileTools.ParseCutoffUtc("2026-12-01", Eastern);

        parsed.Should().Be(Utc(2026, 12, 1, 5));
        parsed.Kind.Should().Be(DateTimeKind.Utc);
    }

    /// <summary>"Invalid local time (inside the spring-forward gap): ArgumentException naming the gap."</summary>
    [Fact]
    public void Spring_forward_gap_is_refused()
    {
        var act = () => FileTools.ParseCutoffUtc("2026-03-08T02:30", Eastern);

        var message = act.Should().Throw<ArgumentException>().Which.Message;
        message.Should().Contain("2026-03-08T02:30", "the refusal quotes what was sent");
        message.Should().MatchRegex(@"(?i)gap|does not exist|doesn't exist|nonexistent|non-existent|skipped",
            "and says why: that wall-clock time never happened in this zone");
    }

    /// <summary>
    /// "Ambiguous local time (the fall-back hour): use the earlier UTC instant, which is the one
    /// with the daylight offset (for Eastern, 01:30 → -04:00 → 05:30Z, not 06:30Z)."
    /// ConvertTimeToUtc's default for an ambiguous time is the standard offset - 06:30Z.
    /// </summary>
    [Fact]
    public void Fall_back_hour_takes_the_earlier_instant()
    {
        var parsed = FileTools.ParseCutoffUtc("2026-11-01T01:30", Eastern);

        parsed.Should().Be(Utc(2026, 11, 1, 5, 30));
        parsed.Kind.Should().Be(DateTimeKind.Utc);
    }

    /// <summary>An explicit offset is never second-guessed by the zone, even inside that zone's gap or fall-back hour.</summary>
    [Theory]
    [InlineData("2026-03-08T02:30:00-05:00", 7, 30, 3, 8)]
    [InlineData("2026-11-01T01:30:00-05:00", 6, 30, 11, 1)]
    public void An_explicit_offset_inside_a_transition_is_taken_as_written(string text, int hour, int minute, int month, int day)
    {
        FileTools.ParseCutoffUtc(text, Eastern).Should().Be(Utc(2026, month, day, hour, minute));
    }

    /// <summary>Ticks survive: the inclusive cutoff is compared to the tick, so the parse must not round.</summary>
    [Fact]
    public void Fractional_seconds_are_kept_to_the_tick()
    {
        FileTools.ParseCutoffUtc("2026-06-01T12:00:00.1234567Z", Eastern)
            .Should().Be(Utc(2026, 6, 1, 12).AddTicks(1234567));
    }

    [Theory]
    [InlineData("last tuesday")]
    [InlineData("2026-13-01")]
    public void Garbage_is_refused_quoting_it(string text)
    {
        var act = () => FileTools.ParseCutoffUtc(text, Eastern);

        act.Should().Throw<ArgumentException>().Which.Message.Should().Contain($"'{text}'");
    }
    /// <summary>
    /// An instant whose UTC value falls outside DateTime's range (an offset pushes year 1 below
    /// 0001-01-01Z, or year 9999 past its end) is refused as a caller error naming modified_since
    /// and quoting the input - not an ArgumentOutOfRangeException from deep in the conversion.
    /// </summary>
    [Theory]
    [InlineData("0001-01-01T00:00:00+14:00")]
    [InlineData("9999-12-31T23:59:59-14:00")]
    public void An_offset_that_leaves_the_representable_range_is_refused(string text)
    {
        var act = () => FileTools.ParseCutoffUtc(text, Eastern);

        var ex = act.Should().ThrowExactly<ArgumentException>().Which;
        ex.ParamName.Should().Be("modified_since");
        ex.Message.Should().Contain($"'{text}'");
    }

    // ==== P2 review F6: only the ISO 8601 shape is accepted ==========================================

    /// <summary>
    /// F6: <c>modified_since</c> accepts only <c>yyyy-MM-dd</c>, optionally <c>T</c> or a space and
    /// <c>HH:mm</c> with optional <c>:ss</c> and fraction (1-7 digits), then optionally <c>Z</c>,
    /// <c>±HH</c>, <c>±HHmm</c> or <c>±HH:mm</c>. Everything else is refused with an
    /// ArgumentException naming modified_since and quoting the input. The first five are the
    /// decided rows (today DateTime.TryParse takes each of them, so 12/01/2026 and 01/12/2026 are
    /// silently two different days); the rest are the family the grammar implies.
    /// </summary>
    [Theory]
    [InlineData("12/01/2026")]
    [InlineData("01/12/2026")]
    [InlineData("Dec 1")]
    [InlineData("10:00")]
    [InlineData("Tuesday, 01 December 2026")]
    [InlineData("2026/12/01")]
    [InlineData("2026-12-1")]
    [InlineData("20261201")]
    [InlineData("2026-12-01T10")]
    [InlineData("2026-12-01T10:00:00.12345678Z")]
    [InlineData("2026-12-01T10:00+5")]
    [InlineData("2026-12-01T10:00 +05:00")]
    [InlineData("2026-12-01T10:00:00Z trailing")]
    [InlineData("1 December 2026")]
    [InlineData("2026-12-01T10:00:00 PM")]
    [InlineData("２０２６-12-01")]   // fullwidth digits: a regex \d would match them
    public void Only_the_iso_8601_shape_is_accepted(string text)
    {
        var act = () => FileTools.ParseCutoffUtc(text, Eastern);

        var ex = act.Should().ThrowExactly<ArgumentException>().Which;
        ex.ParamName.Should().Be("modified_since");
        ex.Message.Should().Contain($"'{text}'", "the refusal quotes what was sent");
    }

    /// <summary>
    /// F6, the accepted side: a space instead of T, an hour-only offset, an hour-minute offset with
    /// and without the colon, a fraction, and a date alone. Each is the instant the grammar says.
    /// </summary>
    [Theory]
    [InlineData("2026-12-01 10:00", 2026, 12, 1, 15, 0)]             // decided: space separator, local (Eastern -05:00)
    [InlineData("2026-12-01T10:00+05", 2026, 12, 1, 5, 0)]           // decided: ±HH
    [InlineData("2026-12-01T10:00+0530", 2026, 12, 1, 4, 30)]
    [InlineData("2026-12-01T10:00-05:00", 2026, 12, 1, 15, 0)]
    [InlineData("2026-12-01 10:00:00Z", 2026, 12, 1, 10, 0)]
    [InlineData("2026-12-01", 2026, 12, 1, 5, 0)]
    public void The_iso_8601_shapes_are_accepted(string text, int year, int month, int day, int hour, int minute)
    {
        var parsed = FileTools.ParseCutoffUtc(text, Eastern);

        parsed.Should().Be(Utc(year, month, day, hour, minute));
        parsed.Kind.Should().Be(DateTimeKind.Utc);
    }

    /// <summary>F6: a fraction of 1 to 7 digits is accepted and kept to the tick.</summary>
    [Theory]
    [InlineData("2026-12-01T10:00:00.5Z", 5_000_000)]
    [InlineData("2026-12-01T10:00:00.1234567Z", 1_234_567)]
    public void A_fraction_of_one_to_seven_digits_is_accepted(string text, long ticks)
    {
        FileTools.ParseCutoffUtc(text, Eastern).Should().Be(Utc(2026, 12, 1, 10).AddTicks(ticks));
    }

    /// <summary>Surrounding whitespace (a pasted value) is not part of the instant.</summary>
    [Theory]
    [InlineData("  2026-12-01T15:00:00Z ")]
    [InlineData("\t2026-12-01T10:00:00-05:00\n")]
    public void Surrounding_whitespace_is_ignored(string text)
    {
        FileTools.ParseCutoffUtc(text, Zone("Tokyo Standard Time")).Should().Be(Utc(2026, 12, 1, 15));
    }

    // ==== P2 round 2, decision B (R2-3): the rest of ISO 8601 / RFC 3339 =============================

    /// <summary>
    /// R2-3: RFC 3339 allows a lowercase <c>t</c> separator and a lowercase <c>z</c>. Each is the
    /// same instant as its uppercase spelling; a lowercase t with no offset is still local time
    /// (Eastern, -05:00 in December).
    /// </summary>
    [Theory]
    [InlineData("2026-12-01t10:00:00z", 10)]
    [InlineData("2026-12-01t10:00:00Z", 10)]
    [InlineData("2026-12-01T10:00:00z", 10)]
    [InlineData("2026-12-01t10:00z", 10)]
    [InlineData("2026-12-01t10:00:00+05:00", 5)]
    [InlineData("2026-12-01t10:00", 15)]
    public void A_lowercase_t_and_z_are_accepted(string text, int utcHour)
    {
        var parsed = FileTools.ParseCutoffUtc(text, Eastern);

        parsed.Should().Be(Utc(2026, 12, 1, utcHour));
        parsed.Kind.Should().Be(DateTimeKind.Utc);
    }

    /// <summary>
    /// R2-3: ISO 8601 allows a comma as the decimal sign. <c>10:00:00,5</c> is half a second past
    /// ten, kept to the tick like the full-stop form, with or without an offset.
    /// </summary>
    [Theory]
    [InlineData("2026-12-01T10:00:00,5Z", 10, 5_000_000)]
    [InlineData("2026-12-01T10:00:00,1234567Z", 10, 1_234_567)]
    [InlineData("2026-12-01T10:00:00,5-05:00", 15, 5_000_000)]
    [InlineData("2026-12-01T10:00:00,5", 15, 5_000_000)]               // local, Eastern
    [InlineData("2026-12-01t10:00:00,25z", 10, 2_500_000)]
    public void A_comma_decimal_is_accepted(string text, int utcHour, long ticks)
    {
        var parsed = FileTools.ParseCutoffUtc(text, Eastern);

        parsed.Should().Be(Utc(2026, 12, 1, utcHour).AddTicks(ticks));
        parsed.Kind.Should().Be(DateTimeKind.Utc);
    }

    /// <summary>
    /// R2-3: <c>T24:00</c> is the end of that day, the same instant as 00:00 the next day - across a
    /// month and a year end too. With an offset or Z it is that instant; without one it is local
    /// midnight (Eastern: 2026-12-02T00:00 local = 05:00Z).
    /// </summary>
    [Theory]
    [InlineData("2026-12-01T24:00Z", 2026, 12, 2, 0)]
    [InlineData("2026-12-01T24:00:00Z", 2026, 12, 2, 0)]
    [InlineData("2026-12-01T24:00:00.0000000Z", 2026, 12, 2, 0)]
    [InlineData("2026-12-01T24:00:00+01:00", 2026, 12, 1, 23)]
    [InlineData("2026-12-01T24:00", 2026, 12, 2, 5)]                   // local, Eastern
    [InlineData("2026-12-01 24:00:00", 2026, 12, 2, 5)]                // space separator, local
    [InlineData("2026-12-01t24:00z", 2026, 12, 2, 0)]
    [InlineData("2026-11-30T24:00Z", 2026, 12, 1, 0)]                  // month end
    [InlineData("2026-12-31T24:00Z", 2027, 1, 1, 0)]                   // year end
    [InlineData("2026-02-28T24:00Z", 2026, 3, 1, 0)]                   // not a leap year
    public void T24_00_is_midnight_at_the_end_of_that_day(string text, int year, int month, int day, int hour)
    {
        var parsed = FileTools.ParseCutoffUtc(text, Eastern);

        parsed.Should().Be(Utc(year, month, day, hour));
        parsed.Kind.Should().Be(DateTimeKind.Utc);
    }

    /// <summary>
    /// R2-3: a date with an offset and no time is midnight at that offset - the offset decides, not
    /// the host zone (the same value under Eastern and Tokyo). <c>2026-12-01Z</c> (the zero offset
    /// spelled Z) is included on the reading "yyyy-MM-dd, optional time, optional Z or offset".
    /// </summary>
    [Theory]
    [InlineData("2026-12-01-05", "Eastern Standard Time", 2026, 12, 1, 5, 0)]
    [InlineData("2026-12-01-05", "Tokyo Standard Time", 2026, 12, 1, 5, 0)]
    [InlineData("2026-12-01-05:00", "Eastern Standard Time", 2026, 12, 1, 5, 0)]
    [InlineData("2026-12-01-0500", "Tokyo Standard Time", 2026, 12, 1, 5, 0)]
    [InlineData("2026-12-01+05:00", "Eastern Standard Time", 2026, 11, 30, 19, 0)]
    [InlineData("2026-12-01+05:00", "Tokyo Standard Time", 2026, 11, 30, 19, 0)]
    [InlineData("2026-12-01+0530", "Eastern Standard Time", 2026, 11, 30, 18, 30)]
    [InlineData("2026-12-01+00:00", "Tokyo Standard Time", 2026, 12, 1, 0, 0)]
    [InlineData("2026-12-01Z", "Eastern Standard Time", 2026, 12, 1, 0, 0)]
    [InlineData("2026-12-01Z", "Tokyo Standard Time", 2026, 12, 1, 0, 0)]
    public void A_date_with_an_offset_is_midnight_at_that_offset(string text, string zone, int year, int month, int day, int hour, int minute)
    {
        var parsed = FileTools.ParseCutoffUtc(text, Zone(zone));

        parsed.Should().Be(Utc(year, month, day, hour, minute));
        parsed.Kind.Should().Be(DateTimeKind.Utc);
    }

    /// <summary>
    /// R2-3's boundaries: 24 is an hour only as exactly 24:00[:00[.0...]], a comma fraction has the
    /// same 1-7 digits as a full stop, and T24:00 does not turn an invalid date into a valid next
    /// day. Each is refused with an ArgumentException naming modified_since and quoting the input.
    /// </summary>
    [Theory]
    [InlineData("2026-12-01T24:01")]
    [InlineData("2026-12-01T24:00:01")]
    [InlineData("2026-12-01T24:00:00.1Z")]
    [InlineData("2026-12-01T24:00:00,0000001Z")]
    [InlineData("2026-12-01T25:00")]
    [InlineData("2026-02-30T24:00Z")]
    [InlineData("2026-12-01T10:00:00,12345678Z")]
    [InlineData("2026-12-01T10:00:00,Z")]
    [InlineData("2026-12-01T10:00,5")]
    [InlineData("2026-12-01-5")]
    [InlineData("2026-12-01 -05:00")]
    public void Malformed_r2_3_shapes_are_refused(string text)
    {
        var act = () => FileTools.ParseCutoffUtc(text, Eastern);

        var ex = act.Should().ThrowExactly<ArgumentException>().Which;
        ex.ParamName.Should().Be("modified_since");
        ex.Message.Should().Contain($"'{text}'", "the refusal quotes what was sent");
    }

    /// <summary>
    /// R2-3: T24:00 on the last representable day has no next day in DateTime: refused as a caller
    /// error naming modified_since, not an ArgumentOutOfRangeException.
    /// </summary>
    [Theory]
    [InlineData("9999-12-31T24:00Z")]
    [InlineData("9999-12-31T24:00")]
    public void T24_00_on_the_last_representable_day_is_refused(string text)
    {
        var act = () => FileTools.ParseCutoffUtc(text, Eastern);

        var ex = act.Should().ThrowExactly<ArgumentException>().Which;
        ex.ParamName.Should().Be("modified_since");
        ex.Message.Should().Contain($"'{text}'");
    }

    // ==== P2 round 2 GREEN: the end-of-day overflow guards, at every offset ===========================

    /// <summary>
    /// GREEN B8 (defect): the offset guard compares the UTC instant of 00:00 with MaxValue - 1 day,
    /// but <c>DateTimeOffset.AddDays</c> range-checks the CLOCK time too. At a positive offset the
    /// last day's 00:00 is still a day short of MaxValue in UTC, so the guard lets it through, and
    /// the clock time 9999-12-31 + 1 day throws ArgumentOutOfRangeException - which the call-tool
    /// filter masks as "An error occurred invoking 'file_search'". The instant itself is
    /// representable (10000-01-01T00:00+05:00 = 9999-12-31T19:00Z), and "refused past MaxValue - 1
    /// day" does not apply to it, so it is returned. The +00:01 row is the smallest such offset.
    /// </summary>
    [Theory]
    [InlineData("9999-12-31T24:00+05:00", 19, 0)]
    [InlineData("9999-12-31T24:00:00+14:00", 10, 0)]
    [InlineData("9999-12-31T24:00+00:01", 23, 59)]
    [InlineData("9999-12-31t24:00:00,0+0530", 18, 30)]
    public void T24_00_on_the_last_day_at_a_positive_offset_is_the_representable_instant(string text, int utcHour, int utcMinute)
    {
        var parsed = FileTools.ParseCutoffUtc(text, Eastern);

        parsed.Should().Be(new DateTime(9999, 12, 31, utcHour, utcMinute, 0, DateTimeKind.Utc));
        parsed.Kind.Should().Be(DateTimeKind.Utc);
    }

    /// <summary>
    /// GREEN B9 (guard for the offset guard): at a zero or negative offset the last day's 24:00 is
    /// past DateTime.MaxValue in UTC - refused as a caller error naming modified_since, whatever the
    /// spelling of the zero offset.
    /// </summary>
    [Theory]
    [InlineData("9999-12-31T24:00+00:00")]
    [InlineData("9999-12-31t24:00z")]
    [InlineData("9999-12-31T24:00-05:00")]
    [InlineData("9999-12-31T24:00:00.0000000-0001")]
    public void T24_00_on_the_last_day_at_a_zero_or_negative_offset_is_refused(string text)
    {
        var act = () => FileTools.ParseCutoffUtc(text, Eastern);

        var ex = act.Should().ThrowExactly<ArgumentException>().Which;
        ex.ParamName.Should().Be("modified_since");
        ex.Message.Should().Contain($"'{text}'");
    }

    /// <summary>
    /// GREEN B10: the day before the last is the last day 24:00 can name - at any offset and as
    /// local time, the next day's midnight is returned (the add-day step), not refused.
    /// </summary>
    [Theory]
    [InlineData("9999-12-30T24:00Z", "Eastern Standard Time", 0)]
    [InlineData("9999-12-30T24:00-05:00", "Eastern Standard Time", 5)]
    [InlineData("9999-12-30T24:00", "Eastern Standard Time", 5)]
    [InlineData("9999-12-30T24:00", "UTC", 0)]
    public void T24_00_on_the_day_before_the_last_is_the_last_midnight(string text, string zone, int utcHour)
    {
        FileTools.ParseCutoffUtc(text, Zone(zone)).Should().Be(new DateTime(9999, 12, 31, utcHour, 0, 0, DateTimeKind.Utc));
    }

    /// <summary>
    /// GREEN B11 (property): near either end of DateTime's range, every value is either a UTC
    /// instant or an ArgumentException naming modified_since - never ArgumentOutOfRangeException or
    /// anything else the call-tool filter would mask. Under a zone behind UTC and one ahead of it.
    /// </summary>
    [Theory]
    [InlineData("9999-12-31T24:00+05:00")]
    [InlineData("9999-12-31T24:00")]
    [InlineData("9999-12-31T23:59:59.9999999")]
    [InlineData("9999-12-31T23:59-05:00")]
    [InlineData("9999-12-31T23:59+05:00")]
    [InlineData("9999-12-31")]
    [InlineData("9999-12-31+05:00")]
    [InlineData("0001-01-01T00:00")]
    [InlineData("0001-01-01T00:00+05:00")]
    [InlineData("0001-01-01T24:00+05:00")]
    [InlineData("0001-01-01T24:00-05:00")]
    [InlineData("0001-01-01")]
    public void Values_at_the_ends_of_the_range_are_an_instant_or_a_caller_error(string text)
    {
        foreach (var zone in new[] { "Eastern Standard Time", "Tokyo Standard Time" })
        {
            Exception? failure = null;
            DateTime parsed = default;
            try
            {
                parsed = FileTools.ParseCutoffUtc(text, Zone(zone));
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            if (failure is null)
                parsed.Kind.Should().Be(DateTimeKind.Utc, "{0} under {1} parsed to a UTC instant", text, zone);
            else
            {
                failure.Should().BeOfType<ArgumentException>("{0} under {1} must be a caller-facing refusal, got {2}: {3}", text, zone, failure.GetType().Name, failure.Message);
                ((ArgumentException)failure).ParamName.Should().Be("modified_since");
            }
        }
    }

    // ==== P2 round 3 (R3-3): a whole day whose midnight is in the spring-forward gap ==================

    /// <summary>
    /// R3-3: where the clocks spring forward AT midnight (Chile: 2026-09-06 00:00 -04:00 jumps to
    /// 01:00 -03:00; Cuba: 2026-03-08 00:00 -05:00 jumps to 01:00 -04:00) a date alone, or the
    /// previous day's 24:00, names the start of a day whose 00:00 never happens. The cutoff is the
    /// first instant of that day - the end of the gap - not a refusal. Today both are refused as a
    /// time in the gap.
    /// </summary>
    [Theory]
    [InlineData("2026-09-06", "Pacific SA Standard Time", 9, 6, 4)]
    [InlineData("2026-09-05T24:00", "Pacific SA Standard Time", 9, 6, 4)]
    [InlineData("2026-09-05T24:00:00", "Pacific SA Standard Time", 9, 6, 4)]
    [InlineData("2026-09-05 24:00", "Pacific SA Standard Time", 9, 6, 4)]
    [InlineData("2026-03-08", "Cuba Standard Time", 3, 8, 5)]
    [InlineData("2026-03-07T24:00", "Cuba Standard Time", 3, 8, 5)]
    public void A_day_whose_midnight_is_in_the_gap_starts_at_the_end_of_the_gap(string text, string zone, int month, int day, int utcHour)
    {
        var tz = Zone(zone);
        tz.IsInvalidTime(new DateTime(2026, month, day, 0, 0, 0, DateTimeKind.Unspecified))
            .Should().BeTrue($"precondition: {month}/{day} 00:00 is in {zone}'s spring-forward gap on this host's time-zone data");

        var parsed = FileTools.ParseCutoffUtc(text, tz);

        parsed.Should().Be(Utc(2026, month, day, utcHour), "the first instant of that day is where the gap ends");
        parsed.Kind.Should().Be(DateTimeKind.Utc);
        TimeZoneInfo.ConvertTimeFromUtc(parsed, tz).Should().Be(new DateTime(2026, month, day, 1, 0, 0),
            "the first wall-clock time of that day is 01:00");
    }

    /// <summary>
    /// R3-3's boundary: a time of day the caller wrote out that falls in the gap is still refused,
    /// even 00:00 - only a date alone and 24:00 mean "the start of the day".
    /// </summary>
    [Theory]
    [InlineData("2026-09-06T00:00", "Pacific SA Standard Time")]
    [InlineData("2026-09-06T00:00:00", "Pacific SA Standard Time")]
    [InlineData("2026-09-06T00:30", "Pacific SA Standard Time")]
    [InlineData("2026-03-08T00:00", "Cuba Standard Time")]
    [InlineData("2026-03-08T00:59:59", "Cuba Standard Time")]
    [InlineData("2026-03-08T02:30", "Eastern Standard Time")]
    public void An_explicit_time_in_the_gap_is_still_refused(string text, string zone)
    {
        var act = () => FileTools.ParseCutoffUtc(text, Zone(zone));

        var ex = act.Should().ThrowExactly<ArgumentException>().Which;
        ex.ParamName.Should().Be("modified_since");
        ex.Message.Should().Contain($"'{text}'", "the refusal quotes what was sent");
        ex.Message.Should().MatchRegex(@"(?i)gap|does not exist", "and says why");
    }

    /// <summary>
    /// R3-3 changes nothing where midnight exists: Eastern springs forward at 02:00, so its
    /// spring-forward day, and the day before's 24:00, are local midnight at -05:00; a day in each
    /// half of the year keeps its offset.
    /// </summary>
    [Theory]
    [InlineData("2026-03-08", 3, 8, 5)]
    [InlineData("2026-03-07T24:00", 3, 8, 5)]
    [InlineData("2026-11-01", 11, 1, 4)]
    [InlineData("2026-07-01", 7, 1, 4)]
    [InlineData("2026-12-01", 12, 1, 5)]
    public void Eastern_dates_are_still_local_midnight(string text, int month, int day, int utcHour)
    {
        FileTools.ParseCutoffUtc(text, Eastern).Should().Be(Utc(2026, month, day, utcHour));
    }

    /// <summary>
    /// R3-3, the description: file_search tells the caller that a date alone means the start of
    /// that day (or its first instant) - the rule that makes a gap-midnight day valid.
    /// </summary>
    [Fact]
    public void The_file_search_description_says_a_date_alone_is_the_start_of_that_day()
    {
        var method = typeof(FileTools).GetMethod(nameof(FileTools.FileSearch))!;
        var text = method.GetCustomAttribute<DescriptionAttribute>()!.Description + " " +
                   method.GetParameters().Single(p => p.Name == "modified_since").GetCustomAttribute<DescriptionAttribute>()!.Description;

        text.Should().MatchRegex(@"(?i)date alone", "the description names the date-alone form");
        text.Should().MatchRegex(@"(?i)start of (that|the) day|first instant",
            "and says what it means: the start of that day, which is not always 00:00");
    }

    // ==== P2 round 3 GREEN (R3-3): the end of the gap to the minute, and a gap across midnight =========

    /// <summary>
    /// A zone at -04:00 whose clocks jump by <paramref name="delta"/> at <paramref name="hour"/>:<paramref name="minute"/>
    /// local on the 6th of September, and back on the 5th of April - a gap no real zone has, so the
    /// end of the gap is not on the hour.
    /// </summary>
    private static TimeZoneInfo GapZone(int hour, int minute, TimeSpan delta, int day = 6)
    {
        var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
            new DateTime(2000, 1, 1), new DateTime(2099, 12, 31), delta,
            TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, hour, minute, 0), 9, day),
            TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 0, 0, 0), 4, 5));
        return TimeZoneInfo.CreateCustomTimeZone("WMCP gap test", TimeSpan.FromHours(-4), "WMCP gap test", "WMCP standard", "WMCP daylight", [rule]);
    }

    /// <summary>
    /// R3-3, "the first valid instant": a 30-minute gap at midnight starts the day at 00:30 local
    /// (-03:30, so 04:00Z) - not at 01:00, where a step of an hour would land.
    /// </summary>
    [Theory]
    [InlineData("2026-09-06")]
    [InlineData("2026-09-05T24:00")]
    public void A_day_whose_midnight_is_in_a_half_hour_gap_starts_half_an_hour_in(string text)
    {
        var tz = GapZone(0, 0, TimeSpan.FromMinutes(30));
        tz.IsInvalidTime(new DateTime(2026, 9, 6, 0, 0, 0)).Should().BeTrue("precondition: 00:00 is in the gap");
        tz.IsInvalidTime(new DateTime(2026, 9, 6, 0, 30, 0)).Should().BeFalse("precondition: 00:30 is the end of the gap");

        var parsed = FileTools.ParseCutoffUtc(text, tz);

        parsed.Should().Be(Utc(2026, 9, 6, 4, 0), "00:30 at -03:30 is the first instant of the day");
        TimeZoneInfo.ConvertTimeFromUtc(parsed, tz).Should().Be(new DateTime(2026, 9, 6, 0, 30, 0));
    }

    /// <summary>
    /// R3-3 where the gap straddles midnight (23:30 on the 5th to 00:30 on the 6th): the date alone,
    /// or the 5th's 24:00, is 00:30 on the 6th (-03:00, 03:30Z); the gap's own minutes on either side
    /// of midnight, written out, are still refused; and the 5th, whose midnight exists, is 00:00.
    /// </summary>
    [Fact]
    public void A_gap_across_midnight_starts_the_next_day_at_its_end_and_still_refuses_its_minutes()
    {
        var tz = GapZone(23, 30, TimeSpan.FromHours(1), day: 5);

        FileTools.ParseCutoffUtc("2026-09-06", tz).Should().Be(Utc(2026, 9, 6, 3, 30));
        FileTools.ParseCutoffUtc("2026-09-05T24:00", tz).Should().Be(Utc(2026, 9, 6, 3, 30));
        FileTools.ParseCutoffUtc("2026-09-05", tz).Should().Be(Utc(2026, 9, 5, 4, 0), "the day the gap starts on has its midnight");
        foreach (var inGap in new[] { "2026-09-05T23:45", "2026-09-06T00:15", "2026-09-06T00:00" })
        {
            var act = () => FileTools.ParseCutoffUtc(inGap, tz);
            act.Should().ThrowExactly<ArgumentException>("{0} is written out and falls in the gap", inGap)
                .Which.ParamName.Should().Be("modified_since");
        }
    }

    /// <summary>
    /// R3-3, the description's other half: an explicit local time in the gap is refused, and a date
    /// alone whose midnight is skipped starts at the end of the gap.
    /// </summary>
    [Fact]
    public void The_file_search_description_says_an_explicit_gap_time_is_refused_and_a_skipped_midnight_starts_at_the_gap_end()
    {
        var text = typeof(FileTools).GetMethod(nameof(FileTools.FileSearch))!.GetCustomAttribute<DescriptionAttribute>()!.Description;

        text.Should().MatchRegex(@"(?i)explicit local time[^.]*(gap|does not exist)[^.]*refused", "an explicit time in the gap is refused");
        text.Should().MatchRegex(@"(?i)date alone whose midnight is skipped starts at the end of the gap");
    }
}
