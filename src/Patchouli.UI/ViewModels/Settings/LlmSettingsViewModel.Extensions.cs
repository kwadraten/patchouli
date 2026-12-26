using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Core.Translation;
using Patchouli.Extensions.Contracts;
using Patchouli.UI.Device;

namespace Patchouli.UI.ViewModels.Settings;

public sealed partial class LlmSettingsViewModel
{
    public ObservableCollection<ExtensionListItem> TranslationEngineOptions { get; } =
    [
        new("translation.llm", "LLM", ""),
        new("translation.google-free", UiText.Get("GoogleKeyless"), ""),
        new("translation.deepl-free", UiText.Get("DeepLKeyless"), ""),
        new("translation.microsoft-free", UiText.Get("MicrosoftEdgeUnofficial"), ""),
        new("translation.tencent-free", UiText.Get("TencentTranslateUnofficial"), ""),
        new("translation.deeplx", "DeepLX", "")
    ];

    [ObservableProperty] public partial string TranslationEngineId { get; set; } = TranslationSettings.DefaultEngineId;

    public ExtensionListItem? SelectedTranslationEngine
    {
        get => TranslationEngineOptions.FirstOrDefault(item => item.Id == TranslationEngineId);
        set
        {
            if (value is not null)
            {
                TranslationEngineId = value.Id;
            }
        }
    }

    public AsyncCommand ConfigureTranslationEngineCommand { get; }
    public AsyncCommand RefreshTranslationEnginesCommand { get; }

    partial void OnTranslationEngineIdChanged(string value)
    {
        Raise(nameof(SelectedTranslationEngine));
        if (!IsWaitingForDraftSync())
        {
            _current = _current with { Translation = _current.Translation with { EngineId = value } };
            OnTranslationEdited();
        }
    }

    private async Task RefreshTranslationEnginesAsync()
    {
        IDeviceTranslationEngineSources sources = await RequireLegacyContext().ServicesAsync();
        foreach (DeviceTranslationEngineSource source in await sources.ListTranslationEngineSourcesAsync())
        {
            ExtensionListItem item = new(source.Id, source.Name, source.Fingerprint, Description: source.Description);
            int index = -1;
            for (int current = 0; current < TranslationEngineOptions.Count; current++)
            {
                if (TranslationEngineOptions[current].Id == source.Id)
                {
                    index = current;
                    break;
                }
            }

            if (index < 0)
            {
                TranslationEngineOptions.Add(item);
            }
            else
            {
                TranslationEngineOptions[index] = item;
            }
        }

        Raise(nameof(SelectedTranslationEngine));
    }

    private async Task ConfigureTranslationEngineAsync()
    {
        await RequireLegacyContext().Settings.SelectSectionAsync("translation");
        ExtensionSettingsViewModel extensions = RequireLegacyContext().Settings.ExtensionSettings;
        extensions.SelectedExtension = extensions.Extensions.FirstOrDefault(item => item.Id == TranslationEngineId);
    }
}

internal static class OcrMultimodalLegacySeed
{
    public const string PackageId = "ocr.multimodal";

    public static bool NeedsSeed(string extensionId, ExtensionConfigSnapshot config)
    {
        return string.Equals(extensionId, PackageId, StringComparison.Ordinal) &&
               config.Revision == 0 && config.Values.Count == 0;
    }

    public static async Task<ExtensionConfigSnapshot> EnsureSeededAsync(IExtensionManager manager,
        string extensionId, ExtensionConfigSnapshot config, DeviceLlmSettings legacy,
        Func<(string ProviderId, string Model)> resolveOcrSelection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manager);
        ArgumentNullException.ThrowIfNull(config);
        if (!NeedsSeed(extensionId, config))
        {
            return config;
        }

        ExtensionConfigSnapshot seeded = new(CreateValues(legacy, resolveOcrSelection()), config.Revision + 1);
        await manager.SaveConfigAsync(extensionId, seeded, cancellationToken);
        return seeded;
    }

    internal static Dictionary<string, string> CreateValues(DeviceLlmSettings legacy,
        (string ProviderId, string Model) ocrSelection)
    {
        return LlmSettingsViewModel.LegacyOcrSettings.CreateSeedValues(legacy, ocrSelection);
    }
}
