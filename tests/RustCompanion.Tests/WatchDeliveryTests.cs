using RustCompanion.Core;
using RustCompanion.Core.Data;
using RustCompanion.Core.Models;
using RustCompanion.Core.Net;
using RustCompanion.Core.Notifications;
using RustCompanion.Core.Watch;
using Xunit;

namespace RustCompanion.Tests;

/// <summary>Надёжная доставка уведомлений наблюдения: очередь с повторами, независимые каналы, защита от дублей и от потери события при ошибках.</summary>
public class WatchDeliveryTests
{
    private sealed class ScriptedGame : IGameNotifier
    {
        public List<GameNotification> Calls = new();
        public Func<GameNotification, int, GameNotifyResult> Script = (n, i) => Ok;
        public static readonly GameNotifyResult Ok = new(NotifyChannel.Both, new DeliveryOutcome(true, true, "чат"), new DeliveryOutcome(true, true, "оверлей"));
        public static GameNotifyResult ChatDown() => new(NotifyChannel.Both, new DeliveryOutcome(true, false, "нет соединения Rust+", DeliveryFailure.Unavailable), new DeliveryOutcome(true, true, "оверлей"));
        public Task<GameNotifyResult> NotifyAsync(GameNotification n, CancellationToken ct = default) { Calls.Add(n); return Task.FromResult(Script(n, Calls.Count)); }
    }

    private sealed class Spy : INotificationChannel
    {
        public int Calls; public Func<int, SourceResult<bool>> Reply = _ => SourceResult<bool>.Ok(true); public string Name { get; init; } = "spy";
        public bool IsEnabled(AppSettings s, NotifyKind k) => true;
        public Task<SourceResult<bool>> SendAsync(string t, string x, CancellationToken ct) { Calls++; return Task.FromResult(Reply(Calls)); }
    }

    private static MonitoringService Mon(Env e, IGameNotifier? game, params INotificationChannel[] channels) =>
        new(e.Db, e.Repo, e.Bm, new NotificationDispatcher(e.Windows, channels, e.Settings, e.Clock), e.Settings, e.Clock, null, null, game);

    private static async Task<Env> ExitReadyAsync(bool notifyJoin = false)
    {
        var e = new Env(); await e.SeedAsync();
        await e.Repo.SetNotifyAsync(e.WatchId, notifyJoin, true);
        return e;
    }

    private static async Task BringToExitAsync(Env e, MonitoringService mon)
    {
        e.Bm.Next = () => Env.P(PresenceKind.Present); await mon.RunCycleAsync(default);
        e.Bm.Next = () => Env.P(PresenceKind.Absent); for (var i = 0; i < 3; i++) await mon.RunCycleAsync(default);
    }

    [Fact] public async Task ChatUnavailable_IsRetried_OnlyForThatChannel_UntilDelivered()
    {
        var e = await ExitReadyAsync(); var game = new ScriptedGame();
        game.Script = (n, i) => i == 1 ? ScriptedGame.ChatDown() : new GameNotifyResult(NotifyChannel.TeamChat, new DeliveryOutcome(true, true, "чат"), DeliveryOutcome.NotRequested);
        var mon = Mon(e, game);
        await BringToExitAsync(e, mon);
        Assert.Single(game.Calls);                                                    // первая попытка: чат недоступен, оверлей показан
        var j = Assert.Single(await mon.DeliveryJournalAsync());
        Assert.Equal("pending", j.Status);
        Assert.Contains("канал недоступен, повтор позже", OutboxJournal.Line(j));

        await mon.RunCycleAsync(default);                                             // пауза ещё не прошла — повтора нет
        Assert.Single(game.Calls);
        e.Clock.Advance(TimeSpan.FromSeconds(31)); await mon.RunCycleAsync(default);
        Assert.Equal(2, game.Calls.Count);
        Assert.Equal((int)NotifyChannel.TeamChat, game.Calls[1].ChannelOverride);    // оверлей повторно НЕ показывается
        Assert.Equal("done", Assert.Single(await mon.DeliveryJournalAsync()).Status);
        e.Clock.Advance(TimeSpan.FromMinutes(20)); await mon.RunCycleAsync(default);
        Assert.Equal(2, game.Calls.Count);                                            // доставленное больше не отправляется
    }

