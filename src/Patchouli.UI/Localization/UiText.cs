using System.Globalization;
using Avalonia.Markup.Xaml;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Patchouli.UI.Localization;

internal static class UiText
{
    private static readonly IStringLocalizer Strings = new ResourceManagerStringLocalizerFactory(
        Options.Create(new LocalizationOptions()), NullLoggerFactory.Instance).Create(typeof(UiText));

    public static string ResolveLanguage(string preference, CultureInfo systemCulture)
    {
        string language = UiPreferences.NormalizeLanguage(preference);
        if (language != UiPreferences.SystemLanguage)
        {
            return language;
        }

        return systemCulture.TwoLetterISOLanguageName == UiPreferences.English
            ? UiPreferences.English
            : UiPreferences.Chinese;
    }

    public static void ApplyLanguage(string preference)
    {
        CultureInfo culture = CultureInfo.GetCultureInfo(ResolveLanguage(preference, CultureInfo.CurrentUICulture));
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentUICulture = culture;
    }

    public static string Get(string key)
    {
        return Strings[key].Value;
    }

    public static string Format(string key, params object?[] arguments)
    {
        return string.Format(CultureInfo.CurrentCulture, Get(key), arguments);
    }
}

public sealed class TextExtension(string key) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        return UiText.Get(key);
    }
}
