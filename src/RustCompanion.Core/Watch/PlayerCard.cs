using System.Globalization;
using RustCompanion.Core.Models;
using RustCompanion.Core.Net;

namespace RustCompanion.Core.Watch;

/// <summary>
/// Статус игрока в списке наблюдения. Цвет всегда сопровождается текстом.
/// OnServer — зелёный; OtherServer — жёлтый; Online — синий; остальные — серые.
/// </summary>
public enum WatchBadge { Unknown, NickOnly, NotOnServer, Offline, Online, OtherServer, OnServer }

public sealed record BadgeInfo(WatchBadge Kind, string Text, string Detail)
{
    public string Color => Kind switch
    {
        WatchBadge.OnServer => "#2FBF71",      // зелёный
        WatchBadge.OtherServer => "#E6B422",   // жёлтый
        WatchBadge.Online => "#3B82F6",        // синий
        _ => "#8A94A0"                         // серый
    };
}

public static class WatchBadgeRules
{
    /// <summary>
    /// Определяет статус по двум независимым источникам: Steam Web API (live) и списку игроков сервера Steam Query (a2s).
    /// Зелёный — «На сервере»: Steam сообщает отслеживаемый сервер, либо игрок найден в списке сервера (при подтверждённой личности).
    /// Жёлтый — «Другой сервер»: только если Steam сам сообщил другой сервер. Синий — «В сети»: игрок онлайн в Steam, но на отслеживаемом сервере не обнаружен.
    /// Совпадение только по нику никогда не даёт цветного статуса: ники не уникальны.
    /// </summary>
    public static BadgeInfo Compute(IdentityLevel level, LiveStatus? live, PresenceStatus a2s)
    {
        if (level == IdentityLevel.Unconfirmed)
            return new BadgeInfo(WatchBadge.NickOnly, "По нику", "Игрок найден только по нику, личность не подтверждена. Свяжите SteamID64 — тогда статус будет точным.");
        var p = live?.Presence ?? LivePresence.Unknown;
        if (p == LivePresence.OnServer) return new BadgeInfo(WatchBadge.OnServer, "На сервере", "Steam сообщает, что игрок играет на отслеживаемом сервере.");
        if (p == LivePresence.OtherServer) return new BadgeInfo(WatchBadge.OtherServer, "Другой сервер", "Steam сообщает, что игрок играет на другом сервере" + (live?.ReportedServer is { Length: > 0 } r ? $" ({r})." : "."));
        if (a2s == PresenceStatus.OnServer) return new BadgeInfo(WatchBadge.OnServer, "На сервере", "Игрок найден в списке игроков отслеживаемого сервера (Steam Query).");
        return p switch
        {
            LivePresence.InRustServerUnknown => new BadgeInfo(WatchBadge.Online, "В сети", "Игрок в Rust, но на отслеживаемом сервере не обнаружен; Steam не сообщает адрес его сервера."),
            LivePresence.OnlineGameHidden => new BadgeInfo(WatchBadge.Online, "В сети", "Игрок онлайн в Steam, сведения об игре скрыты; на отслеживаемом сервере не обнаружен."),
            LivePresence.NotInRust when live?.SteamOnline == true => new BadgeInfo(WatchBadge.Online, "В сети", "Игрок онлайн в Steam, но не в Rust; на отслеживаемом сервере не обнаружен."),
            LivePresence.NotInRust => new BadgeInfo(WatchBadge.Offline, "Не в сети", "Steam показывает игрока «не в сети»."),
            LivePresence.Hidden => new BadgeInfo(WatchBadge.Unknown, "Статус скрыт", live?.Detail is { Length: > 0 } hd ? hd : "Профиль или сведения об игре скрыты."),
            _ when a2s == PresenceStatus.ExitConfirmed => new BadgeInfo(WatchBadge.NotOnServer, "Не на сервере", "На отслеживаемом сервере не обнаружен (подтверждено несколькими проверками); данные Steam недоступны."),
            _ => new BadgeInfo(WatchBadge.Unknown, "Нет данных", live?.Detail is { Length: > 0 } d ? d : "Данные о статусе игрока ещё не получены.")
        };
    }
}

