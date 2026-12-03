using System.Globalization;
using System.Text.RegularExpressions;

namespace ClinicHub.Core;

/// <summary>Остаток пакета SMS по тарифу, как его сообщил оператор.</summary>
public readonly record struct SmsPackage(int SmsLeft, DateOnly? ValidUntil);

/// <summary>
/// Разбор ответа оператора на запрос остатков (у Билайна — USSD *102#: в ответ приходит SMS вида
/// «Ваш тариф "…". До 16.12.2026 у вас есть: 3900 минут 105.0 Гб трафика 900 SMS.»).
/// Разбор один — и для телефона (решает, что это сообщение об остатках), и для тестов сервера.
/// С телефона на сервер уходит только число SMS и дата, сам текст не передаётся.
/// </summary>
public static partial class OperatorBalance
{
    /// <summary>Запрос остатков по умолчанию (Билайн). У других операторов код другой — тогда остаток вводят вручную.</summary>
    public const string DefaultUssd = "*102#";

    /// <summary>Как подписываем запись в журнале остатка SIM — по этому началу панель узнаёт «данные оператора».</summary>
    public const string LogReasonPrefix = "Остаток от оператора";

    [GeneratedRegex(@"(?<![\d.,])(\d{1,6})\s*(?:SMS|СМС)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SmsCount();

    [GeneratedRegex(@"\bдо\s+(\d{2}\.\d{2}\.\d{4})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Until();

    /// <summary>
    /// true — это сообщение об остатках пакета: в нём есть «N SMS» и слова про тариф или остаток.
    /// Обычные сообщения («отправьте SMS на номер 1234», коды, реклама) не подходят.
    /// </summary>
    public static bool TryParse(string? text, out SmsPackage package)
    {
        package = default;
        if (string.IsNullOrWhiteSpace(text) || text.Length > 1000)
            return false;

        var lower = text.ToLowerInvariant();
        var aboutPackage = lower.Contains("тариф") || lower.Contains("у вас есть") || lower.Contains("остал")
                           || lower.Contains("остаток") || lower.Contains("в пакете");
        if (!aboutPackage)
            return false;

        var m = SmsCount().Match(text);
        if (!m.Success || !int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var sms))
            return false;

        DateOnly? until = null;
        var d = Until().Match(text);
        if (d.Success && DateOnly.TryParseExact(d.Groups[1].Value, "dd.MM.yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            until = parsed;

        package = new SmsPackage(sms, until);
        return true;
    }

    /// <summary>
    /// true — отправитель похож на оператора (буквенное имя «beeline» или короткий номер), а не на обычный мобильный.
    /// Так ответ пациента «у вас есть 5 SMS от меня» не будет принят за остаток тарифа.
    /// </summary>
    public static bool IsOperatorSender(string? from)
    {
        if (string.IsNullOrWhiteSpace(from))
            return false;
        var digits = from.Count(char.IsAsciiDigit);
        return from.Any(char.IsLetter) || digits <= 6;
    }
}