    [Fact] public async Task ExceptionInGameChannel_DoesNotLoseEvent_AndDoesNotAbortTheCycle()
    {
        var e = await ExitReadyAsync(); var game = new ScriptedGame(); var throwFirst = true;
        game.Script = (n, i) => { if (throwFirst) { throwFirst = false; throw new InvalidOperationException("boom"); } return ScriptedGame.Ok; };
        var mon = Mon(e, game);
        await BringToExitAsync(e, mon);                                               // исключение не вышло из RunCycleAsync
        Assert.Equal("pending", Assert.Single(await mon.DeliveryJournalAsync()).Status);
        e.Clock.Advance(TimeSpan.FromSeconds(31)); await mon.RunCycleAsync(default);
        Assert.Equal(2, game.Calls.Count);
        Assert.Equal("done", Assert.Single(await mon.DeliveryJournalAsync()).Status);
    }

    [Fact] public async Task OneBrokenPlayerDelivery_DoesNotBlockAnotherPlayer()
    {
        var e = await ExitReadyAsync(); var w2 = await e.Repo.AddWatchAsync(e.ServerId, "k2", "76561198000000001", "Other");
        await e.Repo.SetNotifyAsync(w2, false, true);
        var game = new ScriptedGame(); game.Script = (n, i) => n.ChatText.StartsWith("Enemy") ? throw new InvalidOperationException("boom") : ScriptedGame.Ok;
        var mon = Mon(e, game);
        await BringToExitAsync(e, mon);
        var rows = await mon.DeliveryJournalAsync();
        Assert.Equal(2, rows.Count);
        Assert.Equal("done", rows.Single(r => r.Title.StartsWith("Other")).Status);
        Assert.Equal("pending", rows.Single(r => r.Title.StartsWith("Enemy")).Status);
    }

    [Fact] public async Task DisabledChannel_IsFinal_NoEndlessRetries()
    {
        var e = await ExitReadyAsync(); var game = new ScriptedGame(); e.Windows.Choice = DeliveryChoice.Off;   // другие каналы выключены: доставлять некуда
        game.Script = (n, i) => new GameNotifyResult(NotifyChannel.Overlay, DeliveryOutcome.NotRequested, new DeliveryOutcome(true, false, "оверлей выключен", DeliveryFailure.Disabled));
        var mon = Mon(e, game);
        await BringToExitAsync(e, mon);
        var j = Assert.Single(await mon.DeliveryJournalAsync());
        Assert.Equal("failed", j.Status); Assert.Contains("канал недоступен", OutboxJournal.Line(j));
        e.Clock.Advance(TimeSpan.FromMinutes(5)); await mon.RunCycleAsync(default);
        Assert.Single(game.Calls);
    }

    [Fact] public async Task Expired_Event_IsMarkedFailed_AndNotRetriedForever()
    {
        var e = await ExitReadyAsync(); var game = new ScriptedGame(); game.Script = (n, i) => ScriptedGame.ChatDown();
        var mon = Mon(e, game);
        await BringToExitAsync(e, mon);
        e.Clock.Advance(OutboxPolicy.Ttl + TimeSpan.FromMinutes(1)); await mon.RunCycleAsync(default);
        var j = Assert.Single(await mon.DeliveryJournalAsync());
        Assert.Equal("failed", j.Status);
        var calls = game.Calls.Count;
        e.Clock.Advance(TimeSpan.FromHours(1)); await mon.RunCycleAsync(default);
        Assert.Equal(calls, game.Calls.Count);
    }

    [Fact] public async Task PendingDelivery_SurvivesApplicationRestart()
    {
        var e = await ExitReadyAsync(); var game = new ScriptedGame(); var failing = true;
        game.Script = (n, i) => failing ? ScriptedGame.ChatDown() : new GameNotifyResult(NotifyChannel.TeamChat, new DeliveryOutcome(true, true, "чат"), DeliveryOutcome.NotRequested);
        await BringToExitAsync(e, Mon(e, game));
        failing = false; e.Clock.Advance(TimeSpan.FromMinutes(1));
        var restarted = Mon(e, game);                                                 // новый экземпляр сервиса — как после перезапуска приложения
        await restarted.RunCycleAsync(default);
        Assert.Equal("done", Assert.Single(await restarted.DeliveryJournalAsync()).Status);
        Assert.Equal(2, game.Calls.Count);
    }