public enum CurrentServerKind { OnTracked, OnOther, Unknown }

/// <summary>Где игрок играет сейчас. Только подтверждённые Steam данные; последний посещённый сервер здесь никогда не используется.</summary>
public sealed record CurrentServerInfo(CurrentServerKind Kind, string Text, string Detail, string? Address);

public static class CurrentServerResolver
{
    public static CurrentServerInfo Resolve(LiveStatus? live, string trackedServerName, IReadOnlyList<KnownServer>? known = null)
    {
        switch (live?.Presence)
        {
            case LivePresence.OnServer:
                return new CurrentServerInfo(CurrentServerKind.OnTracked, $"На отслеживаемом сервере: {trackedServerName}", "Подтверждено Steam (адрес игрового сервера совпал).", live.ReportedServer);
            case LivePresence.OtherServer:
            {
                var addr = live.ReportedServer;
                var name = addr is null ? null : NameFor(addr, known);
                return new CurrentServerInfo(CurrentServerKind.OnOther, "На другом сервере: " + (name ?? addr ?? "адрес не указан"), "Подтверждено Steam: игрок играет не на отслеживаемом сервере.", addr);
            }
            case LivePresence.InRustServerUnknown:
                return new CurrentServerInfo(CurrentServerKind.Unknown, "Текущий сервер неизвестен", "Steam сообщает, что игрок в Rust, но не передаёт адрес сервера (скрыт настройками приватности или игрок в главном меню).", null);
            case null:
                return new CurrentServerInfo(CurrentServerKind.Unknown, "Текущий сервер неизвестен", "Данные Steam ещё не получены.", null);
            default:
                return new CurrentServerInfo(CurrentServerKind.Unknown, "Текущий сервер неизвестен", live.Detail.Length > 0 ? live.Detail : "Steam не сообщает, на каком сервере сейчас игрок.", null);
        }
    }

    /// <summary>Название сервера из собственной базы по адресу Steam («ip:игровой порт»). Имя берётся только при однозначном совпадении по IP — иначе показывается адрес.</summary>
    public static string? NameFor(string reportedAddress, IReadOnlyList<KnownServer>? known)
    {
        if (known is null || known.Count == 0) return null;
        var colon = reportedAddress.LastIndexOf(':');
        var ip = colon > 0 ? reportedAddress[..colon] : reportedAddress;
        var matches = known.Where(k => string.Equals(k.Host, ip, StringComparison.OrdinalIgnoreCase)).ToList();
        return matches.Count == 1 ? matches[0].Name : null;
    }
}

public enum DetailsState { Ok, NoSteamId, NoKey, PrivateProfile, NoStats, Error }

/// <summary>Расширенные сведения об игроке (Steam). 7-дневной статистики у Steam нет, поэтому её здесь нет вовсе — она не вычисляется из 14-дневной.</summary>
public sealed record PlayerDetails(DetailsState State, string Message, RustPlaytime? Playtime = null, DateTimeOffset? LastLogoffUtc = null,
    DateTimeOffset? AccountCreatedUtc = null, string? CountryCode = null, DateTimeOffset? LoadedAtUtc = null);

