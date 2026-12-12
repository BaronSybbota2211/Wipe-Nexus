using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RustCompanion.Core;
using RustCompanion.Core.Forecast;
using RustCompanion.Core.Models;
using RustCompanion.Core.RustPlus;

namespace RustCompanion.App.ViewModels;

/// <summary>Внутренний раздел вкладки «Мониторинг». ViewModel раздела — существующий VM (таймеры, респавн РТ, события, контейнеры, гниение), он не дублируется.</summary>
public sealed record MonitoringSectionItem(MonitoringSection Key, string Title, string Summary, object ViewModel);

/// <summary>Строка «Ближайших событий»: повторно используется между обновлениями, чтобы обратный отсчёт менялся на месте, а список не мигал.</summary>
public sealed partial class UpcomingRowViewModel : ObservableObject
{
    private readonly Action<MonitoringSection> _open;
    public UpcomingEvent Event { get; private set; }
    [ObservableProperty] private string _countdown = "—";
    public UpcomingRowViewModel(UpcomingEvent e, Action<MonitoringSection> open, DateTimeOffset now) { Event = e; _open = open; Countdown = UpcomingEvents.Countdown(e, now); }

    public string Title => Event.Title;
    public string TypeLabel => Event.TypeLabel;
    public string ServerText => Event.Server is { Length: > 0 } s ? "Сервер: " + s : "Не привязано к серверу";
    public string CertaintyText => UpcomingEvents.CertaintyRu(Event.Certainty);
    public string CertaintyColor => Event.Certainty switch
    {
        EventCertainty.Confirmed => "#3FB950", EventCertainty.Forecast => "#D9A441", EventCertainty.Waiting => "#6FA8DC", _ => "#8A94A0"
    };
    public string Detail => Event.Detail;
    public string SectionTitle => MonitoringCenterViewModel.TitleOf(Event.Section);

    public void Update(UpcomingEvent e, DateTimeOffset now)
    {
        var changed = !ReferenceEquals(e, Event) && e != Event;
        Event = e;
        if (changed) { OnPropertyChanged(nameof(Title)); OnPropertyChanged(nameof(TypeLabel)); OnPropertyChanged(nameof(ServerText)); OnPropertyChanged(nameof(CertaintyText));
            OnPropertyChanged(nameof(CertaintyColor)); OnPropertyChanged(nameof(Detail)); OnPropertyChanged(nameof(SectionTitle)); }
        Countdown = UpcomingEvents.Countdown(e, now);
    }
    [RelayCommand] private void Open() => _open(Event.Section);
}

/// <summary>Сводная карточка: число и короткое пояснение; нажатие открывает связанный раздел.</summary>
public sealed partial class OverviewCardViewModel : ObservableObject
{
    private readonly Action<MonitoringSection> _open;
    public string Title { get; } public MonitoringSection Section { get; }
    [ObservableProperty] private string _value = "0";
    [ObservableProperty] private string _hint = "";
    public OverviewCardViewModel(string title, MonitoringSection section, Action<MonitoringSection> open) { Title = title; Section = section; _open = open; }
    [RelayCommand] private void Open() => _open(Section);
}

public sealed partial class MonitoringOverviewViewModel : ObservableObject
{
    private readonly Action<MonitoringSection> _open;
    private readonly Dictionary<string, UpcomingRowViewModel> _rows = new();
    public ObservableCollection<UpcomingRowViewModel> Upcoming { get; } = new();
    public OverviewCardViewModel TimersCard { get; } public OverviewCardViewModel EventsCard { get; } public OverviewCardViewModel RespawnCard { get; } public OverviewCardViewModel DecayCard { get; }
    [ObservableProperty] private bool _isEmpty = true;
    [ObservableProperty] private string _updatedText = "Ещё не обновлялось";

    public MonitoringOverviewViewModel(Action<MonitoringSection> open)
    {
        _open = open;
        TimersCard = new("Активные таймеры", MonitoringSection.Timers, open);
        EventsCard = new("Ближайшие события", MonitoringSection.GameEvents, open);
        RespawnCard = new("Ожидаемые респавны", MonitoringSection.Monuments, open);
        DecayCard = new("Активные расчёты гниения", MonitoringSection.Decay, open);
    }

