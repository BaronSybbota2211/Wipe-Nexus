using RustCompanion.Core.Models;
using RustCompanion.Core.Notifications;

namespace RustCompanion.Core.Services;

/// <summary>Важность пункта: Required — без него базовые функции не работают; Recommended — открывает заметные возможности; Optional — по желанию.</summary>
public enum SetupImportance { Required, Recommended, Optional }

/// <summary>Done — готово; Missing — не настроено; Warning — настроено, но сейчас не работает или выключено.</summary>
public enum SetupState { Done, Missing, Warning }

/// <summary>Что нужно настроить, простым языком: зачем, что от этого зависит и что произойдёт, если не настроено. Target — куда перейти (раздел настроек или вкладка).</summary>
public sealed record SetupItem(string Id, string Title, SetupImportance Importance, SetupState State, string StatusText, string Why, string IfMissing, string Target);

/// <summary>Снимок состояния приложения для проверки готовности. Собирается из настроек, хранилища секретов и существующих сервисов; секреты сюда не попадают — только факт «задан».</summary>
public sealed record SetupSnapshot(
    bool SteamKeySet, bool RustMapsKeySet, int ServersCount, int WatchedPlayers, int WatchedWithoutSteamId,
    bool RustPlusPaired, bool RustPlusConnected, bool ServerPollingEnabled, bool SteamPollingEnabled,
    bool OverlayEnabled, int PlayerJoinChannel, int PlayerExitChannel);

public sealed record WizardStep(string Id, string Title, string Intro, string? ItemId, bool Skippable);

