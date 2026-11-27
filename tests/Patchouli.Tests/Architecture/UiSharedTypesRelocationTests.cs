using System.Reflection;
using System.Runtime.CompilerServices;
using FluentAssertions;
using Patchouli.UI;
using Patchouli.UI.Diagnostics;
using Patchouli.UI.Themes;

namespace Patchouli.Tests.Architecture;

public sealed class UiSharedTypesRelocationTests
{
    [Fact]
    public void Shared_ui_types_depend_only_on_Core_and_BCL_without_a_UI_or_Host_cycle()
    {
        Assembly assembly = typeof(ImportAppSettings).Assembly;
        assembly.GetName().Name.Should().Be("Patchouli.UI.Shared");
        assembly.GetReferencedAssemblies()
            .Where(reference => reference.Name!.StartsWith("Patchouli.", StringComparison.Ordinal))
            .Select(reference => reference.Name).Should().Equal("Patchouli.Core");
        assembly.GetExportedTypes().Should().OnlyContain(type =>
            type.Namespace != null && (type.Namespace == "Patchouli.UI" ||
                                       type.Namespace.StartsWith("Patchouli.UI.", StringComparison.Ordinal)));
        assembly.GetCustomAttributes(typeof(InternalsVisibleToAttribute), false).Cast<InternalsVisibleToAttribute>()
            .Select(attribute => attribute.AssemblyName).Should().BeEmpty();
    }

    [Fact]
    public void Eligible_targets_have_one_shared_definition_while_blocked_settings_stay_in_Host()
    {
        Type[] moved =
        [
            typeof(AppStorageLocations), typeof(IAppPaths), typeof(PlatformAppPaths),
            typeof(IUnexpectedExceptionSink), typeof(UnexpectedExceptions), typeof(SimpleFileLogger),
            typeof(ImportAppSettings),
            typeof(OcrScope), typeof(UiColorPalette), typeof(UiColorPalettes), typeof(UiPreferences),
            typeof(CredentialsAppSettings),
            typeof(MetadataSourcePreference), typeof(MetadataLookupAppSettings), typeof(FileScanningAppSettings),
            typeof(CitationInteropAppSettings), typeof(SettingsSaveResult), typeof(SettingsLoadFailure)
        ];
        moved.Should().OnlyContain(type => type.Assembly.GetName().Name == "Patchouli.UI.Shared");
        Type[] blocked =
        [
            typeof(AppRuntimeOptions), typeof(PatchouliAppSettings), typeof(MinerUAppSettings),
            typeof(DeviceRootBindingAppSettings),
            typeof(SyncAppSettings), typeof(LibrarySettingCoordinator), typeof(OcrEnginesAppSettings),
            typeof(RenderCacheAppSettings), typeof(OcrStorageLocations)
        ];
        blocked.Should().OnlyContain(type => type.Assembly.GetName().Name == "Patchouli.Host");
    }
}
