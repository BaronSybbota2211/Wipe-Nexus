using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RustCompanion.Core;
using RustCompanion.Core.Models;
using RustCompanion.Core.Net;
using RustCompanion.Core.RustPlus;
using RustCompanion.Core.Services;
using RustCompanion.Core.Watch;

namespace RustCompanion.App.ViewModels;

public sealed record SettingsSectionItem(string Key, string Title, string Summary, object ViewModel);

// Страницы центра настроек. Все они показывают один и тот же SettingsViewModel (значения и сохранение не менялись), поэтому ни один параметр не потерян.
public sealed record ConnectionsPage(SettingsViewModel Settings, System.Windows.Input.ICommand OpenRustPlus);
public sealed record DiscoveryPage(SettingsViewModel Settings);
public sealed record WatchingPage(SettingsViewModel Settings);
public sealed record DataPage(SettingsViewModel Settings);
public sealed record AdvancedPage(SettingsViewModel Settings);
public sealed record NotificationsPage(SettingsViewModel Settings, NotificationsViewModel Channels, DeliveryJournalViewModel Journal);

/// <summary>Пункт проверки готовности простым языком: что это, зачем, что будет без него и куда нажать.</summary>
public sealed partial class SetupItemViewModel : ObservableObject
{
    private readonly Action<string> _go;
    public SetupItem Item { get; }
    public SetupItemViewModel(SetupItem item, Action<string> go) { Item = item; _go = go; }
    public string Title => Item.Title;
    public string StatusText => Item.StatusText;
    public string Why => Item.Why;
    public string IfMissing => Item.IfMissing;
    public string ImportanceText => Item.Importance switch
    {
        SetupImportance.Required => "Нужно для базовой работы", SetupImportance.Recommended => "Рекомендуется", _ => "По желанию"
    };
    public string StateColor => Item.State switch
    {
        SetupState.Done => "#3FB950", SetupState.Warning => "#D9A441", _ => Item.Importance == SetupImportance.Required ? "#E5484D" : "#8A94A0"
    };
    public bool NeedsAttention => Item.State != SetupState.Done;
    public string ActionText => Item.Target switch
    {
        "connections" => "Открыть «Подключения»", "discovery" => "Открыть «Поиск серверов и игроков»", "watching" => "Открыть «Наблюдение»",
        "notifications" => "Открыть «Уведомления»", "overlay" => "Открыть «Overlay»", var t when t.StartsWith("tab:") => $"Открыть вкладку «{t[4..]}»", _ => "Открыть"
    };
    [RelayCommand] private void Go() => _go(Item.Target);
}

public sealed partial class SettingsOverviewViewModel : ObservableObject
{
    public ObservableCollection<SetupItemViewModel> Items { get; } = new();
    [ObservableProperty] private string _summary = "Проверяю состояние…";
    [ObservableProperty] private string _verdict = "";
    [ObservableProperty] private bool _basicsReady;
    private readonly Action _startWizard; private readonly Func<Task<string>> _checkSteam;
    /// <summary>Итоговые статусы подключений: настроено / частично / отсутствует / внешний сервис недоступен.</summary>
    public ObservableCollection<ConnectionState> Connections { get; } = new();
    [ObservableProperty] private string _checkMessage = "";
    public SettingsOverviewViewModel(Action startWizard, Func<Task<string>> checkSteam) { _startWizard = startWizard; _checkSteam = checkSteam; }
    [RelayCommand] private void StartWizard() => _startWizard();
    /// <summary>Реальный запрос к Steam с сохранённым ключом (проверка ключа Steam).</summary>
    [RelayCommand] private async Task CheckSteam() { CheckMessage = "Проверяю ключ Steam…"; CheckMessage = await _checkSteam(); }

    public void ApplyConnections(IReadOnlyList<ConnectionState> list) { Connections.Clear(); foreach (var c in list) Connections.Add(c); }

    public void Apply(IReadOnlyList<SetupItem> items, Action<string> go)
    {
        Items.Clear();
        foreach (var i in items.OrderBy(i => i.State == SetupState.Done ? 1 : 0).ThenBy(i => (int)i.Importance)) Items.Add(new SetupItemViewModel(i, go));
        var (done, total, problems) = SetupChecklist.Summary(items);
        BasicsReady = SetupChecklist.BasicsReady(items);
        Summary = $"Готово пунктов: {done} из {total}" + (problems > 0 ? $" • требует внимания: {problems}" : "");
        Verdict = BasicsReady ? "Базовые функции готовы к работе." : "Для базовой работы ещё нужно настроить обязательные пункты (отмечены красным).";
    }
}

