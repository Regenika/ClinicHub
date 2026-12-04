using System.Globalization;
using ClinicHub.Core.Media;

namespace ClinicHub.Api.Tests;

/// <summary>Геометрия графика «подписчики по дням» (страница «Статистика» медиа-центра).</summary>
public class TrendChartTests
{
    private static readonly DateOnly From = new(2026, 11, 5);
    private static readonly DateOnly To = new(2026, 12, 4);

    [Theory]
    [InlineData(898, 912, 895, 915, 5)]
    [InlineData(100, 1000, 0, 1000, 500)]
    [InlineData(150, 150, 149, 151, 1)] // значение не менялось — линия посередине
    [InlineData(0, 0, 0, 1, 1)]         // меньше нуля ось не уходит
    [InlineData(11840, 12690, 11500, 13000, 500)]
    public void AxisUsesRoundSteps(int min, int max, int lo, int hi, int step) =>
        Assert.Equal((lo, hi, step), TrendChart.Scale(min, max));

    [Fact]
    public void PointsAreLaidOutInsidePlotAndOutsidePeriodAreDropped()
    {
        var points = new[]
        {
            new TrendPoint(To.AddDays(-60), 1), // вне периода
            new TrendPoint(From, 895),
            new TrendPoint(From.AddDays(10), 904),
            new TrendPoint(To, 922),
        };
        var chart = TrendChart.Build(points, From, To)!;

        Assert.Equal(3, chart.Marks.Count);
        Assert.Equal(chart.PlotLeft, chart.Marks[0].X, 3);
        Assert.Equal(chart.PlotRight, chart.Marks[^1].X, 3);
        Assert.All(chart.Marks, m => Assert.InRange(m.Y, chart.PlotTop, chart.PlotBottom));
        Assert.True(chart.Marks[0].Y > chart.Marks[^1].Y); // больше подписчиков — выше
        Assert.Equal(new[] { 890, 900, 910, 920, 930 }, chart.Ticks.Select(t => t.Value).ToArray());
    }

    [Fact]
    public void HoverZonesCoverPlotWithoutGaps()
    {
        var points = Enumerable.Range(0, 30).Select(i => new TrendPoint(From.AddDays(i), 900 + i)).ToList();
        var chart = TrendChart.Build(points, From, To)!;

        Assert.Equal(chart.PlotLeft, chart.Marks[0].HitX, 3);
        for (var i = 0; i < chart.Marks.Count - 1; i++)
            Assert.Equal(chart.Marks[i].HitX + chart.Marks[i].HitWidth, chart.Marks[i + 1].HitX, 3);
        var last = chart.Marks[^1];
        Assert.Equal(chart.Width, last.HitX + last.HitWidth, 3);
        Assert.All(chart.Marks, m => Assert.InRange(m.X, m.HitX, m.HitX + m.HitWidth));
    }

    [Fact]
    public void CoordinatesUseDotWhateverTheServerCulture()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("ru-RU"); // в русской культуре дробная часть через запятую — SVG этого не понимает
            var chart = TrendChart.Build([new TrendPoint(From, 10), new TrendPoint(From.AddDays(7), 11), new TrendPoint(To, 13)], From, To)!;

            Assert.All(chart.Polyline.Split(' '), pair => Assert.Equal(2, pair.Split(',').Length));
            Assert.Equal("12.5", TrendChart.N(12.5));
            Assert.Equal("7", TrendChart.N(7.04));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public void OnePointOrEmptyPeriodGivesNoChart()
    {
        Assert.Null(TrendChart.Build([new TrendPoint(To, 900)], From, To));
        Assert.Null(TrendChart.Build([], From, To));
        Assert.Null(TrendChart.Build([new TrendPoint(To, 1), new TrendPoint(To, 2)], To, To));
    }

    [Fact]
    public void SameDayTwiceKeepsLastValue()
    {
        var chart = TrendChart.Build([new TrendPoint(From, 5), new TrendPoint(To, 7), new TrendPoint(To, 9)], From, To)!;
        Assert.Equal(2, chart.Marks.Count);
        Assert.Equal(9, chart.Marks[^1].Value);
    }

    [Fact]
    public void NumbersAreGroupedAndBigAxesAreCompact()
    {
        Assert.Equal("1 250", TrendChart.Number(1250));
        Assert.Equal("905", TrendChart.Number(905));
        Assert.Equal("12,5 тыс.", TrendChart.Number(12500, compact: true));
        Assert.Equal("0", TrendChart.Number(0, compact: true));

        var chart = TrendChart.Build([new TrendPoint(From, 11840), new TrendPoint(To, 12690)], From, To)!;
        Assert.Equal(new[] { "11,5 тыс.", "12 тыс.", "12,5 тыс.", "13 тыс." }, chart.Ticks.Select(t => t.Label).ToArray());
    }
}
