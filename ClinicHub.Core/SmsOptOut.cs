namespace ClinicHub.Core;

/// <summary>
/// Отказ от рассылки ответным SMS (PLAN 1.4): сообщение целиком состоит из кодового слова — «НЕТ», «СТОП»…
/// Проверка одна и для телефона, и для сервера. Телефон пересылает на сервер только такие сообщения:
/// остальная переписка (личные SMS, коды банков) с телефона не уходит.
/// </summary>
public static class SmsOptOut
{
    /// <summary>Кодовые слова в нормализованном виде (заглавные, Ё→Е).</summary>
    public static readonly IReadOnlySet<string> Words = new HashSet<string>(StringComparer.Ordinal)
    {
        "НЕТ", "СТОП", "ОТКАЗ", "ОТПИСКА", "ОТПИСАТЬСЯ", "STOP", "NO",
    };

    /// <summary>Слово, которое подсказываем получателю в тексте рассылки.</summary>
    public const string Hint = "НЕТ";

    /// <summary>true — текст состоит только из кодового слова (регистр, пробелы, точки и кавычки не важны).</summary>
    public static bool IsOptOut(string? text) => Normalize(text) is { } word && Words.Contains(word);

    /// <summary>Буквы и цифры заглавными; null — пусто или слишком длинно для кодового слова.</summary>
    public static string? Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 40)
            return null;

        Span<char> buffer = stackalloc char[text.Length];
        var n = 0;
        foreach (var c in text)
        {
            if (!char.IsLetterOrDigit(c))
                continue;
            var upper = char.ToUpperInvariant(c);
            buffer[n++] = upper == 'Ё' ? 'Е' : upper;
        }
        return n == 0 ? null : new string(buffer[..n]);
    }
}
