using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Core.Bibliography;
using Patchouli.UI.ViewModels;

namespace Patchouli.UI.ViewModels.Editor;

public sealed partial class ItemFieldDescriptor : ViewModelBase
{
    private bool _isUpdatingLanguageSelection;

    private static readonly IReadOnlyList<LanguageOption> KnownLanguages = Array.AsReadOnly(new LanguageOption[]
    {
        new("", UiText.Get("Unspecified")),
        new("ar", UiText.Get("Arabic")), new("cs", UiText.Get("Czech")), new("da", UiText.Get("Danish")),
        new("de", UiText.Get("German")),
        new("el", UiText.Get("Greek")), new("en", UiText.Get("English")), new("es", UiText.Get("Spanish")),
        new("fi", UiText.Get("Finnish")),
        new("fr", UiText.Get("French")), new("he", UiText.Get("Hebrew")), new("hi", UiText.Get("Hindi")),
        new("hu", UiText.Get("Hungarian")),
        new("id", UiText.Get("Indonesian")), new("it", UiText.Get("Italian")), new("ja", UiText.Get("Japanese")),
        new("ko", UiText.Get("Korean")),
        new("nl", UiText.Get("Dutch")), new("no", UiText.Get("Norwegian")), new("pl", UiText.Get("Polish")),
        new("pt", UiText.Get("Portuguese")),
        new("ro", UiText.Get("Romanian")), new("ru", UiText.Get("Russian")), new("sv", UiText.Get("Swedish")),
        new("th", UiText.Get("Thai")),
        new("tr", UiText.Get("Turkish")), new("uk", UiText.Get("Ukrainian")), new("vi", UiText.Get("Vietnamese")),
        new("zh", UiText.Get("Chinese"))
    });

    [ObservableProperty] private string _value = "";
    [ObservableProperty] private LanguageOption? _selectedLanguageOption;

    public string Key { get; }
    public string Label { get; }

    public string
        Type { get; }

    public string? IdentifierScheme { get; }

    public string? ExtraCslVariableKey { get; }

    public Action<ItemFieldDescriptor, string>? ValueChanged { get; set; }

    public AsyncCommand? LookupFromUrlCommand { get; set; }

    [ExcludeFromDerivedGeneration]
    public bool ShowsLookupButton => IsIdentifierBacked &&
                                     string.Equals(IdentifierScheme, BuiltInIdentifierSchemes.URL,
                                         StringComparison.Ordinal) &&
                                     LookupFromUrlCommand is not null;

    [ExcludeFromDerivedGeneration] public bool IsString => Type == "String";
    [ExcludeFromDerivedGeneration] public bool IsMultilineString => Type == "MultilineString";
    [ExcludeFromDerivedGeneration] public bool IsNoteLineEditor => Type == "Note";
    [ExcludeFromDerivedGeneration] public bool IsLanguage => Type == "Language";

    [ExcludeFromDerivedGeneration]
    public IReadOnlyList<LanguageOption> LanguageOptions => !IsLanguage || string.IsNullOrEmpty(Value) ||
                                                            KnownLanguages.Any(option => option.Code == Value)
        ? KnownLanguages
        : Array.AsReadOnly(KnownLanguages.Append(ResolveLanguageOption(Value)).ToArray());

    [ExcludeFromDerivedGeneration] public bool IsDate => Type == "Date";

    [ExcludeFromDerivedGeneration]
    public DateTime? CalendarDate
    {
        get => Value.Length == 10 && ItemDateText.TryParse(Value, out DateTime date) ? date : null;
        set
        {
            if (value is { } date)
            {
                Value = date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            }
        }
    }

    [ExcludeFromDerivedGeneration]
    public DateTime CalendarDisplayDate => ItemDateText.TryParse(Value, out DateTime date) ? date : DateTime.Today;

    [ExcludeFromDerivedGeneration] public bool IsCreatorList => Type == "CreatorList";
    [ExcludeFromDerivedGeneration] public bool IsIdentifierBacked => Type == "IdentifierBacked";
    [ExcludeFromDerivedGeneration] public bool IsExtraCslBacked => Type == "ExtraCslBacked";

    public ItemFieldDescriptor(string key, string label, string type, string? identifierScheme = null,
        string? extraCslVariableKey = null)
    {
        Key = key;
        Label = label;
        Type = type;
        IdentifierScheme = identifierScheme;
        ExtraCslVariableKey = extraCslVariableKey;
        if (IsLanguage)
        {
            SelectedLanguageOption = ResolveLanguageOption(Value);
        }
    }

    partial void OnValueChanged(string value)
    {
        if (IsDate)
        {
            Raise(nameof(CalendarDate));
            Raise(nameof(CalendarDisplayDate));
        }

        if (IsLanguage && !_isUpdatingLanguageSelection)
        {
            _isUpdatingLanguageSelection = true;
            try
            {
                Raise(nameof(LanguageOptions));
                SelectedLanguageOption = ResolveLanguageOption(value);
            }
            finally
            {
                _isUpdatingLanguageSelection = false;
            }
        }

        ValueChanged?.Invoke(this, value);
    }

    partial void OnSelectedLanguageOptionChanged(LanguageOption? value)
    {
        if (!IsLanguage || _isUpdatingLanguageSelection)
        {
            return;
        }

        if (value is null)
        {
            _isUpdatingLanguageSelection = true;
            try
            {
                SelectedLanguageOption = ResolveLanguageOption(Value);
            }
            finally
            {
                _isUpdatingLanguageSelection = false;
            }

            return;
        }

        _isUpdatingLanguageSelection = true;
        try
        {
            Value = value.Code;
        }
        finally
        {
            _isUpdatingLanguageSelection = false;
        }
    }

    private static LanguageOption ResolveLanguageOption(string value)
    {
        LanguageOption? exact = KnownLanguages.FirstOrDefault(option => option.Code == value);
        if (exact is not null)
        {
            return exact;
        }

        string? normalized = ItemLanguage.Normalize(value);
        string? primaryLanguage = ItemLanguage.GetPrimaryLanguage(normalized);
        string? knownName = KnownLanguages.FirstOrDefault(option => option.Code == primaryLanguage)?.DisplayName;
        string displayName = knownName is null
            ? UiText.Format("KeepOriginal", value)
            : UiText.Format("KeepOriginalFormat", knownName, value);
        return new LanguageOption(value, displayName);
    }

    public ObservableCollection<CreatorItemViewModel> Creators { get; } = new();
    public AsyncCommand? AddCreatorCommand { get; set; }
}

public sealed record LanguageOption(string Code, string DisplayName);