public static class SetupChecklist
{
    public static IReadOnlyList<SetupItem> Evaluate(SetupSnapshot s)
    {
        var l = new List<SetupItem>();

        l.Add(new SetupItem("steam-key", "Ключ Steam Web API", s.WatchedPlayers > 0 ? SetupImportance.Required : SetupImportance.Recommended,
            s.SteamKeySet ? SetupState.Done : SetupState.Missing, s.SteamKeySet ? "Задан" : "Не задан",
            "Позволяет добавлять игроков по ссылке на профиль Steam и получать их аватар, ник, статус в сети, часы в Rust и сервер, на котором они играют сейчас. Ключ бесплатный (steamcommunity.com/dev/apikey).",
            "Без ключа не работают добавление игрока по профилю Steam, аватарки, часы, «текущий сервер» и быстрые статусы. Поиск серверов, список игроков сервера, таймеры и прогнозы работают без ключа.",
            "connections"));

        l.Add(new SetupItem("server", "Сервер для наблюдения", SetupImportance.Required,
            s.ServersCount > 0 ? SetupState.Done : SetupState.Missing, s.ServersCount > 0 ? $"Добавлено серверов: {s.ServersCount}" : "Нет серверов",
            "Сервер, за которым вы следите: приложение опрашивает его список игроков (Steam Query) и строит по нему прогнозы событий.",
            "Без сервера нечего наблюдать: вкладка «Наблюдение» пуста, прогнозы и отметки событий привязаны к серверу.",
            "tab:Поиск сервера"));

        l.Add(new SetupItem("server-polling", "Опрос серверов", SetupImportance.Required,
            s.ServerPollingEnabled ? SetupState.Done : SetupState.Warning, s.ServerPollingEnabled ? "Включён" : "Выключен",
            "Регулярно спрашивает у серверов число и список игроков.",
            "Пока выключен, списки игроков и присутствие наблюдаемых игроков на сервере не обновляются.", "discovery"));

        l.Add(new SetupItem("steam-polling", "Опрос Steam", SetupImportance.Recommended,
            s.SteamPollingEnabled ? SetupState.Done : SetupState.Warning, s.SteamPollingEnabled ? "Включён" : "Выключен",
            "Регулярно спрашивает Steam о статусе наблюдаемых игроков.",
            "Пока выключен, статусы «В сети» и «Другой сервер» не обновляются.", "watching"));

        var noSteam = s.WatchedWithoutSteamId;
        l.Add(new SetupItem("watch", "Наблюдаемые игроки", SetupImportance.Recommended,
            s.WatchedPlayers == 0 ? SetupState.Missing : noSteam > 0 ? SetupState.Warning : SetupState.Done,
            s.WatchedPlayers == 0 ? "Никого не наблюдаете" : noSteam > 0 ? $"Игроков: {s.WatchedPlayers}, без SteamID64: {noSteam}" : $"Игроков: {s.WatchedPlayers}",
            "Игроки, о входе и выходе которых вы хотите знать. Лучше добавлять по профилю Steam: тогда личность подтверждена.",
            noSteam > 0 ? "У игроков без SteamID64 статус определяется только по нику, а ники в Rust не уникальны: цветные статусы для них не показываются." : "Без наблюдаемых игроков уведомления о входе и выходе приходить не будут.",
            "tab:Наблюдение"));

        var rpState = !s.RustPlusPaired ? SetupState.Missing : s.RustPlusConnected ? SetupState.Done : SetupState.Warning;
        l.Add(new SetupItem("rustplus", "Rust+", SetupImportance.Recommended, rpState,
            !s.RustPlusPaired ? "Не сопряжён" : s.RustPlusConnected ? "Подключён" : "Сопряжён, соединения нет",
            "Связь с игрой: команда, умные устройства и отправка уведомлений в Team Chat.",
            "Без Rust+ сообщения в Team Chat не отправляются, а устройства недоступны; остальное (Overlay, таймеры, наблюдение) работает.", "tab:Rust+"));

        var wantsChat = IsChat(s.PlayerJoinChannel) || IsChat(s.PlayerExitChannel);
        var wantsOverlay = IsOverlay(s.PlayerJoinChannel) || IsOverlay(s.PlayerExitChannel);
        var anyChannel = wantsChat || wantsOverlay;
        var chatOk = wantsChat && s.RustPlusConnected; var overlayOk = wantsOverlay && s.OverlayEnabled;
        string? problem = !anyChannel ? "Уведомления о входе и выходе игроков отключены в настройках каналов."
            : !chatOk && !overlayOk
                ? (wantsChat && wantsOverlay ? "Выбраны Team Chat и Overlay, но соединения Rust+ нет и Overlay выключен: доставить некуда."
                   : wantsChat ? "Выбран Team Chat, но соединения Rust+ нет: сообщения не уйдут."
                   : "Выбран Overlay, но он выключен в настройках.")
            : null;
        l.Add(new SetupItem("notify-channels", "Куда приходят уведомления об игроках", SetupImportance.Recommended,
            problem is null ? SetupState.Done : SetupState.Warning, problem ?? "Настроено",
            "Выбирает, где вы узнаете о входе и выходе наблюдаемых игроков: плашка поверх игры (Overlay), сообщение в Team Chat Rust+ или оба способа.",
            "Если канал недоступен, событие не теряется: приложение повторяет отправку, но показать его будет некуда, пока канал не заработает.", "notifications"));

        l.Add(new SetupItem("overlay", "Overlay поверх игры", SetupImportance.Optional,
            s.OverlayEnabled ? SetupState.Done : SetupState.Warning, s.OverlayEnabled ? "Включён" : "Выключен",
            "Плашки уведомлений поверх окна игры (Rust должен работать в режиме «Окно без рамки» или «Окно»).",
            "Без Overlay уведомления можно получать в Team Chat Rust+ или как уведомления Windows.", "overlay"));

        l.Add(new SetupItem("rustmaps", "Ключ RustMaps API", SetupImportance.Optional, s.RustMapsKeySet ? SetupState.Done : SetupState.Missing, s.RustMapsKeySet ? "Задан" : "Не задан",
            "Нужен только для данных и слоёв карт RustMaps (монументы, ресурсы, зоны): приложение запрашивает их через API RustMaps.",
            "Без ключа карта сервера и интерактивный просмотр на сайте RustMaps всё равно открываются, но данные и слои из приложения недоступны. Остальное работает.", "connections"));
        return l;
    }

    private static bool IsChat(int ch) => NotifyChannelExt.FromInt(ch).WantsChat();
    private static bool IsOverlay(int ch) => NotifyChannelExt.FromInt(ch).WantsOverlay();

    /// <summary>Готово ли для базовой работы: нет не настроенных обязательных пунктов.</summary>
    public static bool BasicsReady(IReadOnlyList<SetupItem> items) => !items.Any(i => i.Importance == SetupImportance.Required && i.State != SetupState.Done);

    public static (int Done, int Total, int Problems) Summary(IReadOnlyList<SetupItem> items) =>
        (items.Count(i => i.State == SetupState.Done), items.Count, items.Count(i => i.Importance != SetupImportance.Optional && i.State != SetupState.Done));

    /// <summary>Совсем пустая установка (первый запуск): ничего не настроено и нет данных. Только тогда мастер открывается сам.</summary>
    public static bool IsFreshInstall(SetupSnapshot s) => !s.SteamKeySet && s.ServersCount == 0 && s.WatchedPlayers == 0 && !s.RustPlusPaired;

