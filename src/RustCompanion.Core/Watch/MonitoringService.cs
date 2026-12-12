using RustCompanion.Core.Data;
using RustCompanion.Core.Models;
using RustCompanion.Core.Net;
using RustCompanion.Core.Notifications;
using RustCompanion.Core.Services;

namespace RustCompanion.Core.Watch;

/// <summary>Вычисленный индикатор наблюдаемого игрока: цвет, действующий уровень достоверности и пояснение для подсказки.</summary>
public sealed record PlayerIndicatorInfo(PlayerIndicator Indicator, IdentityLevel Level, string Detail, PresenceStatus Presence = PresenceStatus.NoData);

/// <summary>
/// Один цикл проверки: независимо по каждому игроку на каждом сервере. Запросы идут последовательно через rate limiter.
/// Уведомления о входе (если включены у игрока) и подтверждённом выходе идут через очередь доставки (<see cref="WatchOutboxProcessor"/>): событие не теряется при ошибке канала,
/// повторяется с паузой и не отправляется дважды.
/// </summary>
public sealed class MonitoringService
{
    private readonly WatchRepository _repo;
    private readonly IServerQuerySource _bm;
    private readonly NotificationDispatcher _dispatcher;
    private readonly ISettingsProvider _settings;
    private readonly IClock _clock;
    private readonly DiagnosticsService? _diag;
    private readonly Database _db;
    private readonly ISteamStatusSource? _steam;
    private readonly IGameNotifier? _game;
    private readonly PlayerDirectoryRepository? _directory;
    private readonly NotificationOutboxRepository _outboxRepo;
    private readonly WatchOutboxProcessor _outbox;
    private readonly Dictionary<long, (SteamPlayerStatus? Status, DateTimeOffset At)> _steamCache = new();
    private readonly Dictionary<long, PlayerIndicatorInfo> _indicators = new();
    private readonly object _lock = new();

    public event Action? CycleCompleted;
    public DateTimeOffset? LastSuccessUtc { get; private set; }
    public SourceState LastSourceState { get; private set; } = SourceState.Ok;
    public string LastSourceMessage { get; private set; } = "";

    public MonitoringService(Database db, WatchRepository repo, IServerQuerySource bm, NotificationDispatcher dispatcher,
        ISettingsProvider settings, IClock clock, DiagnosticsService? diag = null,
        ISteamStatusSource? steam = null, IGameNotifier? game = null, PlayerDirectoryRepository? directory = null)
    {
        _db = db; _repo = repo; _bm = bm; _dispatcher = dispatcher; _settings = settings; _clock = clock; _diag = diag; _steam = steam; _game = game; _directory = directory;
        _outboxRepo = new NotificationOutboxRepository(db); _outbox = new WatchOutboxProcessor(_outboxRepo, game, dispatcher, clock, diag);
    }

    /// <summary>Журнал доставки уведомлений наблюдения: последние записи очереди (состояние по каждому каналу).</summary>
    public Task<IReadOnlyList<OutboxItem>> DeliveryJournalAsync(int limit = 50, CancellationToken ct = default) => _outboxRepo.ListRecentAsync(limit, ct);

    /// <summary>Текущие индикаторы по идентификатору записи наблюдения (обновляются каждый цикл).</summary>
    public PlayerIndicatorInfo IndicatorFor(long watchId) { lock (_lock) return _indicators.TryGetValue(watchId, out var i) ? i : new PlayerIndicatorInfo(PlayerIndicator.Unknown, IdentityLevel.Unconfirmed, "Ещё не проверялся"); }