public sealed partial class DeliveryJournalViewModel : ObservableObject
{
    private readonly MonitoringService _monitoring;
    public ObservableCollection<string> Lines { get; } = new();
    [ObservableProperty] private string _status = "";
    public DeliveryJournalViewModel(MonitoringService monitoring) { _monitoring = monitoring; }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        try
        {
            var items = await _monitoring.DeliveryJournalAsync(50);
            Lines.Clear(); foreach (var i in items) Lines.Add(OutboxJournal.Line(i));
            Status = items.Count == 0 ? "Пока пусто: записи появляются, когда наблюдаемый игрок заходит на сервер или выходит (если включены уведомления)." : $"Последние записи: {items.Count}";
        }
        catch (Exception ex) { Status = "Не удалось прочитать журнал: " + ex.Message; }
    }
}

public sealed partial class SetupWizardViewModel : ObservableObject
{
    private readonly SettingsCenterViewModel _center;
    public SettingsViewModel Settings { get; }
    public IReadOnlyList<WizardStep> Steps => SetupChecklist.Wizard;
    [ObservableProperty] private int _index;
    [ObservableProperty] private SetupItemViewModel? _item;
    [ObservableProperty] private string _keyCheck = "";
    [ObservableProperty] private string _finishMessage = "";
    [ObservableProperty] private ConnectionState? _steamConnection;
    [ObservableProperty] private ConnectionState? _rustMapsConnection;
    public ObservableCollection<SetupItemViewModel> Summary { get; } = new();
    public ObservableCollection<ConnectionState> Connections => _center.Overview.Connections;

    public SetupWizardViewModel(SettingsCenterViewModel center, SettingsViewModel settings) { _center = center; Settings = settings; }

    public WizardStep Current => Steps[Index];
    public string Progress => $"Шаг {Index + 1} из {Steps.Count}";
    public bool IsFirst => Index == 0;
    public bool IsLast => Index == Steps.Count - 1;
    public bool IsNotFirst => Index > 0;
    public bool IsNotLast => Index < Steps.Count - 1;
    public bool IsSteamKeyStep => Current.Id == "steam-key";
    public bool IsNotifyStep => Current.Id == "notify-channels";
    public bool IsRustMapsStep => Current.Id == "rustmaps";
    public bool IsTabStep => Current.Id is "server" or "watch" or "rustplus";
    public bool StepDone => Item?.Item.State == SetupState.Done;
    public string TabButtonText => Current.Id switch { "server" => "Открыть «Поиск сервера»", "watch" => "Открыть «Наблюдение»", "rustplus" => "Открыть «Rust+»", _ => "" };

    partial void OnIndexChanged(int value) { KeyCheck = ""; Rebuild(); }
    partial void OnItemChanged(SetupItemViewModel? value) => OnPropertyChanged(nameof(StepDone));

    /// <summary>Обновляет состояние текущего шага по свежему снимку (вызывается центром после каждой проверки).</summary>
    public void Rebuild()
    {
        foreach (var n in new[] { nameof(Current), nameof(Progress), nameof(IsFirst), nameof(IsLast), nameof(IsNotFirst), nameof(IsNotLast), nameof(IsSteamKeyStep), nameof(IsNotifyStep), nameof(IsRustMapsStep), nameof(IsTabStep), nameof(TabButtonText) }) OnPropertyChanged(n);
        var found = Current.ItemId is { } id ? _center.Overview.Items.FirstOrDefault(i => i.Item.Id == id) : null;
        Item = found; OnPropertyChanged(nameof(StepDone));
        SteamConnection = _center.Overview.Connections.FirstOrDefault(c => c.Kind == ConnectionKind.SteamApi);
        RustMapsConnection = _center.Overview.Connections.FirstOrDefault(c => c.Kind == ConnectionKind.RustMaps);
        Summary.Clear();
        if (IsLast) foreach (var i in _center.Overview.Items.Where(i => i.Item.Importance != SetupImportance.Optional)) Summary.Add(i);
    }

    public void Restart() { Index = 0; Rebuild(); }

    [RelayCommand] private void Next() { if (Index < Steps.Count - 1) Index++; }
    [RelayCommand] private void Back() { if (Index > 0) Index--; }

    [RelayCommand]
    private async Task Finish()
    {
        FinishMessage = "";
        // «Завершён» — только после явного нажатия и подтверждённой записи маркера. Если запись не удалась, мастер остаётся незавершённым.
        if (await Settings.CompleteWizardAsync()) { _center.Open("overview"); await _center.RefreshStatusAsync(); }
        else FinishMessage = Settings.Message;
    }

    [RelayCommand] private void OpenTab() => _center.Go(Current.Id switch { "server" => "tab:Поиск сервера", "watch" => "tab:Наблюдение", _ => "tab:Rust+" });
    [RelayCommand] private void ShowTestOverlay() => _center.ShowTestOverlay();

