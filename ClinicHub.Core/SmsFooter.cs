using System.Text.RegularExpressions;

namespace ClinicHub.Core;

/// <summary>
/// Подпись в конце рекламных SMS: кто пишет и как отказаться от рассылки. Без неё пациенту нечем отказаться
/// (закон «О рекламе», ст. 18), поэтому убрать подпись нельзя — можно только заменить её текст.
/// Текст клиника задаёт в панели: «SMS» → «Шаблоны» → «Подпись в рекламных SMS». В нём обязано быть слово
/// для отказа ответным SMS, которое понимает <see cref="SmsOptOut"/>.
/// </summary>
public static partial class SmsFooter
{
    /// <summary>Ключ настройки на сервере (AppSettings). Пусто — подпись по умолчанию.</summary>
    public const string SettingKey = "Sms.MarketingFooter";

    public const string Default = "Отказ от рассылки: ответьте «Стоп».";

    /// <summary>250 знаков кириллицей — это уже 4 SMS; длиннее подпись съедает пакет SMS быстрее самой рекламы.</summary>
    public const int MaxLength = 250;

    /// <summary>Подпись, которая реально уйдёт: своя или, если своя не задана, по умолчанию.</summary>
    public static string Effective(string? custom) => Clean(custom) is { Length: > 0 } c ? c : Default;

    /// <summary>Пробелы по краям строк и пустые строки убираются, переводы строк приводятся к «\n».</summary>
    public static string Clean(string? footer)
    {
        if (string.IsNullOrWhiteSpace(footer))
            return "";
        var lines = footer.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0);
        return string.Join("\n", lines);
    }

    /// <summary>Что мешает сохранить подпись. null — можно (пустая подпись означает «по умолчанию»).</summary>
    public static string? Validate(string? footer)
    {
        var f = Clean(footer);
        if (f.Length == 0)
            return null;
        if (f.Length > MaxLength)
            return $"Подпись длиннее {MaxLength} знаков (сейчас {f.Length}). Каждые 67 знаков — это ещё одна SMS на каждого получателя.";
        if (OptOutWord(f) is null)
            return "В подписи должно быть слово, которым пациент откажется от рассылки ответным SMS, — в кавычках или заглавными буквами. "
                   + "Например: «Отказ от рассылки: ответьте «Стоп»». Система понимает ответы «Стоп», «Нет», «Отказ», «Отписка», «Stop».";
        return null;
    }

    /// <summary>
    /// Слово для отказа, названное в тексте: в кавычках («Стоп») или заглавными (СТОП). null — такого нет.
    /// Просто слово в предложении не считается: «стоп-цена» или «нет очередей» — это не подсказка, как отказаться.
    /// </summary>
    public static string? OptOutWord(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        foreach (Match m in Quoted().Matches(text))
        {
            if (SmsOptOut.IsOptOut(m.Groups[1].Value))
                return m.Groups[1].Value;
        }

        foreach (Match m in Word().Matches(text))
        {
            var word = m.Value;
            if (word.Length >= 2 && word.Any(char.IsLetter) && word == word.ToUpperInvariant() && SmsOptOut.IsOptOut(word))
                return word;
        }

        return null;
    }

    /// <summary>
    /// Текст сообщения, как он уйдёт пациенту. К рекламе с новой строки добавляется подпись — кроме случая,
    /// когда в самом тексте уже сказано, каким словом отказаться (в том числе когда подпись вписана вручную).
    /// </summary>
    public static string Apply(string? text, string? footer, bool marketing)
    {
        var body = (text ?? "").Trim();
        if (!marketing || body.Length == 0 || OptOutWord(body) is not null)
            return body;
        return body + "\n" + Effective(footer);
    }

    [GeneratedRegex(@"[«""“„'‘]\s*([\p{L}\p{Nd}]+)\s*[»""”“'’]")]
    private static partial Regex Quoted();

    [GeneratedRegex(@"[\p{L}\p{Nd}]+")]
    private static partial Regex Word();
}
