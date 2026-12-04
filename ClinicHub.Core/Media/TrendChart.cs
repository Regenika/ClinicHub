using System.Globalization;

namespace ClinicHub.Core.Media;

/// <summary>Точка графика: день и значение на конец дня.</summary>
public readonly record struct TrendPoint(DateOnly Day, int Value);

/// <summary>Деление оси значений: круглое число и его подпись.</summary>
public sealed record TrendTick(int Value, double Y, string Label);

/// <summary>
/// Точка на графике и её «зона наведения» — полоса от середины до соседней точки слева до середины справа,
/// чтобы указатель попадал в день, а не в линию толщиной 2 px.
/// </summary>
public sealed record TrendMark(DateOnly Day, int Value, double X, double Y, double HitX, double HitWidth);

public sealed record TrendChartModel(
    int Width,
    int Height,
    double PlotLeft,
    double PlotTop,
    double PlotRight,
    double PlotBottom,
    IReadOnlyList<TrendTick> Ticks,
    IReadOnlyList<TrendMark> Marks,
    string Polyline);

/// <summary>
/// Геометрия линейного графика «значение по дням» для SVG (страница «Статистика» медиа-центра, ADR-0019).
/// Здесь только расчёт — разметку и цвета задаёт панель. Ось значений начинается не с нуля: число подписчиков меняется
/// на единицы при сотнях в базе, и от нуля линия была бы плоской; поэтому график — линия без заливки, а деления подписаны.
/// </summary>
public static class TrendChart
{
    // Размер в единицах SVG близок к настоящей ширине плитки на экране (300–390 px), поэтому 12 px подписи остаются ~12 px.
    public const int DefaultWidth = 340;
    public const int DefaultHeight = 170;

    /// <summary>Сверху — полоса под подпись точки при наведении, чтобы она не ложилась на линию.</summary>
    private const double PadTop = 26;
    private const double PadRight = 12;
    private const double PadBottom = 28;

    /// <summary>
    /// Точки вне периода отбрасываются; по одной точке линию не рисуем — вернётся null.
    /// Ось времени — весь период from…to, чтобы графики разных каналов стояли на одной шкале дней.
    /// </summary>
    public static TrendChartModel? Build(IReadOnlyList<TrendPoint> points, DateOnly from, DateOnly to,
        int width = DefaultWidth, int height = DefaultHeight)
    {
        if (to <= from)
            return null;
        var data = points
            .Where(p => p.Day >= from && p.Day <= to)
            .GroupBy(p => p.Day)
            .Select(g => g.Last())
            .OrderBy(p => p.Day)
            .ToList();
        if (data.Count < 2)
            return null;

        var (lo, hi, step) = Scale(data.Min(p => p.Value), data.Max(p => p.Value));
        var labels = new List<(int Value, string Label)>();
        for (var v = lo; v <= hi; v += step)
            labels.Add((v, Number(v, compact: hi >= 10_000)));

        // Поле слева — под самую длинную подпись деления (≈7 px на знак при 12 px шрифте).
        var left = Math.Max(30, 10 + 7 * labels.Max(l => l.Label.Length));
        var right = width - PadRight;
        var top = PadTop;
        var bottom = height - PadBottom;
        var days = to.DayNumber - from.DayNumber;

        double X(DateOnly day) => left + (day.DayNumber - from.DayNumber) / (double)days * (right - left);
        double Y(int value) => bottom - (value - lo) / (double)(hi - lo) * (bottom - top);

        var ticks = labels.Select(l => new TrendTick(l.Value, Y(l.Value), l.Label)).ToList();

        var marks = new List<TrendMark>(data.Count);
        for (var i = 0; i < data.Count; i++)
        {
            var x = X(data[i].Day);
            var hitFrom = i == 0 ? left : (X(data[i - 1].Day) + x) / 2;
            // Последняя зона идёт до края рисунка: под ней конечная точка, которая выступает за поле на свой радиус.
            var hitTo = i == data.Count - 1 ? width : (x + X(data[i + 1].Day)) / 2;
            marks.Add(new TrendMark(data[i].Day, data[i].Value, x, Y(data[i].Value), hitFrom, hitTo - hitFrom));
        }

        var polyline = string.Join(" ", marks.Select(m => N(m.X) + "," + N(m.Y)));
        return new TrendChartModel(width, height, left, top, right, bottom, ticks, marks, polyline);
    }

    /// <summary>Координата для SVG: всегда с точкой, какой бы ни была культура сервера (в русской — запятая, и SVG ломается).</summary>
    public static string N(double value) => value.ToString("0.#", CultureInfo.InvariantCulture);

    /// <summary>
    /// Число для подписи: до 10 000 — целиком с пробелом между разрядами («1 250»), если ось доходит до 10 000 — в тысячах («12,5 тыс.»).
    /// </summary>
    public static string Number(int value, bool compact = false)
    {
        if (compact && value != 0)
            return (value / 1000.0).ToString("0.#", CultureInfo.InvariantCulture).Replace('.', ',') + " тыс.";
        return value.ToString("#,0", CultureInfo.InvariantCulture).Replace(',', ' ');
    }

    /// <summary>Круглые границы и шаг оси: 1, 2 или 5 × 10ⁿ, три-пять делений.</summary>
    public static (int Lo, int Hi, int Step) Scale(int min, int max)
    {
        if (min == max)
        {
            // Значение не менялось: линия посередине, а не на рамке.
            min -= 1;
            max += 1;
        }
        var step = NiceStep((max - min) / 3.0);
        var lo = (int)Math.Floor(min / (double)step) * step;
        var hi = (int)Math.Ceiling(max / (double)step) * step;
        if (lo < 0 && max >= 0)
            lo = 0; // подписчиков меньше нуля не бывает
        if (hi <= lo)
            hi = lo + step;
        return (lo, hi, step);
    }

    private static int NiceStep(double raw)
    {
        if (raw <= 1)
            return 1;
        var power = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        var fraction = raw / power;
        var nice = fraction <= 1 ? 1 : fraction <= 2 ? 2 : fraction <= 5 ? 5 : 10;
        return (int)(nice * power);
    }
}
