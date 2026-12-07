using Patchouli.Core.Ids;
using Patchouli.Core.Results;

namespace Patchouli.UI.Device;

/// <summary>Address grammar only, not UI navigation policy. Values mirror the authoritative resource parser.</summary>
public enum DeviceVirtualAddressKind
{
    Root,
    ItemsScope,
    TextsScope,
    StylesScope,
    TranslationsScope,
    Item,
    Document,
    Page,
    DocumentMap,
    TranslationDocument,
    TranslationPage,
    ImagesScope,
    ImagesDocument,
    PageImage,
    Style,
    Evidence,
    Library,
    RunsScope,
    RunsOcrScope,
    RunOcrStatus,
    RunsTranslationScope,
    RunTranslationStatus,
    RunsMetadataScope,
    RunMetadataStatus,
    RunEndpoint,
    PluginsScope,
    Plugin,
    PluginResource
}

public sealed record DeviceVirtualAddress(
    DeviceVirtualAddressKind Kind,
    ItemId? ItemId,
    DocumentInstanceId? DocumentId,
    int? PageIndex,
    DocumentTreeRevisionId? TreeRevisionId,
    DocumentBoxId? BoxId,
    string? PluginId,
    string? PluginPath);

/// <summary>Synchronous pre-session device grammar service. No Library acquisition, file access or navigation.</summary>
public interface IDeviceVirtualAddressParser
{
    Result<DeviceVirtualAddress> Parse(string uri);
}
