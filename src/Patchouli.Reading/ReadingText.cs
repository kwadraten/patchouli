using System.Resources;

namespace Patchouli.Reading;

internal static class ReadingText
{
    private static readonly ResourceManager Resources = new(typeof(ReadingText));

    public static string Get(string key)
    {
        return Resources.GetString(key) ?? key;
    }
}
