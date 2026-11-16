using Homebase.Core;
using Xunit;

namespace Homebase.Core.Tests;

public class TimeTextTests
{
    private static DateTime T(int h, int m = 0, int day = 16) => new(2026, 11, day, h, m, 0);

    [Theory]
    [InlineData(0, 0, "12am")]
    [InlineData(8, 30, "8:30am")]
    [InlineData(12, 0, "12pm")]
    [InlineData(15, 5, "3:05pm")]
    public void Clock(int h, int m, string expected) => Assert.Equal(expected, TimeText.Clock(T(h, m)));

    [Fact]
    public void Range_same_half_of_day_shows_the_period_once()
    {
        Assert.Equal("3:15–5pm", TimeText.Range(T(15, 15), T(17)));
        Assert.Equal("8:15–8:30am", TimeText.Range(T(8, 15), T(8, 30)));
    }

    [Fact]
    public void Range_across_noon_shows_both_periods() => Assert.Equal("11am–1pm", TimeText.Range(T(11), T(13)));

    [Fact]
    public void Range_to_midnight_stays_on_one_day() => Assert.Equal("6:15pm–12am", TimeText.Range(T(18, 15), T(0, 0, 17)));

    [Fact]
    public void Range_across_days_names_the_end_day() => Assert.Equal("10pm – Tue 17 Nov 2am", TimeText.Range(T(22), T(2, 0, 17)));

    [Fact]
    public void DayRange() => Assert.Equal("Mon 16 Nov 3:15–5pm", TimeText.DayRange(T(15, 15), T(17)));
}