    public void Refresh(IReadOnlyList<UpcomingEvent> all, DateTimeOffset now)
    {
        var sorted = UpcomingEvents.Sort(all).Take(14).ToList();
        // строки переиспользуются по ключу: обратный отсчёт обновляется на месте
        var keep = sorted.Select(e => e.Key).ToHashSet();
        for (var i = Upcoming.Count - 1; i >= 0; i--) if (!keep.Contains(Upcoming[i].Event.Key)) { _rows.Remove(Upcoming[i].Event.Key); Upcoming.RemoveAt(i); }
        for (var i = 0; i < sorted.Count; i++)
        {
            var e = sorted[i];
            if (!_rows.TryGetValue(e.Key, out var row)) { row = new UpcomingRowViewModel(e, _open, now); _rows[e.Key] = row; } else row.Update(e, now);
            if (i < Upcoming.Count && ReferenceEquals(Upcoming[i], row)) continue;
            var at = Upcoming.IndexOf(row);
            if (at >= 0) Upcoming.Move(at, i); else Upcoming.Insert(i, row);
        }
        IsEmpty = Upcoming.Count == 0;

        var timers = all.Count(e => e.Section is MonitoringSection.Timers or MonitoringSection.Containers && e.AtUtc is not null);
        TimersCard.Value = timers.ToString(); TimersCard.Hint = "ручные таймеры и контейнеры";
        var hour = all.Count(e => e.AtUtc is { } t && t <= now.AddHours(1));
        EventsCard.Value = hour.ToString(); EventsCard.Hint = "в ближайший час";
        var respawns = all.Count(e => (e.Section == MonitoringSection.Monuments || e.TypeLabel == "После уничтожения") && e.AtUtc is not null);
        RespawnCard.Value = respawns.ToString(); RespawnCard.Hint = "РТ и Bradley (расчёт)";
        DecayCard.Value = all.Count(e => e.Section == MonitoringSection.Decay).ToString(); DecayCard.Hint = "объектов с расчётом";
        UpdatedText = "Пересчитано: " + now.ToLocalTime().ToString("HH:mm:ss");
    }
}

/// <summary>Раздел «Таймеры»: ручные таймеры (РТ, Deep Sea, вертолёт, Bradley) и сводка по таймерам закрытых контейнеров.</summary>
public sealed partial class TimersSectionViewModel : ObservableObject
{
    private readonly Action<MonitoringSection> _open;
    public GroupViewModel Group { get; }
    public ObservableCollection<string> ContainerLines { get; } = new();
    public string Note => "Это ручные таймеры: приложение не читает данные игры и отсчитывает время от вашей отметки. Deep Sea — тоже ручной таймер: автоматических данных о событии у приложения нет. " +
                          "Прогнозы вертолёта и Bradley по накопленным отметкам — в разделе «Игровые события».";
    [ObservableProperty] private bool _noContainers = true;
    public TimersSectionViewModel(GroupViewModel group, Action<MonitoringSection> open) { Group = group; _open = open; }
    public void Refresh(IEnumerable<ContainerItemViewModel> containers)
    {
        ContainerLines.Clear();
        foreach (var c in containers) ContainerLines.Add($"{c.Timer.Label}: {c.RemainingText} — {c.StatusText}");
        NoContainers = ContainerLines.Count == 0;
    }
    [RelayCommand] private void OpenContainers() => _open(MonitoringSection.Containers);
}