    /// <summary>Сохраняет введённый ключ и проверяет его реальным запросом к Steam.</summary>
    [RelayCommand]
    private async Task SaveAndCheckKey()
    {
        if (!string.IsNullOrWhiteSpace(Settings.SteamKeyInput)) await Settings.SaveCommand.ExecuteAsync(null);
        KeyCheck = "Проверяю ключ…";
        KeyCheck = await _center.CheckSteamAsync();
    }

    /// <summary>Сохраняет введённый ключ RustMaps. Отдельной проверки у RustMaps нет, поэтому статус появится после первой загрузки данных карты.</summary>
    [RelayCommand]
    private async Task SaveRustMapsKey()
    {
        if (!string.IsNullOrWhiteSpace(Settings.RustMapsKeyInput)) await Settings.SaveCommand.ExecuteAsync(null);
        await _center.RefreshStatusAsync();
    }
}

/// <summary>
/// Центр настроек: девять разделов вместо одной длинной страницы. Значения и сохранение — прежние (SettingsViewModel, NotificationsViewModel, OverlayViewModel),
/// добавлены объяснения «что это, нужно ли, что будет без него», проверка готовности и мастер первоначальной настройки.
/// </summary>
public sealed partial class SettingsCenterViewModel : ObservableObject
{
    private readonly ISettingsProvider _provider; private readonly ISecretStore _secrets; private readonly WatchRepository _watch;
    private readonly PairedServerRepository _paired; private readonly RustPlusManager _rustPlus;
    private readonly ISteamStatusSource _steam; private readonly FirstRunInfo _firstRun;
    private CheckOutcome _steamOutcome = CheckOutcome.NotChecked;
    private Action<string>? _navigateTab; private Action? _showTestOverlay;

    public SettingsViewModel Settings { get; }
    public SettingsOverviewViewModel Overview { get; }
    public SetupWizardViewModel Wizard { get; }
    public DeliveryJournalViewModel Journal { get; }
    public IReadOnlyList<SettingsSectionItem> Sections { get; }
    [ObservableProperty] private SettingsSectionItem _selected;
    [ObservableProperty] private object _current;

    public SettingsCenterViewModel(SettingsViewModel settings, NotificationsViewModel notifications, OverlayViewModel overlay, MonitoringService monitoring, ISettingsProvider provider,
        ISecretStore secrets, WatchRepository watch, PairedServerRepository paired, RustPlusManager rustPlus, ISteamStatusSource steam, FirstRunInfo firstRun)
    {
        Settings = settings; _provider = provider; _secrets = secrets; _watch = watch; _paired = paired; _rustPlus = rustPlus; _steam = steam; _firstRun = firstRun;
        Journal = new DeliveryJournalViewModel(monitoring);
        Overview = new SettingsOverviewViewModel(() => { Wizard!.Restart(); Open("wizard"); }, CheckSteamAsync);
        Wizard = new SetupWizardViewModel(this, settings);
        Sections = new List<SettingsSectionItem>
        {
            new("overview", "Обзор и состояние", "Что настроено, а что нет", Overview),
            new("wizard", "Мастер настройки", "Пошагово — для первого запуска", Wizard),
            new("connections", "Подключения и источники", "Ключи Steam и RustMaps, Rust+", new ConnectionsPage(settings, new RelayCommand(() => Go("tab:Rust+")))),
            new("discovery", "Поиск серверов и игроков", "Опрос серверов, сбор данных", new DiscoveryPage(settings)),
            new("watching", "Наблюдение", "Как часто и как точно следим", new WatchingPage(settings)),
            new("notifications", "Уведомления", "Куда и о чём сообщать", new NotificationsPage(settings, notifications, Journal)),
            new("overlay", "Overlay", "Плашки поверх игры", overlay),
            new("data", "Данные и копии", "Экспорт, импорт, резервная копия", new DataPage(settings)),
            new("advanced", "Дополнительно и диагностика", "Редкие параметры и журнал", new AdvancedPage(settings)),
        };
        _selected = Sections[0]; _current = Sections[0].ViewModel;
        Settings.PropertyChanged += OnSettingsChanged;
    }

    public void Bind(Action<string> navigateTab, Action showTestOverlay) { _navigateTab = navigateTab; _showTestOverlay = showTestOverlay; }
    public void ShowTestOverlay() => _showTestOverlay?.Invoke();

