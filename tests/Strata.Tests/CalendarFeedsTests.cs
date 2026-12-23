using Strata.Shell.Services;
using Strata.Shell.Services.Calendar;
using Xunit;

namespace Strata.Tests;

public class CalendarFeedsTests
{
    private static List<CalendarEntry> Read(string events, DateTime from, int days = 1) =>
        CalendarFeeds.Entries(CalendarFeeds.Parse("BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:x\r\n" + events.Replace("\n", "\r\n") + "\r\nEND:VCALENDAR")!, "Mío", from, from.AddDays(days));

    [Fact]
    public void Times_come_in_local_time_and_all_day_events_stay_on_their_day()
    {
        var day = new DateTime(2026, 12, 23);
        var entries = Read("""
            BEGIN:VEVENT
            UID:1
            DTSTART:20261223T180000Z
            DTEND:20261223T190000Z
            SUMMARY:Junta
            END:VEVENT
            BEGIN:VEVENT
            UID:2
            DTSTART;VALUE=DATE:20261223
            DTEND;VALUE=DATE:20261224
            SUMMARY:Cumpleaños
            END:VEVENT
            """, day.AddDays(-1), 3);
        var meeting = entries.Single(e => e.Title == "Junta");
        Assert.Equal(new DateTime(2026, 12, 23, 18, 0, 0, DateTimeKind.Utc).ToLocalTime(), meeting.Start);
        Assert.False(meeting.AllDay);
        var birthday = entries.Single(e => e.Title == "Cumpleaños");
        Assert.True(birthday.AllDay);
        Assert.True(birthday.IsOn(day));
        Assert.False(birthday.IsOn(day.AddDays(1)));
        Assert.False(birthday.IsOn(day.AddDays(-1)));
    }

    [Fact]
    public void Repeating_events_skip_their_exceptions_and_a_moved_one_shows_once()
    {
        // Lunes y miércoles; se salta el 9 y el 14 se pasó al 15.
        var entries = Read("""
            BEGIN:VEVENT
            UID:r
            DTSTART:20261207T100000
            DTEND:20261207T110000
            RRULE:FREQ=WEEKLY;BYDAY=MO,WE;UNTIL=20261217T000000
            EXDATE:20261209T100000
            SUMMARY:Clase
            END:VEVENT
            BEGIN:VEVENT
            UID:r
            RECURRENCE-ID:20261214T100000
            DTSTART:20261215T120000
            DTEND:20261215T130000
            SUMMARY:Clase movida
            END:VEVENT
            """, new DateTime(2026, 12, 1), 31);
        Assert.Equal([7, 15, 16], entries.OrderBy(e => e.Start).Select(e => e.Start.Day));
    }

    [Fact]
    public void Cancelled_events_and_files_that_are_not_calendars_are_ignored()
    {
        Assert.Empty(Read("BEGIN:VEVENT\nUID:1\nDTSTART:20261223T100000\nSTATUS:CANCELLED\nSUMMARY:x\nEND:VEVENT", new DateTime(2026, 12, 23)));
        Assert.Null(CalendarFeeds.Parse("<html>Inicia sesión</html>"));
    }

    [Theory]
    [InlineData(" webcal://x.com/a.ics ", "https://x.com/a.ics")]
    [InlineData("https://x.com/a.ics", "https://x.com/a.ics")]
    [InlineData("http://x.com/a.ics", null)] // el enlace es una llave: nunca sin cifrar
    [InlineData("file:///c:/a.ics", null)]
    [InlineData("hola", null)]
    public void Only_encrypted_links_are_accepted(string url, string? expected) => Assert.Equal(expected, CalendarFeeds.Normalize(url));

    [Fact]
    public void The_countdown_reads_rounded_up()
    {
        Assert.Equal("5:00", Countdown.Format(TimeSpan.FromSeconds(299.4)));
        Assert.Equal("1:00:00", Countdown.Format(TimeSpan.FromHours(1)));
        Assert.Equal("0:00", Countdown.Format(TimeSpan.Zero));
        Assert.Equal(TimeSpan.FromMinutes(1), Countdown.Next(TimeSpan.FromHours(2)));
    }
}
