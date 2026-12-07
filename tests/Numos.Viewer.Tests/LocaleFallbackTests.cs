using System.Globalization;
using Linguini.Bundle;
using Linguini.Bundle.Builder;
using Linguini.Shared.Types.Bundle;

namespace Numos.Viewer.Tests;

[TestFixture]
public sealed class LocaleFallbackTests
{
    private const string English = """
                                   both = Both
                                       .tooltip = Both tooltip
                                   only-en = English only
                                   no-value = No value
                                       .hint = Hint
                                   """;

    private const string Russian = """
                                   both = Оба
                                   no-value =
                                       .hint = Подсказка
                                   """;

    private static FluentBundle Build(string culture, string source)
    {
        (var bundle, var errors) = LinguiniBuilder.Builder()
            .CultureInfo(CultureInfo.GetCultureInfo(culture))
            .AddResource(source, culture + ".ftl")
            .Build();

        Assert.That(errors, Is.Null.Or.Empty);
        return bundle;
    }

    private static string? Format(FluentBundle bundle, FluentBundle? fallback, string key)
    {
        return Locale.Format(bundle, fallback, key, new Dictionary<string, IFluentType>());
    }

    [TestCase("only-en", "English only")]
    [TestCase("both.tooltip", "Both tooltip")]
    [TestCase("no-value", "No value")]
    [TestCase("both", "Оба")]
    [TestCase("no-value.hint", "Подсказка")]
    public void MissingRussianText_ShowsTheEnglishText(string key, string expected)
    {
        var english = Build("en", English);
        var russian = Build("ru", Russian);

        Assert.That(Format(russian, english, key), Is.EqualTo(expected));
    }

    [Test]
    public void KeyMissingFromEnglish_FormatsToNull()
    {
        var english = Build("en", English);
        var russian = Build("ru", Russian);

        Assert.That(Format(russian, english, "nowhere"), Is.Null);
        Assert.That(Format(english, null, "nowhere"), Is.Null);
    }
}