    public static readonly IReadOnlyList<WizardStep> Wizard = new WizardStep[]
    {
        new("welcome", "Добро пожаловать", "Wipe Nexus помогает следить за серверами и игроками, считать события и получать уведомления. Мастер проведёт по нескольким шагам; любой из них можно пропустить и вернуться позже.", null, false),
        new("steam-key", "Ключ Steam Web API", "Нужен для аватарок, часов в Rust и точных статусов игроков. Бесплатный: создайте ключ на странице Steam и вставьте сюда.", "steam-key", true),
        new("server", "Сервер", "Добавьте сервер на вкладке «Поиск сервера»: найдите его по названию и отметьте для отслеживания.", "server", true),
        new("watch", "Игрок для наблюдения", "На вкладке «Наблюдение» вставьте ссылку на профиль Steam игрока — приложение само подтянет ник и аватар.", "watch", true),
        new("rustplus", "Rust+", "Сопряжение с игрой нужно для Team Chat и устройств. Если пока не нужно — пропустите.", "rustplus", true),
        new("rustmaps", "Ключ RustMaps (необязательно)", "Нужен только для данных и слоёв карт RustMaps в окне карты. Без него карты и просмотр на сайте всё равно открываются — шаг можно пропустить.", "rustmaps", true),
        new("notify-channels", "Уведомления", "Выберите, где получать сообщения о входе и выходе игроков, и проверьте тестовой плашкой.", "notify-channels", true),
        new("finish", "Готово", "Ниже сводка: что настроено, а что стоит доделать. Вернуться к мастеру можно из «Настроек» в любой момент.", null, false),
    };

    /// <summary>Шаг считается выполненным, если связанный пункт готов (шаги без пункта — информационные).</summary>
    public static bool IsStepDone(WizardStep step, IReadOnlyList<SetupItem> items) =>
        step.ItemId is null || items.FirstOrDefault(i => i.Id == step.ItemId)?.State == SetupState.Done;
}

/// <summary>Каталог данных пользователя (%LOCALAPPDATA%\RustCompanion\companion.db) существовал до этого запуска. Определяется при старте, до создания базы.</summary>
public sealed record FirstRunInfo(bool DataExistedBeforeStart);

public sealed record WizardDecision(bool AutoOpen, bool MarkPending);

/// <summary>
/// Когда мастер открывается сам.
/// 1) Мастер завершён (Seen) — никогда. 2) Был показан, но не завершён (Pending) — снова при каждом запуске, пока его не завершат.
/// 3) Новый каталог данных и пустая установка — один раз, с отметкой Pending (но НЕ Seen). 4) Всё остальное (обновление, переустановка поверх данных) — не открывается.
/// Необязательные подключения на решение не влияют. Ручной запуск из настроек доступен всегда.
/// </summary>
public static class SetupWizardPolicy
{
    public static WizardDecision Decide(bool wizardSeen, bool wizardPending, FirstRunInfo firstRun, SetupSnapshot snapshot)
    {
        if (wizardSeen) return new WizardDecision(false, false);
        if (wizardPending) return new WizardDecision(true, false);
        if (!firstRun.DataExistedBeforeStart && SetupChecklist.IsFreshInstall(snapshot)) return new WizardDecision(true, true);
        return new WizardDecision(false, false);
    }
}

/// <summary>Изменения настроек при жизненном цикле мастера (чистые функции — проверяются тестами; сохранение выполняет вызывающий код).</summary>
public static class SetupWizardLifecycle
{
    /// <summary>Мастер автоматически показан: помечаем «не завершён». Seen не трогаем — переход по шагам и закрытие окна его тоже не меняют.</summary>
    public static void AutoOpened(AppSettings s) { if (!s.SetupWizardSeen) s.SetupWizardPending = true; }

    /// <summary>Явное «Завершить» на последнем шаге: единственное место, где выставляется Seen.</summary>
    public static void Finished(AppSettings s) { s.SetupWizardSeen = true; s.SetupWizardPending = false; }
}

public enum ConnectionKind { SteamApi, RustPlus, RustMaps }

/// <summary>Итоговое состояние подключения: настроено / частично настроено / отсутствует / внешний сервис недоступен.</summary>
public enum ConnectionStatus { Configured, Partial, Missing, Unavailable }

/// <summary>Результат проверки ключа реальным запросом: NotChecked — ещё не проверялся; Accepted — принят; Rejected — отклонён; ServiceUnavailable — сервис не ответил или лимит.</summary>
public enum CheckOutcome { NotChecked, Accepted, Rejected, ServiceUnavailable }

