using RustCompanion.Core.Models;
using RustCompanion.Core.Services;

namespace RustCompanion.Core.Forecast;

/// <summary>Внутренние разделы вкладки «Мониторинг».</summary>
public enum MonitoringSection { Overview, Timers, Monuments, GameEvents, Containers, Decay }

/// <summary>
/// Насколько известно время события.
/// Confirmed — время определено зафиксированной отметкой и неизменным правилом (ручной таймер, 15 минут контейнера); это не серверный таймер, источник отметки — пользователь.
/// Forecast — оценка по накопленным наблюдениям или расчёт. Waiting — объект отслеживается, но времени пока нет. Unavailable — оценить время нельзя.
/// </summary>
public enum EventCertainty { Confirmed, Forecast, Waiting, Unavailable }

/// <summary>Строка «Ближайших событий». Время (AtUtc) заполняется только когда оно известно из данных; выдуманных времён не бывает.</summary>
public sealed record UpcomingEvent(string Key, string Title, string TypeLabel, string? Server, EventCertainty Certainty,
    DateTimeOffset? AtUtc, DateTimeOffset? ToUtc, MonitoringSection Section, string Detail);

public static class UpcomingEvents
{
    public static string CertaintyRu(EventCertainty c) => c switch
    {
        EventCertainty.Confirmed => "Подтверждено", EventCertainty.Forecast => "Прогноз", EventCertainty.Waiting => "Ожидание", _ => "Недоступно"
    };

    public static string KindName(TrackerKind k) => k switch
    {
        TrackerKind.Monument => "РТ (лут)", TrackerKind.DeepSea => "Deep Sea", TrackerKind.PatrolHelicopter => "Патрульный вертолёт", _ => "Bradley APC"
    };

    /// <summary>Запущенный ручной таймер. Незапущенный — не событие (null).</summary>
    public static UpcomingEvent? FromTimer(TimerEntry t)
    {
        var due = TimerCalculator.DueAt(t);
        if (due is null) return null;
        return new UpcomingEvent($"timer:{t.Id}", $"{KindName(t.Kind)}: {t.Name}", "Ручной таймер", null, EventCertainty.Confirmed, due, null, MonitoringSection.Timers,
            "Отсчёт по вашей отметке и заданному интервалу — это не серверный таймер.");
    }

    public static string ForecastTitle(ObservedKind k) => k switch
    {
        ObservedKind.Chinook => "Чинук", ObservedKind.PatrolHelicopter => "Патрульный вертолёт", ObservedKind.Airdrop => "Аэрдроп",
        ObservedKind.BradleyAppeared => "Bradley: появление", ObservedKind.CargoShip => "Грузовой корабль", _ => k.ToString()
    };

    /// <summary>Прогноз по вашим отметкам. Без единого наблюдения события нет (null): нечего показывать.</summary>
    public static UpcomingEvent? FromForecast(ObservedKind kind, ForecastResult f, string? server) =>
        FromForecastCore($"forecast:{kind}:{server}", ForecastTitle(kind), "Прогноз по отметкам", MonitoringSection.GameEvents, f, server);

    /// <summary>Отслеживаемый РТ: респавн по интервалу между вашими нажатиями.</summary>
    public static UpcomingEvent? FromMonument(string monumentId, string name, ForecastResult f, string? server) =>
        FromForecastCore($"monument:{monumentId}:{server}", $"Респавн РТ: {name}", "Респавн РТ", MonitoringSection.Monuments, f, server);

    private static UpcomingEvent? FromForecastCore(string key, string title, string type, MonitoringSection section, ForecastResult f, string? server)
    {
        if (f.State == ForecastState.Ready && f.Next is { } next)
            return new UpcomingEvent(key, title, type, server, EventCertainty.Forecast, next, f.To, section,
                "Оценка по вашим наблюдениям, а не подтверждённый факт. " + (f.Confidence == ForecastConfidence.None ? "" : "Уверенность: " + f.ConfidenceText));
        if (f.State == ForecastState.Overdue)
            return new UpcomingEvent(key, title, type, server, EventCertainty.Waiting, null, null, section, "Ожидаемое окно прошло — нужна новая отметка.");
        if (f.State == ForecastState.Unavailable)
            return new UpcomingEvent(key, title, type, server, EventCertainty.Unavailable, null, null, section, f.Reason);
        if (f.Observations <= 0) return null;
        return new UpcomingEvent(key, title, type, server, EventCertainty.Waiting, null, null, section, f.Reason.Length > 0 ? f.Reason : "Недостаточно наблюдений для прогноза.");
    }