    [Fact] public async Task ExternalChannels_AreIndependent_AndDeliveredOnlyOnce()
    {
        var e = await ExitReadyAsync();
        var tg = new Spy { Name = "Telegram", Reply = n => n == 1 ? SourceResult<bool>.Fail(SourceState.NoResponse, "нет ответа") : SourceResult<bool>.Ok(true) };
        var dc = new Spy { Name = "Discord" };
        var mon = Mon(e, null, tg, dc);
        await BringToExitAsync(e, mon);
        Assert.Equal(1, dc.Calls); Assert.Equal(1, tg.Calls); Assert.Single(e.Windows.Sent);       // Discord доставлен, Telegram ждёт повтора
        Assert.Equal("pending", Assert.Single(await mon.DeliveryJournalAsync()).Status);
        e.Clock.Advance(TimeSpan.FromSeconds(31)); await mon.RunCycleAsync(default);
        Assert.Equal(1, dc.Calls); Assert.Equal(2, tg.Calls); Assert.Single(e.Windows.Sent);       // повторяется только Telegram
        Assert.Equal("done", Assert.Single(await mon.DeliveryJournalAsync()).Status);
    }

    [Fact] public async Task NotConfiguredChannel_IsUnavailable_NotRetried()
    {
        var e = await ExitReadyAsync();
        var tg = new Spy { Name = "Telegram", Reply = _ => SourceResult<bool>.Fail(SourceState.NotConfigured, "нет токена") };
        var mon = Mon(e, null, tg);
        await BringToExitAsync(e, mon);
        e.Clock.Advance(TimeSpan.FromMinutes(5)); await mon.RunCycleAsync(default);
        Assert.Equal(1, tg.Calls);
        Assert.Contains("Telegram: канал недоступен", OutboxJournal.Line(Assert.Single(await mon.DeliveryJournalAsync())));
    }

    [Fact] public async Task Dispatcher_QueuedDelivery_IsNotSwallowedByThrottle()
    {
        var spy = new Spy { Name = "Telegram" }; var win = new FakeNotifier(); var clock = new FakeClock();
        var d = new NotificationDispatcher(win, new INotificationChannel[] { spy }, new SettingsProvider(), clock);
        var m = new NotificationMessage(NotifyKind.Exit, "a", "b", "exit:1");
        await d.DispatchDetailedAsync(m, new HashSet<string>(), null, default);
        await d.DispatchDetailedAsync(m, new HashSet<string>(), null, default);
        Assert.Equal(2, spy.Calls);
    }

    [Fact] public async Task PlayerAndGroupFlags_DecideWhetherAnEventIsQueued_ButHistoryIsStillWritten()
    {
        var e = await ExitReadyAsync(); await e.Repo.SetNotifyAsync(e.WatchId, false, false);
        var game = new ScriptedGame(); var mon = Mon(e, game);
        await BringToExitAsync(e, mon);
        Assert.Empty(game.Calls); Assert.Empty(await mon.DeliveryJournalAsync());
        Assert.Contains(await e.Repo.ListActivityAsync(e.WatchId, "exit_confirmed", null, 10), a => a.Kind == "exit_confirmed");

        var e2 = await ExitReadyAsync(); var g = await e2.Repo.AddGroupAsync("G", "#fff");
        var grp = (await e2.Repo.ListGroupsAsync()).Single(); grp.NotifyLeave = false; await e2.Repo.UpdateGroupAsync(grp);
        var w = (await e2.Repo.ListWatchAsync()).Single(); w.GroupId = g; await e2.Repo.UpdateWatchAsync(w);
        var game2 = new ScriptedGame(); await BringToExitAsync(e2, Mon(e2, game2));
        Assert.Empty(game2.Calls);                                                    // групповой флаг выключен
    }