/// <summary>
/// Единая вкладка «Мониторинг»: левое меню разделов и рабочая область справа. Все таймеры, прогнозы и расчёты по-прежнему обновляются в MainViewModel.TickAsync
/// независимо от того, какая вкладка открыта; этот класс только собирает их состояние в сводку и ничего не считает сам.
/// </summary>
public sealed partial class MonitoringCenterViewModel : ObservableObject
{
    private readonly IReadOnlyList<TrackerViewModel> _trackers; private readonly IReadOnlyList<ForecastViewModel> _forecasts;
    private readonly BradleyViewModel _bradley; private readonly MonumentsViewModel _monuments; private readonly ContainerViewModel _container; private readonly DecayViewModel _decay;
    private readonly IClock _clock; private readonly RustPlusManager _rustPlus; private readonly Func<Task> _refreshAll;
    private readonly IReadOnlyList<ServerBoundViewModel> _bound; private bool _syncing;
    private readonly TimersSectionViewModel _timers;

    public IReadOnlyList<MonitoringSectionItem> Sections { get; }
    public MonitoringOverviewViewModel Overview { get; }
    public ObservableCollection<ServerOption> Servers => _forecasts[0].Servers;
    [ObservableProperty] private MonitoringSectionItem _selected;
    [ObservableProperty] private object _current;
    [ObservableProperty] private ServerOption? _selectedServer;
    [ObservableProperty] private string _connectionText = "";
    [ObservableProperty] private string _dataText = "";
    [ObservableProperty] private bool _refreshing;

    public static string TitleOf(MonitoringSection s) => s switch
    {
        MonitoringSection.Overview => "Обзор", MonitoringSection.Timers => "Таймеры", MonitoringSection.Monuments => "Респавн РТ",
        MonitoringSection.GameEvents => "Игровые события", MonitoringSection.Containers => "Контейнеры", _ => "Гниение"
    };

    public MonitoringCenterViewModel(IReadOnlyList<TrackerViewModel> trackers, IReadOnlyList<ForecastViewModel> forecasts, BradleyViewModel bradley, MonumentsViewModel monuments,
        ContainerViewModel container, DecayViewModel decay, IClock clock, RustPlusManager rustPlus, Func<Task> refreshAll)
    {
        _trackers = trackers; _forecasts = forecasts; _bradley = bradley; _monuments = monuments; _container = container; _decay = decay; _clock = clock; _rustPlus = rustPlus; _refreshAll = refreshAll;
        Overview = new MonitoringOverviewViewModel(Open);
        ForecastViewModel F(ObservedKind k) => forecasts.First(f => f.Kind == k);
        _timers = new TimersSectionViewModel(new GroupViewModel("Таймеры",
            new("РТ (лут)", trackers[0]), new("Deep Sea", trackers[1]), new("Вертолёт", trackers[2]), new("Bradley", trackers[3])), Open);
        var events = new GroupViewModel("Игровые события",
            new("Чинук", F(ObservedKind.Chinook)), new("Вертолёт", F(ObservedKind.PatrolHelicopter)), new("Bradley: появление", F(ObservedKind.BradleyAppeared)),
            new("Bradley: после уничтожения", bradley), new("Грузовой корабль", F(ObservedKind.CargoShip)), new("Аэрдроп", F(ObservedKind.Airdrop)));
        Sections = new List<MonitoringSectionItem>
        {
            new(MonitoringSection.Overview, "Обзор", "Ближайшие события и сводка", Overview),
            new(MonitoringSection.Timers, "Таймеры", "Ручные таймеры, Deep Sea, контейнеры", _timers),
            new(MonitoringSection.Monuments, "Респавн РТ", "Памятники и прогноз респавна", monuments),
            new(MonitoringSection.GameEvents, "Игровые события", "Чинук, вертолёт, Bradley, корабль, аэрдроп", events),
            new(MonitoringSection.Containers, "Контейнеры", "Закрытый контейнер: 15 минут", container),
            new(MonitoringSection.Decay, "Гниение", "Расчёт разрушения построек", decay),
        };
        _selected = Sections[0]; _current = Sections[0].ViewModel;

        _bound = new ServerBoundViewModel[] { bradley, monuments }.Concat(forecasts).ToList();
        _selectedServer = _forecasts[0].SelectedServer;
        foreach (var b in _bound) b.PropertyChanged += OnBoundChanged;     // выбор сервера в любом разделе применяется ко всем серверным разделам
    }

    public void Open(MonitoringSection s) => Selected = Sections.First(x => x.Key == s);

