using System.Runtime.InteropServices;

namespace Patchouli.Infrastructure.Import;

internal sealed partial class MacPathComparer : StringComparer
{
    private const int PcCaseSensitive = 11;

    public override int Compare(string? x, string? y)
    {
        if (x is null || y is null || x == y)
        {
            return Ordinal.Compare(x, y);
        }

        string left = x.Normalize();
        string right = y.Normalize();
        int folded = OrdinalIgnoreCase.Compare(left, right);
        if (folded != 0 || left == right)
        {
            return folded;
        }

        return IsCaseSensitive(x) || IsCaseSensitive(y) ? Ordinal.Compare(left, right) : 0;
    }

    public override bool Equals(string? x, string? y)
    {
        return Compare(x, y) == 0;
    }

    public override int GetHashCode(string obj)
    {
        return OrdinalIgnoreCase.GetHashCode(obj.Normalize());
    }

    private static bool IsCaseSensitive(string path)
    {
        for (string? directory = Path.GetDirectoryName(path);
             directory is not null;
             directory = Path.GetDirectoryName(directory))
        {
            long result = PathConf(directory, PcCaseSensitive);
            if (result >= 0)
            {
                return result != 0;
            }
        }

        return true;
    }

    [LibraryImport("libSystem.B.dylib", EntryPoint = "pathconf", StringMarshalling = StringMarshalling.Utf8)]
    private static partial long PathConf(string path, int name);
}
