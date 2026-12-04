using ClinicHub.Core;

namespace ClinicHub.Api.Tests;

/// <summary>Подпись в рекламных SMS: добавляется сама, настраивается клиникой, но без слова для отказа не сохраняется.</summary>
public class SmsFooterTests
{
    private const string Clinic = "Клиника Регеника, +7 (911) 210-00-50. Отказ от рассылки: ответьте «Стоп» или позвоните нам.";

    [Fact]
    public void MarketingTextGetsFooterOnNewLine()
    {
        Assert.Equal("Скидка 20% до пятницы.\n" + Clinic, SmsFooter.Apply("  Скидка 20% до пятницы. ", Clinic, marketing: true));
        Assert.Equal("Скидка 20% до пятницы.\n" + SmsFooter.Default, SmsFooter.Apply("Скидка 20% до пятницы.", null, marketing: true));
        Assert.Equal("Скидка 20% до пятницы.\n" + SmsFooter.Default, SmsFooter.Apply("Скидка 20% до пятницы.", "   ", marketing: true));
    }

    [Fact]
    public void ServiceTextAndEmptyTextStayAsIs()
    {
        Assert.Equal("Ваша запись перенесена на 12:00.", SmsFooter.Apply("Ваша запись перенесена на 12:00.", Clinic, marketing: false));
        Assert.Equal("", SmsFooter.Apply("   ", Clinic, marketing: true));
        Assert.Equal("", SmsFooter.Apply(null, Clinic, marketing: true));
    }

    [Theory]
    [InlineData("Скидка 20%. Не хотите получать — ответьте «Стоп».")]
    [InlineData("Скидка 20%. Отказ: СТОП")]
    [InlineData("Скидка 20%.\nКлиника Регеника, +7 (911) 210-00-50. Отказ от рассылки: ответьте «Стоп» или позвоните нам.")]
    public void FooterIsNotDoubledWhenTextAlreadyTellsHowToRefuse(string text) =>
        Assert.Equal(text, SmsFooter.Apply(text, Clinic, marketing: true));

    [Theory]
    [InlineData("Стоп-цена на чистку лица: 2 500 ₽ до пятницы.")]
    [InlineData("Работаем нон-стоп все праздники, очередей нет.")]
    [InlineData("У нас нет очередей и нет предоплаты.")]
    public void OrdinaryWordsAreNotTakenForRefusalHint(string text)
    {
        Assert.Null(SmsFooter.OptOutWord(text));
        Assert.EndsWith(SmsFooter.Default, SmsFooter.Apply(text, null, marketing: true));
    }

    [Theory]
    [InlineData("Отказ от рассылки: ответьте «Стоп».", "Стоп")]
    [InlineData("Не хотите получать — пришлите \"нет\"", "нет")]
    [InlineData("Отказ: СТОП", "СТОП")]
    [InlineData("To unsubscribe reply STOP", "STOP")]
    public void RefusalWordIsFoundInQuotesOrCapitals(string footer, string word)
    {
        Assert.Equal(word, SmsFooter.OptOutWord(footer));
        Assert.True(SmsOptOut.IsOptOut(word)); // это слово телефон и сервер действительно примут как отказ
    }

    [Fact]
    public void FooterWithoutRefusalWordIsRejected()
    {
        Assert.NotNull(SmsFooter.Validate("Клиника Регеника, +7 (911) 210-00-50."));
        Assert.NotNull(SmsFooter.Validate("Отказаться от рассылки можно по телефону клиники."));
        Assert.NotNull(SmsFooter.Validate("Напишите «Хватит», если не хотите получать рассылку.")); // такого слова система не знает
    }

    [Fact]
    public void ClinicFootersAreAccepted()
    {
        Assert.Null(SmsFooter.Validate(Clinic));
        Assert.Null(SmsFooter.Validate(
            "Клиника Регеника Звоните: +7(911) 210-00-50\nОтказаться от рассылки: напишите ответным сообщением «Стоп», "
            + "или сообщите нашему администратору, позвонив по номеру, указанному выше"));
        Assert.Null(SmsFooter.Validate(SmsFooter.Default));
        Assert.Null(SmsFooter.Validate(null)); // пусто — значит стандартная
    }

    [Fact]
    public void TooLongFooterIsRejected() =>
        Assert.Contains("длиннее", SmsFooter.Validate(new string('а', SmsFooter.MaxLength) + " «Стоп»"));

    [Fact]
    public void FooterIsCleanedBeforeUse()
    {
        Assert.Equal("Клиника Регеника\nОтказ: ответьте «Стоп»", SmsFooter.Clean("  Клиника Регеника \r\n\r\n  Отказ: ответьте «Стоп»  \n"));
        Assert.Equal(SmsFooter.Default, SmsFooter.Effective(" \n "));
        Assert.Equal("Отказ: ответьте «Стоп»", SmsFooter.Effective(" Отказ: ответьте «Стоп» "));
    }
}
