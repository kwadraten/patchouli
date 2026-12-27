using Avalonia.Input;

namespace Patchouli.Reading;

public static class DocumentInput
{
    public static bool HasCommandModifier(this KeyModifiers modifiers)
    {
        return modifiers.HasFlag(KeyModifiers.Control) ||
               (OperatingSystem.IsMacOS() && modifiers.HasFlag(KeyModifiers.Meta));
    }
}