    partial void OnSelectedChanged(MonitoringSectionItem value)
    {
        Current = value.ViewModel; OnPropertyChanged(nameof(ServerPickerVisible));
    }

    /// <summary>Выбор сервера нужен там, где данные привязаны к серверу: обзор, респавн РТ, игровые события. Таймеры, контейнеры и гниение от сервера не зависят.</summary>
    public bool ServerPickerVisible => Selected.Key is MonitoringSection.Overview or MonitoringSection.Monuments or MonitoringSection.GameEvents;

    partial void OnSelectedServerChanged(ServerOption? value) => ApplyServer(value);

    private void OnBoundChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_syncing || e.PropertyName != nameof(ServerBoundViewModel.SelectedServer) || sender is not ServerBoundViewModel vm) return;
        var chosen = vm.SelectedServer;
        // Списки серверов пересоздаются при перечитывании (новые объекты ServerOption), поэтому сравниваем по Id, а ссылку на выбранный элемент обновляем без рассылки.
        var match = Servers.FirstOrDefault(s => s.Id == chosen?.Id);
        if (chosen?.Id == SelectedServer?.Id)
        {
            if (match is not null && !ReferenceEquals(match, SelectedServer)) { _syncing = true; try { SelectedServer = match; } finally { _syncing = false; } }
            return;
        }
        SelectedServer = match ?? chosen;
    }

    private void ApplyServer(ServerOption? s)
    {
        if (s is null || _syncing) return;
        _syncing = true;
        try
        {
            foreach (var f in _forecasts) if (f.SelectedServer?.Id != s.Id) f.SelectedServer = f.Servers.FirstOrDefault(x => x.Id == s.Id) ?? f.SelectedServer;
            if (_bradley.SelectedServer?.Id != s.Id) _bradley.SelectedServer = _bradley.Servers.FirstOrDefault(x => x.Id == s.Id) ?? _bradley.SelectedServer;
            if (_monuments.SelectedServer?.Id != s.Id) _monuments.SelectedServer = _monuments.Servers.FirstOrDefault(x => x.Id == s.Id) ?? _monuments.SelectedServer;
        }
        finally { _syncing = false; }
    }

    /// <summary>Собирает события из существующих VM (расчёты уже выполнены их собственными тиками) и обновляет сводку. Вызывается из TickAsync, а не из View.</summary>
    public void Refresh()
    {
        var now = _clock.UtcNow;
        var list = new List<UpcomingEvent>();
        foreach (var t in _trackers) foreach (var i in t.Items) if (UpcomingEvents.FromTimer(i.Entry) is { } e) list.Add(e);
        foreach (var f in _forecasts) if (f.LastResult is { } r && UpcomingEvents.FromForecast(f.Kind, r, f.SelectedServer?.Name) is { } e) list.Add(e);
        if (_bradley.Status is { } bs && UpcomingEvents.FromBradleyAfterDestroy(bs, _bradley.SelectedServer?.Name) is { } be) list.Add(be);
        foreach (var m in _monuments.Items) if (m.Forecast is { } mf && UpcomingEvents.FromMonument(m.Tracked.MonumentId, m.Name, mf, _monuments.SelectedServer?.Name) is { } e) list.Add(e);
        foreach (var c in _container.Items) if (UpcomingEvents.FromContainer(c.Timer, null, now) is { } e) list.Add(e);
        foreach (var d in _decay.Items) if (d.Result is { } dr && UpcomingEvents.FromDecay(d.Obj, dr) is { } e) list.Add(e);
        Overview.Refresh(list, now);
        _timers.Refresh(_container.Items);

        ConnectionText = _rustPlus.IsConnected ? $"Rust+: подключён{(_rustPlus.Server is { } s ? " к «" + s.Name + "»" : "")}" : "Rust+: не подключён (для этой вкладки не обязателен)";
        DataText = "Данные: ваши отметки и локальные расчёты — приложение не читает память игры и серверные таймеры";
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        Refreshing = true;
        try { await _refreshAll(); Refresh(); }
        finally { Refreshing = false; }
    }
}