    /// <summary>Bradley после уничтожения: расчётное окно респавна. Отдельно от прогноза появления по отметкам.</summary>
    public static UpcomingEvent? FromBradleyAfterDestroy(BradleyStatus st, string? server) => st.Phase switch
    {
        BradleyPhase.Counting or BradleyPhase.InWindow when st.EarliestUtc is { } e =>
            new UpcomingEvent($"bradley-respawn:{server}", "Bradley: расчётный респавн", "После уничтожения", server, EventCertainty.Forecast, e, st.LatestUtc, MonitoringSection.GameEvents,
                st.Phase == BradleyPhase.InWindow ? "Расчётное окно идёт; появление не подтверждено." : "Расчётный отсчёт по заданному вами интервалу; появление не подтверждается."),
        BradleyPhase.IntervalNotSet =>
            new UpcomingEvent($"bradley-respawn:{server}", "Bradley: расчётный респавн", "После уничтожения", server, EventCertainty.Waiting, null, null, MonitoringSection.GameEvents,
                "Bradley отмечен уничтоженным, но интервал респавна для сервера не задан."),
        _ => null
    };

    /// <summary>Закрытый контейнер: 15 минут от вашей отметки. Давно открывшийся (больше 2 минут назад) уже не «ближайшее».</summary>
    public static UpcomingEvent? FromContainer(ContainerTimer t, string? server, DateTimeOffset now)
    {
        if (now - t.OpensAtUtc > TimeSpan.FromMinutes(2)) return null;
        return new UpcomingEvent($"container:{t.Id}", $"Контейнер: {t.Label}", "Закрытый контейнер", server, EventCertainty.Confirmed, t.OpensAtUtc, null, MonitoringSection.Containers,
            "15 минут от вашей отметки; предупреждение за минуту до открытия.");
    }

    /// <summary>Гниение: только расчётное время разрушения (оценка по введённым вами HP и параметрам).</summary>
    public static UpcomingEvent? FromDecay(DecayObject o, DecayResult r) =>
        r.State == DecayState.Estimate && r.EstimateUtc is { } at
            ? new UpcomingEvent($"decay:{o.Id}", $"Гниение: {o.Label} ({o.Element})", "Расчёт гниения", null, EventCertainty.Forecast, at, r.ToUtc, MonitoringSection.Decay,
                "Расчёт по введённым вами HP и настройкам гниения; сервер приложение не читает.")
            : null;

    /// <summary>События с известным временем — по возрастанию времени (наступившие, но не закрытые, — вверху), затем без времени: ожидание, недоступно.</summary>
    public static IReadOnlyList<UpcomingEvent> Sort(IEnumerable<UpcomingEvent> events) =>
        events.OrderBy(e => e.AtUtc is null ? 1 : 0)
              .ThenBy(e => e.AtUtc ?? DateTimeOffset.MaxValue)
              .ThenBy(e => e.Certainty == EventCertainty.Waiting ? 0 : 1)
              .ThenBy(e => e.Title, StringComparer.CurrentCulture).ToList();

    public static string Countdown(UpcomingEvent e, DateTimeOffset now)
    {
        if (e.AtUtc is not { } at) return "—";
        var d = at - now;
        if (d <= TimeSpan.Zero) return "время наступило";
        return d.TotalDays >= 1 ? $"{(int)d.TotalDays} д {d.Hours:D2}:{d.Minutes:D2}:{d.Seconds:D2}" : $"{(int)d.TotalHours:D2}:{d.Minutes:D2}:{d.Seconds:D2}";
    }
}