    [Fact] public async Task EventHandledByAnOlderVersion_IsNotSentAfterUpdate()
    {
        var e = await ExitReadyAsync(); var game = new ScriptedGame();
        await e.Repo.TryMarkNotifiedAsync($"{e.WatchId}:0:exit", DateTimeOffset.UtcNow);   // ключ из прежней версии (до очереди доставки)
        await BringToExitAsync(e, Mon(e, game));
        Assert.Empty(game.Calls);                                                     // ложного уведомления после обновления нет
    }

    [Fact] public async Task Join_IsQueuedOnlyWhenEnabled_AndNotOnFirstSight()
    {
        var e = await ExitReadyAsync(notifyJoin: true); var game = new ScriptedGame(); var mon = Mon(e, game);
        e.Bm.Next = () => Env.P(PresenceKind.Present); await mon.RunCycleAsync(default);
        Assert.Empty(game.Calls);                                                     // первое обнаружение при запуске — не «вход»
        e.Bm.Next = () => Env.P(PresenceKind.Absent); for (var i = 0; i < 3; i++) await mon.RunCycleAsync(default);
        game.Calls.Clear();
        e.Bm.Next = () => Env.P(PresenceKind.Present); await mon.RunCycleAsync(default);
        var n = Assert.Single(game.Calls);
        Assert.Equal(GameNotifyKind.PlayerJoin, n.Kind); Assert.StartsWith("Enemy зашёл на S", n.ChatText);
    }

    [Fact] public async Task RealJoin_AfterFirstAbsence_IsNotLost_EvenIfACheckFailedInBetween()
    {
        var e = await ExitReadyAsync(notifyJoin: true); var game = new ScriptedGame(); var mon = Mon(e, game);
        e.Bm.Next = () => Env.P(PresenceKind.Absent); await mon.RunCycleAsync(default);             // сначала явно отсутствует
        e.Bm.Next = () => SourceResult<PresenceObservation>.Fail(SourceState.NoResponse, "нет ответа"); await mon.RunCycleAsync(default);   // ошибка проверки
        e.Bm.Next = () => Env.P(PresenceKind.Present); await mon.RunCycleAsync(default);
        Assert.Equal(GameNotifyKind.PlayerJoin, Assert.Single(game.Calls).Kind);
    }

    [Fact] public async Task CheckErrors_AreNeverTreatedAsExit()
    {
        var e = await ExitReadyAsync(); var game = new ScriptedGame(); var mon = Mon(e, game);
        e.Bm.Next = () => Env.P(PresenceKind.Present); await mon.RunCycleAsync(default);
        e.Bm.Next = () => SourceResult<PresenceObservation>.Fail(SourceState.NoResponse, "нет ответа");
        for (var i = 0; i < 6; i++) await mon.RunCycleAsync(default);
        Assert.Empty(game.Calls);
        e.Bm.Next = () => Env.P(PresenceKind.Absent);
        await mon.RunCycleAsync(default); await mon.RunCycleAsync(default); Assert.Empty(game.Calls);   // 2 из 3 подтверждений
        await mon.RunCycleAsync(default); Assert.Single(game.Calls);                                   // третье — выход
    }

    [Fact] public void PresenceMonitor_AbsentThenErrorThenPresent_StillProducesJoin()
    {
        var s = new MonitorState { WatchId = 1 }; var t = DateTimeOffset.UtcNow;
        PresenceMonitor.Apply(s, new PresenceObservation(PresenceKind.Absent, t));
        PresenceMonitor.Apply(s, new PresenceObservation(PresenceKind.Unknown, t.AddMinutes(1), IsError: true));
        var o = PresenceMonitor.Apply(s, new PresenceObservation(PresenceKind.Present, t.AddMinutes(2)));
        Assert.Equal(WatchEventKind.Join, Assert.Single(o.Events).Kind);
        var fresh = new MonitorState { WatchId = 2 };
        Assert.Empty(PresenceMonitor.Apply(fresh, new PresenceObservation(PresenceKind.Present, t)).Events);   // старт приложения: уже онлайн — не вход
    }

    [Fact] public async Task Migration_CreatesOutbox_AndKeepsExistingData()
    {
        var e = await ExitReadyAsync();
        Assert.Equal(15, Database.SchemaVersion);
        Assert.Empty(await Mon(e, null).DeliveryJournalAsync());
        Assert.Single(await e.Repo.ListWatchAsync());
    }
}
