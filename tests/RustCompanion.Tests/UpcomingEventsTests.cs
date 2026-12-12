using RustCompanion.Core.Forecast;
using RustCompanion.Core.Models;
using Xunit;

namespace RustCompanion.Tests;

public class UpcomingEventsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
    private static ForecastResult F(ForecastState s, int obs, DateTimeOffset? next = null, string reason = "", ForecastConfidence c = ForecastConfidence.Medium) =>
        new(s, obs, reason, obs > 0 ? Now.AddHours(-1) : null, next, next?.AddMinutes(-5), next?.AddMinutes(5), c, null, null);

    [Fact] public void Timer_OnlyRunningOnes_AreEvents()
    {
        Assert.Null(UpcomingEvents.FromTimer(new TimerEntry { Id = 1, Kind = TrackerKind.DeepSea, Name = "x", IntervalSeconds = 600 }));
        var e = UpcomingEvents.FromTimer(new TimerEntry { Id = 2, Kind = TrackerKind.PatrolHelicopter, Name = "Вертолёт", StartedAtUtc = Now, IntervalSeconds = 600 })!;
        Assert.Equal(Now.AddMinutes(10), e.AtUtc); Assert.Equal(EventCertainty.Confirmed, e.Certainty); Assert.Equal(MonitoringSection.Timers, e.Section); Assert.Null(e.Server);
    }

    [Fact] public void Forecast_ReadyHasTime_OthersDoNot_NothingIsInvented()
    {
        var ready = UpcomingEvents.FromForecast(ObservedKind.Chinook, F(ForecastState.Ready, 5, Now.AddMinutes(30)), "S1")!;
        Assert.Equal((EventCertainty.Forecast, Now.AddMinutes(30), "S1"), (ready.Certainty, ready.AtUtc, ready.Server));
        Assert.Contains("не подтверждённый факт", ready.Detail);

        var overdue = UpcomingEvents.FromForecast(ObservedKind.Chinook, F(ForecastState.Overdue, 5), "S1")!;
        Assert.Equal(EventCertainty.Waiting, overdue.Certainty); Assert.Null(overdue.AtUtc);
        var unavailable = UpcomingEvents.FromForecast(ObservedKind.Airdrop, F(ForecastState.Unavailable, 6, reason: "нерегулярные интервалы"), "S1")!;
        Assert.Equal((EventCertainty.Unavailable, "нерегулярные интервалы"), (unavailable.Certainty, unavailable.Detail)); Assert.Null(unavailable.AtUtc);
        var few = UpcomingEvents.FromForecast(ObservedKind.CargoShip, F(ForecastState.Insufficient, 1, reason: "нужно больше отметок"), "S1")!;
        Assert.Equal(EventCertainty.Waiting, few.Certainty); Assert.Null(few.AtUtc);
        Assert.Null(UpcomingEvents.FromForecast(ObservedKind.CargoShip, F(ForecastState.Insufficient, 0), "S1"));      // отметок нет — события нет
    }

    [Fact] public void BradleyAppearance_AndAfterDestroy_AreSeparateEvents()
    {
        var appear = UpcomingEvents.FromForecast(ObservedKind.BradleyAppeared, F(ForecastState.Ready, 4, Now.AddHours(1)), "S")!;
        var st = new BradleyStatus(BradleyPhase.Counting, Now.AddMinutes(-10), 1, 60, 70, Now.AddMinutes(50), Now.AddMinutes(60), "");
        var after = UpcomingEvents.FromBradleyAfterDestroy(st, "S")!;
        Assert.NotEqual(appear.Key, after.Key); Assert.Equal("Прогноз по отметкам", appear.TypeLabel); Assert.Equal("После уничтожения", after.TypeLabel);
        Assert.Equal(Now.AddMinutes(50), after.AtUtc); Assert.Equal(Now.AddMinutes(60), after.ToUtc);
        Assert.Contains("не подтверждается", after.Detail);
        Assert.Equal(EventCertainty.Waiting, UpcomingEvents.FromBradleyAfterDestroy(st with { Phase = BradleyPhase.IntervalNotSet, EarliestUtc = null, LatestUtc = null }, "S")!.Certainty);
        Assert.Null(UpcomingEvents.FromBradleyAfterDestroy(st with { Phase = BradleyPhase.WindowEnded }, "S"));
        Assert.Null(UpcomingEvents.FromBradleyAfterDestroy(st with { Phase = BradleyPhase.NoCycle }, "S"));
    }

    [Fact] public void Container_ShowsOpeningTime_AndDisappearsAfterwards()
    {
        var t = new ContainerTimer(1, "Лодка", null, Now);
        var e = UpcomingEvents.FromContainer(t, null, Now.AddMinutes(1))!;
        Assert.Equal(Now.AddMinutes(15), e.AtUtc); Assert.Equal(EventCertainty.Confirmed, e.Certainty);
        Assert.NotNull(UpcomingEvents.FromContainer(t, null, Now.AddMinutes(16)));
        Assert.Null(UpcomingEvents.FromContainer(t, null, Now.AddMinutes(18)));
    }

    [Fact] public void Decay_OnlyEstimatesAreEvents()
    {
        var o = new DecayObject { Id = 1, Label = "Стена", Element = "Стена" };
        Assert.Equal(Now.AddHours(2), UpcomingEvents.FromDecay(o, new DecayResult(DecayState.Estimate, Now.AddHours(2), Now.AddHours(1), Now.AddHours(3), null, 8, "", Array.Empty<string>()))!.AtUtc);
        foreach (var s in new[] { DecayState.Insufficient, DecayState.TimePassed, DecayState.Invalid, DecayState.Destroyed })
            Assert.Null(UpcomingEvents.FromDecay(o, new DecayResult(s, null, null, null, null, null, "", Array.Empty<string>())));
    }

    [Fact] public void Sort_TimedByTime_ThenWaiting_ThenUnavailable()
    {
        UpcomingEvent E(string k, EventCertainty c, DateTimeOffset? at) => new(k, k, "t", null, c, at, null, MonitoringSection.Timers, "");
        var sorted = UpcomingEvents.Sort(new[] { E("unavail", EventCertainty.Unavailable, null), E("late", EventCertainty.Forecast, Now.AddHours(3)), E("wait", EventCertainty.Waiting, null),
            E("soon", EventCertainty.Confirmed, Now.AddMinutes(5)), E("due", EventCertainty.Confirmed, Now.AddMinutes(-1)) }).Select(e => e.Key).ToArray();
        Assert.Equal(new[] { "due", "soon", "late", "wait", "unavail" }, sorted);
    }

    [Fact] public void Countdown_IsReal_OrDash()
    {
        UpcomingEvent E(DateTimeOffset? at) => new("k", "k", "t", null, EventCertainty.Forecast, at, null, MonitoringSection.Timers, "");
        Assert.Equal("00:01:05", UpcomingEvents.Countdown(E(Now.AddSeconds(65)), Now));
        Assert.Equal("2 д 01:00:00", UpcomingEvents.Countdown(E(Now.AddDays(2).AddHours(1)), Now));
        Assert.Equal("время наступило", UpcomingEvents.Countdown(E(Now), Now));
        Assert.Equal("—", UpcomingEvents.Countdown(E(null), Now));
        Assert.Equal(new[] { "Подтверждено", "Прогноз", "Ожидание", "Недоступно" }, Enum.GetValues<EventCertainty>().Select(UpcomingEvents.CertaintyRu).ToArray());
    }
}