public sealed record ConnectionState(ConnectionKind Kind, string Title, ConnectionStatus Status, string StatusText, string Detail, bool Optional)
{
    public string Color => Status switch { ConnectionStatus.Configured => "#3FB950", ConnectionStatus.Partial => "#D9A441", ConnectionStatus.Unavailable => "#6FA8DC", _ => "#8A94A0" };
}

public static class ConnectionStatuses
{
    public static CheckOutcome FromSteam(SourceState s) => s switch
    {
        SourceState.Ok => CheckOutcome.Accepted,
        SourceState.AccessDenied => CheckOutcome.Rejected,
        SourceState.NotConfigured => CheckOutcome.NotChecked,
        _ => CheckOutcome.ServiceUnavailable
    };

    public static CheckOutcome FromRustMaps(RustPlus.RustMapsStatus s) => s switch
    {
        RustPlus.RustMapsStatus.Ok => CheckOutcome.Accepted,   // 200: ключ действительно сработал. 404 (NotGenerated) о ключе ничего не говорит — считаем «не проверен»
        RustPlus.RustMapsStatus.BadKey => CheckOutcome.Rejected,
        RustPlus.RustMapsStatus.NoKey or RustPlus.RustMapsStatus.NotGenerated => CheckOutcome.NotChecked,
        _ => CheckOutcome.ServiceUnavailable
    };

    public static IReadOnlyList<ConnectionState> Evaluate(SetupSnapshot s, CheckOutcome steam, CheckOutcome rustMaps)
    {
        var l = new List<ConnectionState>();

        var (ss, st, sd) = !s.SteamKeySet
            ? (ConnectionStatus.Missing, "Отсутствует: ключ не задан", "Поиск серверов без ключа работает (через мастер-сервер Steam). Без ключа недоступны профили игроков, аватарки, часы в Rust и текущий сервер.")
            : steam switch
            {
                CheckOutcome.Accepted => (ConnectionStatus.Configured, "Настроено: Steam принял ключ", "Профили, аватарки, часы и статусы игроков доступны."),
                CheckOutcome.Rejected => (ConnectionStatus.Partial, "Частично: Steam отклонил ключ", "Проверьте, что ключ скопирован целиком, без пробелов."),
                CheckOutcome.ServiceUnavailable => (ConnectionStatus.Unavailable, "Внешний сервис недоступен", "Steam не ответил. Ключ сохранён — повторите проверку позже."),
                _ => (ConnectionStatus.Partial, "Частично: ключ задан, но не проверен", "Нажмите «Проверить подключения» или проверьте ключ в мастере.")
            };
        l.Add(new ConnectionState(ConnectionKind.SteamApi, "Steam Web API", ss, st, sd, false));

        var (rs, rt, rd) = !s.RustPlusPaired
            ? (ConnectionStatus.Missing, "Отсутствует: сервер не сопряжён", "Без Rust+ не работают Team Chat и умные устройства. Overlay и остальное работают.")
            : s.RustPlusConnected
                ? (ConnectionStatus.Configured, "Настроено: подключено", "Team Chat и устройства доступны.")
                : (ConnectionStatus.Partial, "Частично: сопряжён, соединения нет", "Сервер сопряжён, но сейчас нет активного соединения (сервер выключен или вы вышли из игры).");
        l.Add(new ConnectionState(ConnectionKind.RustPlus, "Rust+", rs, rt, rd, false));

        var (ms, mt, md) = !s.RustMapsKeySet
            ? (ConnectionStatus.Missing, "Отсутствует (необязательно)", "Карты и просмотр на сайте RustMaps открываются; данные и слои из приложения недоступны.")
            : rustMaps switch
            {
                CheckOutcome.Accepted => (ConnectionStatus.Configured, "Настроено: последний запрос карты успешен", "Данные и слои карт доступны."),
                CheckOutcome.Rejected => (ConnectionStatus.Partial, "Частично: RustMaps отклонил ключ", "Проверьте ключ на rustmaps.com/dashboard."),
                CheckOutcome.ServiceUnavailable => (ConnectionStatus.Unavailable, "Внешний сервис недоступен", "RustMaps не ответил или превышен лимит запросов. Повторите позже."),
                _ => (ConnectionStatus.Partial, "Ключ сохранён, ещё не использовался", "Отдельной проверки ключа у RustMaps нет: статус обновится после первого реального запроса данных карты (окно карты).")
            };
        l.Add(new ConnectionState(ConnectionKind.RustMaps, "RustMaps API", ms, mt, md, true));
        return l;
    }
}
