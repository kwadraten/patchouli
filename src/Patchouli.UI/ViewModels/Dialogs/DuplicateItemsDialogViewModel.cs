using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Ids;
using Patchouli.UI.Diagnostics;
using Patchouli.UI.ViewModels.Core;

namespace Patchouli.UI.ViewModels.Dialogs;

public enum DuplicateItemsDialogResult
{
    Closed
}

public sealed partial class DuplicateItemPairViewModel : ViewModelBase
{
    private readonly DuplicateItemPair _pair;
    private readonly IReadOnlyDictionary<ItemId, string> _titles;

    public DuplicateItemPairViewModel(
        DuplicateItemPair pair,
        IReadOnlyDictionary<ItemId, string> titles,
        ICommand processCommand,
        ICommand skipCommand)
    {
        _pair = pair;
        _titles = titles;
        ProcessCommand = processCommand;
        SkipCommand = skipCommand;
    }

    public DuplicateItemPair Pair => _pair;

    public string TitleA => _titles.GetValueOrDefault(_pair.ItemIdA) ?? _pair.ItemIdA.ToString();

    public string TitleB => _titles.GetValueOrDefault(_pair.ItemIdB) ?? _pair.ItemIdB.ToString();

    public string ReasonsText => string.Join(UiText.Get("ListSeparator"), _pair.Reasons.Select(ReasonLabel));

    public string DefaultTargetText
    {
        get
        {
            string targetTitle = _titles.GetValueOrDefault(_pair.DefaultTargetItemId)
                                 ?? _pair.DefaultTargetItemId.ToString();
            return UiText.Format("Keep", targetTitle);
        }
    }

    public ICommand ProcessCommand { get; }

    public ICommand SkipCommand { get; }

    private static string ReasonLabel(DuplicateItemReason reason)
    {
        return reason switch
        {
            DuplicateItemReason.IdentifierMatch => UiText.Get("IdenticalIdentifiers"),
            DuplicateItemReason.SimilarMetadata => UiText.Get("SimilarItemMetadata"),
            DuplicateItemReason.FileHashMatch => UiText.Get("IdenticalPrimaryDocumentHash"),
            _ => reason.ToString()
        };
    }
}

public sealed partial class DuplicateItemsDialogViewModel : ViewModelBase
{
    private readonly Func<DuplicateItemPair, Task<bool>> _processPairAsync;

    public DuplicateItemsDialogViewModel(
        IReadOnlyList<DuplicateItemPair> pairs,
        IReadOnlyDictionary<ItemId, string> titles,
        Func<DuplicateItemPair, Task<bool>> processPairAsync)
    {
        _processPairAsync = processPairAsync;

        ProcessCommand = new RelayCommand<DuplicateItemPairViewModel>(Process);
        SkipCommand = new RelayCommand<DuplicateItemPairViewModel>(Skip);
        CloseCommand = new RelayCommand(_ => RequestClose?.Invoke(DuplicateItemsDialogResult.Closed));

        Pairs = new ObservableCollection<DuplicateItemPairViewModel>(
            pairs.Select(pair => new DuplicateItemPairViewModel(pair, titles, ProcessCommand, SkipCommand)));

        IObservable<Unit> pairsChanged = Observable
            .FromEventPattern<NotifyCollectionChangedEventHandler, NotifyCollectionChangedEventArgs>(
                h => Pairs.CollectionChanged += h,
                h => Pairs.CollectionChanged -= h)
            .Select(_ => Unit.Default);

        pairsChanged
            .Select(_ => Pairs.Count > 0)
            .BindOutput(this, has => HasPairs = has, ImmediateScheduler.Instance, null, true, Pairs.Count > 0);

        pairsChanged
            .Select(_ => Pairs.Count == 0)
            .BindOutput(this, no => NoPairs = no, ImmediateScheduler.Instance, null, true, Pairs.Count == 0);
    }

    public ObservableCollection<DuplicateItemPairViewModel> Pairs { get; }

    [ObservableProperty] public partial bool HasPairs { get; private set; }

    [ObservableProperty] public partial bool NoPairs { get; private set; } = true;

    public RelayCommand<DuplicateItemPairViewModel> ProcessCommand { get; }

    public RelayCommand<DuplicateItemPairViewModel> SkipCommand { get; }

    public RelayCommand CloseCommand { get; }

    public Action<DuplicateItemsDialogResult>? RequestClose { get; set; }

    private void Process(DuplicateItemPairViewModel? pairViewModel)
    {
        if (pairViewModel is null)
        {
            return;
        }

        ProcessAsync(pairViewModel).Observe("ui-command", "process-duplicate-pair");
    }

    private async Task ProcessAsync(DuplicateItemPairViewModel pairViewModel)
    {
        bool processed;
        try
        {
            processed = await _processPairAsync(pairViewModel.Pair);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (processed)
        {
            RemovePair(pairViewModel);
        }
    }

    private void Skip(DuplicateItemPairViewModel? pairViewModel)
    {
        if (pairViewModel is null)
        {
            return;
        }

        RemovePair(pairViewModel);
    }

    private void RemovePair(DuplicateItemPairViewModel pairViewModel)
    {
        Pairs.Remove(pairViewModel);

        if (Pairs.Count == 0)
        {
            RequestClose?.Invoke(DuplicateItemsDialogResult.Closed);
        }
    }
}

public sealed class RelayCommand<T> : ICommand
{
    private readonly Action<T?> _execute;

    public RelayCommand(Action<T?> execute)
    {
        _execute = execute;
    }

    public event EventHandler? CanExecuteChanged
    {
        add { }
        remove { }
    }

    public bool CanExecute(object? parameter)
    {
        return true;
    }

    public void Execute(object? parameter)
    {
        _execute(parameter is T value ? value : default);
    }
}
