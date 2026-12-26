using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;

namespace Patchouli.Reading;

internal sealed class ReadingAutomationPeer : ControlAutomationPeer, IValueProvider
{
    private readonly ReadingView _owner;

    public ReadingAutomationPeer(ReadingView owner) : base(owner)
    {
        _owner = owner;
    }

    protected override AutomationControlType GetAutomationControlTypeCore()
    {
        return AutomationControlType.Text;
    }

    protected override string GetClassNameCore()
    {
        return nameof(ReadingView);
    }

    protected override string? GetNameCore()
    {
        string? name = base.GetNameCore();
        return string.IsNullOrEmpty(name) ? ReadingText.Get("ReadingContent") : name;
    }

    protected override bool IsContentElementCore()
    {
        return true;
    }

    protected override bool IsControlElementCore()
    {
        return true;
    }

    public bool IsReadOnly => true;

    public string? Value => _owner.GetPlainText();

    public void SetValue(string? value)
    {
    }
}