    public async Task RunCycleAsync(CancellationToken ct)
    {
        var s = _settings.Current;
        var servers = (await _repo.ListTrackedServersAsync(ct)).ToDictionary(x => x.Id);
        var groups = (await _repo.ListGroupsAsync(ct)).ToDictionary(g => g.Id);
        var all = await _repo.ListWatchAsync(null, ct);

        foreach (var w in all)
        {
            ct.ThrowIfCancellationRequested();
            if (!servers.TryGetValue(w.ServerId, out var srv) || srv.SourceKey is null) continue;

            var res = await _bm.CheckPresenceAsync(w.PlayerKey, srv.SourceKey, ct);
            _diag?.Record($"Игрок {w.Name}@{srv.Name}", res.State, res.Message);
            LastSourceState = res.State; LastSourceMessage = res.Message;

            var state = await _repo.GetStateAsync(w.Id, ct);
            var obs = res.IsOk && res.Value is not null
                ? res.Value
                : new PresenceObservation(PresenceKind.Unknown, _clock.UtcNow, IsError: res.State != SourceState.NoData);
            if (res.IsOk) LastSuccessUtc = _clock.UtcNow;
            state.LastError = res.IsOk ? null : res.Message;

            var outcome = PresenceMonitor.Apply(state, obs with { ObservedAtUtc = _clock.UtcNow }, s.AbsenceConfirmations, s.AllowUntimestampedAbsence);

            var steamStatus = await GetSteamAsync(w, s, ct);
            var host = ServerKey.TryParse(srv.SourceKey, out var h, out var qp) ? h : srv.SourceKey; if (host == srv.SourceKey) qp = 0;
            var match = SteamMatch.Evaluate(steamStatus, host, qp);
            var level = SteamMatch.Effective(w.IdentityLevel, steamStatus);
            var indicator = PlayerIndicatorRules.Compute(level, outcome.State.Status, match);
            lock (_lock) _indicators[w.Id] = new PlayerIndicatorInfo(indicator, level, Describe(level, outcome.State.Status, match, indicator), outcome.State.Status);

            // События регистрируются в очереди ДО сохранения состояния: если приложение остановится между двумя записями, при следующей проверке то же событие получит тот же ключ
            // и будет распознано как уже зарегистрированное (без дубля), а не потеряно. Доставка идёт отдельно, после регистрации.
            groups.TryGetValue(w.GroupId ?? -1, out var g);
            foreach (var ev in outcome.Events)
            {
                // Вход/возвращение уведомляется только если включён у игрока (кнопка «Уведомления») и в его группе; выход — так же. Всё остальное — только история.
                var notify = ev.Kind == WatchEventKind.Join ? w.NotifyJoin && (g?.NotifyJoin ?? true)
                           : ev.Kind == WatchEventKind.Exit ? w.NotifyLeave && (g?.NotifyLeave ?? true) : false;
                var entry = notify ? BuildEntry(w, srv.Name, host, level, ev) : null;
                var isNew = await _outboxRepo.RegisterEventAsync(ev.EventKey, ev.AtUtc, entry, _clock.UtcNow, ct);
                if (!isNew) continue;
                await _repo.AddActivityAsync(w.Id, ev.AtUtc, ev.Kind == WatchEventKind.Join ? "join_confirmed" : "exit_confirmed",
                    ev.Kind == WatchEventKind.Exit ? $"Подтверждений отсутствия: {ev.Confirmations}" : "", ct);
            }
            await _repo.SaveStateAsync(outcome.State, ct);
        }

        // Доставка: новые события и повторы прежних (в том числе оставшиеся после перезапуска). Ошибка доставки не прерывает цикл и не теряет событие.
        try { await _outbox.ProcessDueAsync(ct); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { _diag?.Record("Очередь уведомлений", SourceState.Error, ex.GetType().Name + ": " + ex.Message); }
        try { await _outboxRepo.PruneAsync(_clock.UtcNow - TimeSpan.FromDays(14), ct); } catch (Exception) { }
        CycleCompleted?.Invoke();
    }

    private static OutboxEntry BuildEntry(WatchEntry w, string serverName, string host, IdentityLevel level, WatchEvent ev)
    {
        var unconfirmed = level == IdentityLevel.Unconfirmed;
        var note = unconfirmed ? "\n(совпадение по нику, личность не подтверждена)" : "";
        var steamLine = w.SteamId is null ? "" : $"\nSteamID: {w.SteamId}";
        if (ev.Kind == WatchEventKind.Join)
        {
            var chat = $"{w.Name} зашёл на {serverName}" + (unconfirmed ? " (по нику, не подтверждено)" : "");
            return new OutboxEntry("join", w.Id, $"{w.Name} зашёл на {serverName}", chat, $"{w.Name} зашёл на {serverName}{note}", $"{w.Name} зашёл на {serverName}",
                $"Игрок обнаружен на сервере в списке Steam Query (опрос периодический, список может быть неполным).\nДостоверность: {level.Ru()}" + steamLine, serverName, host, w.GroupId, $"join:{w.Id}");
        }
        var chatExit = $"{w.Name} покинул {serverName}" + (unconfirmed ? " (по нику, не подтверждено)" : "");
        return new OutboxEntry("exit", w.Id, $"{w.Name} покинул {serverName}", chatExit, $"{w.Name} покинул {serverName}{note}", $"{w.Name} покинул {serverName}",
            $"Игрок не обнаружен на сервере после {ev.Confirmations} успешных проверок (опрос Steam Query периодический и список может быть неполным, это не гарантия выхода).\n" +
            $"Последнее подтверждённое присутствие: {(ev.LastPresentUtc is null ? "неизвестно" : ev.LastPresentUtc.Value.ToLocalTime().ToString("g"))}\nДостоверность: {level.Ru()}" + steamLine,
            serverName, host, w.GroupId, $"exit:{w.Id}");
    }

    private async Task<SteamPlayerStatus?> GetSteamAsync(WatchEntry w, AppSettings s, CancellationToken ct)
    {
        if (_steam is null || w.SteamId is null || w.IdentityLevel == IdentityLevel.Unconfirmed) return null;
        var now = _clock.UtcNow;
        if (_steamCache.TryGetValue(w.Id, out var c) && now - c.At < TimeSpan.FromSeconds(Math.Max(30, s.SteamPollSeconds))) return c.Status;
        var r = await _steam.GetStatusAsync(w.SteamId, ct);
        _diag?.Record($"Steam {w.Name}", r.State, r.Message);
        var status = r.IsOk ? r.Value : null;               // при ошибке данные не «замораживаются»: устаревший статус не даёт зелёный/красный
        _steamCache[w.Id] = (status, now);
        if (status?.PersonaName is { Length: > 0 } nick && _directory is not null)
        { try { await _directory.RecordNameAsync(w.SteamId, nick, now, ct); } catch (Exception ex) { _diag?.Record("История ников", SourceState.Error, ex.GetType().Name); } }
        return status;
    }

    private static string Describe(IdentityLevel level, PresenceStatus status, SteamServerMatch steam, PlayerIndicator ind)
    {
        var basis = level switch
        {
            IdentityLevel.SteamConfirmed => "Steam сообщает сервер игрока",
            IdentityLevel.UserConfirmed => "ник связан вами со SteamID64; присутствие определяется по списку Steam Query",
            _ => "найден только по нику — личность не подтверждена"
        };
        var what = ind switch { PlayerIndicator.Present => "на сервере", PlayerIndicator.Absent => "подтверждённо отсутствует", _ => "статус неизвестен" };
        return $"{level.Ru()}: {what}. Основание: {basis}. Проверка списка: {status.Ru()}" + (steam == SteamServerMatch.Inconclusive ? "; данные Steam не позволяют однозначно связать игрока с этим сервером" : "") + ".";
    }

    public async Task RunLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try { await RunCycleAsync(ct); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { _diag?.Record("Мониторинг", SourceState.Error, ex.GetType().Name); }
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(30, _settings.Current.WatchPollSeconds)), ct);
            }
        }
        catch (OperationCanceledException) { }
    }
}