public sealed class PlayerDetailsService
{
    public static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);
    private readonly ISteamStatusSource _steam; private readonly IClock _clock;
    private readonly Dictionary<string, PlayerDetails> _cache = new(); private readonly object _lock = new();
    public PlayerDetailsService(ISteamStatusSource steam, IClock clock) { _steam = steam; _clock = clock; }

    public async Task<PlayerDetails> LoadAsync(string? steamId, bool force, CancellationToken ct)
    {
        if (!SteamClient.IsValidSteamId64(steamId))
            return new PlayerDetails(DetailsState.NoSteamId, "У игрока нет SteamID64 — данные Steam недоступны. Свяжите SteamID64 с ником.");
        lock (_lock)
            if (!force && _cache.TryGetValue(steamId!, out var c) && c.LoadedAtUtc is { } at && _clock.UtcNow - at < CacheTtl) return c;
        var d = await FetchAsync(steamId!, ct);
        if (d.State is not (DetailsState.Error)) lock (_lock) _cache[steamId!] = d;   // ошибки не кэшируются: следующее нажатие повторит запрос
        return d;
    }

    private async Task<PlayerDetails> FetchAsync(string steamId, CancellationToken ct)
    {
        var now = _clock.UtcNow;
        var prof = await _steam.GetStatusAsync(steamId, ct);
        if (prof.State == SourceState.NotConfigured) return new PlayerDetails(DetailsState.NoKey, "Нужен ключ Steam Web API: без него Steam не отдаёт часы и активность (Настройки → Подключения).");
        if (!prof.IsOk || prof.Value is null)
            return new PlayerDetails(DetailsState.Error, prof.State == SourceState.NoData ? "Steam не вернул данных по этому профилю." : "Не удалось получить данные Steam: " + prof.Message);
        var p = prof.Value;
        if (!p.ProfilePublic)
            return new PlayerDetails(DetailsState.PrivateProfile, "Профиль закрыт: Steam не отдаёт часы в игре и активность. Игрок может открыть профиль и «Сведения об играх» в настройках приватности Steam.",
                null, null, null, null, now);
        var pt = await _steam.GetRustPlaytimeAsync(steamId, ct);
        if (pt.IsOk && pt.Value is not null)
            return new PlayerDetails(DetailsState.Ok, "", pt.Value, p.LastLogoffUtc, p.AccountCreatedUtc, p.CountryCode, now);
        if (pt.State is SourceState.NoData or SourceState.AccessDenied)
            return new PlayerDetails(DetailsState.NoStats, "Steam не отдал время в Rust: сведения об играх скрыты настройками приватности или Rust нет в библиотеке.", null, p.LastLogoffUtc, p.AccountCreatedUtc, p.CountryCode, now);
        return new PlayerDetails(DetailsState.Error, "Не удалось получить время в игре: " + pt.Message);
    }
}

/// <summary>Строки раскрытой карточки: подпись и значение. Недоступное показывается как недоступное, а не как ноль.</summary>
public static class PlayerDetailsText
{
    public static string Hours(int minutes) => (minutes / 60.0).ToString("0.#", CultureInfo.InvariantCulture) + " ч";

    public static IReadOnlyList<(string Label, string Value)> Lines(PlayerDetails d, DateTimeOffset nowUtc, TimeZoneInfo? tz = null)
    {
        tz ??= TimeZoneInfo.Local;
        string Local(DateTimeOffset t) => TimeZoneInfo.ConvertTime(t, tz).ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture);
        var l = new List<(string, string)>();
        if (d.Playtime is { } p)
        {
            l.Add(("Всего часов в Rust", Hours(p.TotalMinutes)));
            l.Add(("За последние 14 дней", p.Last14DaysMinutes is { } m ? (m == 0 ? "0 ч (Steam не показал игру за 14 дней)" : Hours(m)) : "нет данных"));
            l.Add(("За последние 7 дней", "недоступно: Steam отдаёт только «за 14 дней» и «всего»"));
            l.Add(("Последний запуск Rust", p.LastPlayedUtc is { } lp ? Local(lp) : "Steam не сообщил"));
        }
        else
        {
            l.Add(("Всего часов в Rust", "недоступно"));
            l.Add(("За последние 14 дней", "недоступно"));
            l.Add(("За последние 7 дней", "недоступно: Steam отдаёт только «за 14 дней» и «всего»"));
        }
        if (d.LastLogoffUtc is { } lo) l.Add(("Последний выход из Steam", Local(lo)));
        if (d.AccountCreatedUtc is { } ac) l.Add(("Аккаунт создан", Local(ac)));
        if (!string.IsNullOrEmpty(d.CountryCode)) l.Add(("Страна в профиле", d.CountryCode!));
        return l;
    }
}