    /// <summary>Сохранение настроек перепроверяет готовность (например, после ввода ключа).</summary>
    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.Message) && Settings.Message == "Сохранено.") _ = RefreshStatusAsync();
    }

    /// <summary>Нужна ли панель «Сохранить»: разделы с изменяемыми значениями SettingsViewModel (не обзор, не мастер, не Overlay с собственными кнопками, не данные).</summary>
    public bool ShowSaveBar => Selected.Key is "connections" or "discovery" or "watching" or "notifications" or "advanced";

    partial void OnSelectedChanged(SettingsSectionItem value)
    {
        Current = value.ViewModel; OnPropertyChanged(nameof(ShowSaveBar));
        if (value.Key is "overview" or "wizard") _ = RefreshStatusAsync();
        if (value.Key == "notifications") _ = Journal.RefreshAsync();
    }

    public void Open(string key) => Selected = Sections.FirstOrDefault(s => s.Key == key) ?? Sections[0];

    /// <summary>Переход из пункта проверки: либо раздел настроек, либо вкладка приложения ("tab:Название").</summary>
    public void Go(string target)
    {
        if (target.StartsWith("tab:", StringComparison.Ordinal)) { _navigateTab?.Invoke(target[4..]); return; }
        Open(target);
    }

    public async Task<SetupSnapshot> BuildSnapshotAsync()
    {
        var s = _provider.Current;
        var tracked = await _watch.ListTrackedServersAsync();
        var watched = await _watch.ListWatchAsync();
        var paired = await _paired.ListAsync();
        bool Has(string name) => !string.IsNullOrEmpty(_secrets.Get(name));
        return new SetupSnapshot(Has(SecretNames.SteamApiKey), Has(SecretNames.RustMapsApiKey), tracked.Count, watched.Count, watched.Count(w => string.IsNullOrEmpty(w.SteamId)),
            paired.Count > 0, _rustPlus.IsConnected, s.ServerMonitoringEnabled, s.SteamMonitoringEnabled, s.OverlayEnabled, s.PlayerJoinNotifyChannel, s.PlayerExitNotifyChannel);
    }

    /// <summary>Реальный запрос к Steam Web API с сохранённым ключом (профиль публичного аккаунта Valve). 403 — ключ отклонён; сеть/лимит — внешний сервис недоступен.</summary>
    public async Task<string> CheckSteamAsync()
    {
        var r = await _steam.GetStatusAsync("76561197960435530", CancellationToken.None);
        _steamOutcome = ConnectionStatuses.FromSteam(r.State);
        await RefreshStatusAsync();
        return r.State switch
        {
            SourceState.Ok => "Ключ работает: Steam ответил.",
            SourceState.NotConfigured => "Ключ не задан: вставьте его в поле и сохраните.",
            SourceState.AccessDenied => "Steam отклонил ключ. Проверьте, что скопирован весь ключ без пробелов.",
            _ => "Внешний сервис недоступен или не ответил: " + r.Message
        };
    }

    public async Task RefreshStatusAsync()
    {
        try
        {
            var snap = await BuildSnapshotAsync();
            Overview.Apply(SetupChecklist.Evaluate(snap), Go);
            // статус RustMaps — только по реальным обращениям к API (отдельной проверки ключа у RustMaps нет); Steam — по результату последней проверки
            var maps = ConnectionStatuses.FromRustMaps(RustMapsClient.LastObservedStatus ?? RustMapsStatus.NoKey);
            Overview.ApplyConnections(ConnectionStatuses.Evaluate(snap, snap.SteamKeySet ? _steamOutcome : CheckOutcome.NotChecked, maps));
            Wizard.Rebuild();
        }
        catch (Exception ex) { Overview.Summary = "Не удалось проверить состояние: " + ex.Message; }
    }

    /// <summary>
    /// Первичная проверка при запуске. Решение — в <see cref="SetupWizardPolicy"/>: мастер открывается сам на новой пустой установке и затем при каждом запуске,
    /// пока не будет нажато «Завершить». При автооткрытии записывается только «не завершён» (Pending), но не «пройден» (Seen).
    /// </summary>
    public async Task InitializeAsync()
    {
        await RefreshStatusAsync();
        try
        {
            var snap = await BuildSnapshotAsync(); var cur = _provider.Current;
            var d = SetupWizardPolicy.Decide(cur.SetupWizardSeen, cur.SetupWizardPending, _firstRun, snap);
            if (!d.AutoOpen) return;
            if (d.MarkPending) { try { await Settings.MarkWizardPendingAsync(); } catch (Exception) { /* показать мастер важнее отметки */ } }
            Wizard.Restart(); Open("wizard"); RequestOpen?.Invoke();
        }
        catch (Exception) { /* мастер необязателен */ }
    }

    /// <summary>Просит главное окно показать вкладку «Настройки» (автооткрытие мастера на пустой установке).</summary>
    public event Action? RequestOpen;
}
