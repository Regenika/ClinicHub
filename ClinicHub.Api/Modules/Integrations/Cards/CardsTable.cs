using System.Globalization;
using System.Text;
using ExcelDataReader;

namespace ClinicHub.Api.Modules.Integrations.Cards;

/// <summary>Решение таблицы «можно ли рассылку» (лист «Пояснения» в самой таблице).</summary>
public enum CardMailing
{
    /// <summary>«НЕТ — согласие не подписано», «НЕТ ДАННЫХ», «УТОЧНИТЬ», пусто — ничего не делаем.</summary>
    Unknown,
    /// <summary>«ДА».</summary>
    Yes,
    /// <summary>«НЕТ — отказ от рассылок»: в карте есть отказ или отзыв согласия.</summary>
    Refused,
}

/// <summary>Одна строка листа «Пациенты» — только поля, нужные рассылке.</summary>
public sealed record CardRow(
    string FullName, string Phone, DateTime? DateOfBirth, CardMailing Mailing, DateTime? ConsentDate,
    IReadOnlyList<string> Categories, DateTime? LastVisit, string? CardNumber);

/// <summary>
/// Чтение таблицы карточек. Берётся лист «Пациенты» (если его нет — первый), столбцы ищутся по заголовкам,
/// поэтому порядок и новые столбцы не мешают. Пометка неуверенного распознавания «(?)» отбрасывается.
/// </summary>
public static class CardsTable
{
    public const string SheetName = "Пациенты";

    private const string ColName = "ФИО", ColPhone = "Телефон", ColBirth = "Дата рождения", ColMailing = "МОЖНО ЛИ РАССЫЛКУ",
        ColConsentDate = "Дата согласия ПДн", ColCategories = "Категории услуг", ColLastVisit = "Последний визит", ColCard = "№ карты";

    static CardsTable() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <exception cref="InvalidDataException">Файл не похож на таблицу карточек (нет нужных столбцов).</exception>
    public static List<CardRow> Read(Stream xlsx)
    {
        using var reader = ExcelReaderFactory.CreateOpenXmlReader(xlsx);
        var sheets = new List<(string Name, List<string?[]> Rows)>();
        do
        {
            var rows = new List<string?[]>();
            while (reader.Read())
            {
                var cells = new string?[reader.FieldCount];
                for (var i = 0; i < cells.Length; i++)
                    cells[i] = Text(reader.GetValue(i));
                rows.Add(cells);
            }
            sheets.Add((reader.Name ?? "", rows));
        }
        while (reader.NextResult());

        var sheet = sheets.FirstOrDefault(s => string.Equals(s.Name.Trim(), SheetName, StringComparison.OrdinalIgnoreCase));
        if (sheet.Rows is null)
            sheet = sheets.FirstOrDefault();
        if (sheet.Rows is null || sheet.Rows.Count == 0)
            throw new InvalidDataException("В файле нет листов с данными.");

        var header = sheet.Rows[0];
        int Col(string name) => Array.FindIndex(header, h => string.Equals(h?.Trim(), name, StringComparison.OrdinalIgnoreCase));
        int name = Col(ColName), phone = Col(ColPhone), mailing = Col(ColMailing);
        if (name < 0 || phone < 0 || mailing < 0)
            throw new InvalidDataException(
                $"Это не таблица карточек: на листе «{sheet.Name}» нет столбцов «{ColName}», «{ColPhone}» и «{ColMailing}».");
        int birth = Col(ColBirth), consentDate = Col(ColConsentDate), categories = Col(ColCategories),
            lastVisit = Col(ColLastVisit), card = Col(ColCard);

        var result = new List<CardRow>();
        foreach (var row in sheet.Rows.Skip(1))
        {
            string? At(int i) => i >= 0 && i < row.Length ? row[i] : null;
            var fullName = Clean(At(name));
            var number = Clean(At(phone));
            if (fullName.Length == 0 && number.Length == 0)
                continue;

            result.Add(new CardRow(
                fullName, number, Date(At(birth)), Mailing(At(mailing)), Date(At(consentDate)),
                Categories(At(categories)), Date(At(lastVisit)), Clean(At(card)) is { Length: > 0 } c ? c : null));
        }
        return result;
    }

    public static CardMailing Mailing(string? value)
    {
        var v = (value ?? "").Trim().ToUpperInvariant();
        if (v == "ДА" || v.StartsWith("ДА ") || v.StartsWith("ДА,") || v.StartsWith("ДА—") || v.StartsWith("ДА -"))
            return CardMailing.Yes;
        return v.StartsWith("НЕТ") && v.Contains("ОТКАЗ") ? CardMailing.Refused : CardMailing.Unknown;
    }

    /// <summary>«лазерная эпиляция; чистка/уход» → отдельные категории (в нижнем регистре, без повторов).</summary>
    public static IReadOnlyList<string> Categories(string? value) =>
        (value ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(c => Clean(c).ToLowerInvariant())
            .Where(c => c.Length is > 0 and <= 100)
            .Distinct()
            .ToList();

    /// <summary>«16.12.2026», «16.12.2026 (?)» → дата; всё остальное (только год, несколько дат) — null.</summary>
    public static DateTime? Date(string? value)
    {
        var v = Clean(value);
        return DateTime.TryParseExact(v, "dd.MM.yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
               && d.Year >= 1900 ? d : null;
    }

    /// <summary>Убирает пометку «(?)» и лишние пробелы.</summary>
    public static string Clean(string? value) =>
        string.Join(' ', (value ?? "").Replace("(?)", " ").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string? Text(object? value) => value switch
    {
        null => null,
        DateTime d => d.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture),
        double n => n.ToString(CultureInfo.InvariantCulture),
        _ => value.ToString(),
    };
}
