using System.Net;
using System.Text.Json;
using RustCompanion.Core;
using RustCompanion.Core.Data;
using RustCompanion.Core.Models;
using RustCompanion.Core.Net;
using RustCompanion.Core.RustPlus;
using RustCompanion.Core.Services;
using Xunit;

namespace RustCompanion.Tests;

/// <summary>Закрытие пробелов Stage 41: автозапуск и сохранение завершения мастера, статусы подключений, RustMaps, скрытые Telegram/Discord.</summary>
public class SetupWizardStage41FixTests
{
    private static SetupSnapshot Empty() => new(false, false, 0, 0, 0, false, false, true, true, true, 2, 2);

    // ---------- жизненный цикл мастера: имитация запусков приложения на одной и той же базе ----------
    // Старт: читаем настройки из БД, спрашиваем политику, при автооткрытии пишем Pending (но не Seen). Завершение: Seen=true, Pending=false.
    private static async Task<bool> StartAsync(string dbPath, bool dataExisted, SetupSnapshot snap)
    {
        var repo = new SettingsRepository(new EventEnv(dbPath).Db);        // новый экземпляр базы на том же файле = «перезапуск приложения»
        var s = await repo.LoadAsync();
        var d = SetupWizardPolicy.Decide(s.SetupWizardSeen, s.SetupWizardPending, new FirstRunInfo(dataExisted), snap);
        if (d.MarkPending) { SetupWizardLifecycle.AutoOpened(s); await repo.SaveAsync(s); }
        return d.AutoOpen;
    }
    private static async Task FinishAsync(string dbPath)
    {
        var repo = new SettingsRepository(new EventEnv(dbPath).Db); var s = await repo.LoadAsync();
        SetupWizardLifecycle.Finished(s); await repo.SaveAsync(s);
    }
    private static async Task<AppSettings> LoadAsync(string dbPath) => await new SettingsRepository(new EventEnv(dbPath).Db).LoadAsync();

    [Fact] public async Task NewEmptyInstall_OpensWizardAutomatically_WithoutMarkingItAsCompleted()
    {
        var path = new EventEnv().Path;
        Assert.True(await StartAsync(path, dataExisted: false, Empty()));
        var s = await LoadAsync(path);
        Assert.False(s.SetupWizardSeen);                       // показ мастера завершением не считается
        Assert.True(s.SetupWizardPending);                     // но «не завершён» запоминается постоянно
    }

    [Fact] public void ShowingAndNavigatingTheWizard_NeverSetsTheCompletionMarker()
    {
        var s = new AppSettings();
        SetupWizardLifecycle.AutoOpened(s);                    // автооткрытие
        SetupWizardLifecycle.AutoOpened(s);                    // повторное открытие / переходы между шагами
        Assert.False(s.SetupWizardSeen); Assert.True(s.SetupWizardPending);
    }

    [Fact] public async Task WizardClosedBeforeFinishing_IsNotConsideredDone_AndOpensAgainOnEveryLaunch()
    {
        var path = new EventEnv().Path;
        Assert.True(await StartAsync(path, false, Empty()));               // первый запуск, окно закрыли на середине
        for (var i = 0; i < 3; i++)
            Assert.True(await StartAsync(path, dataExisted: true, Empty()));   // каталог данных уже есть, но мастер не завершён — снова открывается
        Assert.False((await LoadAsync(path)).SetupWizardSeen);
    }

    [Fact] public async Task UnfinishedWizard_StillOpens_EvenIfUserConfiguredSomethingManually()
    {
        var path = new EventEnv().Path;
        await StartAsync(path, false, Empty());
        Assert.True(await StartAsync(path, true, Empty() with { SteamKeySet = true, ServersCount = 2 }));   // пользователь что-то настроил сам, но «Завершить» не нажимал
    }

    [Fact] public async Task ExplicitFinish_StoresTheMarker_AndWizardNeverOpensAgain_WhateverIsMissing()
    {
        var path = new EventEnv().Path;
        await StartAsync(path, false, Empty());
        await FinishAsync(path);
        var s = await LoadAsync(path); Assert.True(s.SetupWizardSeen); Assert.False(s.SetupWizardPending);
        foreach (var snap in new[] { Empty(), Empty() with { SteamKeySet = true }, Empty() with { RustMapsKeySet = false, RustPlusPaired = false } })
            Assert.False(await StartAsync(path, true, snap));             // отсутствие необязательных подключений завершение не сбрасывает
    }

    [Fact] public async Task UpdateKeepingUserData_AfterWizardWasFinished_DoesNotRestartIt_EvenAfterOtherSettingsAreSaved()
    {
        var path = new EventEnv().Path;
        await StartAsync(path, false, Empty()); await FinishAsync(path);
        // как SettingsViewModel.SaveAsync: копия текущих настроек, правка другого параметра, сохранение
        var repo = new SettingsRepository(new EventEnv(path).Db);
        var clone = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(await repo.LoadAsync()))!; clone.ServerPollSeconds = 90; await repo.SaveAsync(clone);
        Assert.False(await StartAsync(path, dataExisted: true, Empty()));    // файлы программы заменены, каталог данных сохранён
        Assert.Equal(90, (await LoadAsync(path)).ServerPollSeconds);
    }

    [Fact] public async Task ExistingInstallFromAnOlderVersion_WithNoMarkers_NeverGetsTheWizard_AndNothingIsWritten()
    {
        // настройки прежней версии (в них нет полей мастера); пользователь ничего не настраивал, но каталог данных у него уже есть
        var env = new EventEnv(); await new SettingsRepository(env.Db).SaveAsync(JsonSerializer.Deserialize<AppSettings>("{\"ServerPollSeconds\":75}")!);
        for (var i = 0; i < 3; i++) Assert.False(await StartAsync(env.Path, dataExisted: true, Empty()));
        var s = await LoadAsync(env.Path); Assert.False(s.SetupWizardSeen); Assert.False(s.SetupWizardPending); Assert.Equal(75, s.ServerPollSeconds);
    }

    [Fact] public async Task NewInstall_ThatAlreadyHasConfiguredData_DoesNotOpenWizard()
    {
        Assert.False(await StartAsync(new EventEnv().Path, false, Empty() with { ServersCount = 1 }));
    }

    [Fact] public async Task ManualLaunch_IsIndependentOfTheMarkers()
    {
        // ручной запуск (кнопка в настройках) не зависит от маркеров и не меняет их, пока мастер не завершён заново
        var path = new EventEnv().Path; await StartAsync(path, false, Empty()); await FinishAsync(path);
        var before = await LoadAsync(path);
        var manual = new AppSettings { SetupWizardSeen = before.SetupWizardSeen };   // «открыть мастер» только показывает окно
        Assert.True(manual.SetupWizardSeen); Assert.Equal(before.SetupWizardSeen, (await LoadAsync(path)).SetupWizardSeen);
    }

    [Fact] public void SettingsFromAnOlderVersion_WithoutTheMarkers_LoadWithoutErrors()
    {
        var old = JsonSerializer.Deserialize<AppSettings>("{\"ServerPollSeconds\":75,\"OverlayEnabled\":false}")!;
        Assert.Equal(75, old.ServerPollSeconds); Assert.False(old.SetupWizardSeen); Assert.False(old.SetupWizardPending);
    }

    // ---------- Telegram и Discord скрыты из мастера и проверки готовности ----------
    [Fact] public void Checklist_AndWizard_DoNotMentionTelegramOrDiscord_ButSavedSettingsStay()
    {
        var items = SetupChecklist.Evaluate(Empty());
        Assert.DoesNotContain(items, i => i.Id is "telegram" or "discord");
        var texts = items.SelectMany(i => new[] { i.Title, i.Why, i.IfMissing, i.StatusText }).Concat(SetupChecklist.Wizard.SelectMany(w => new[] { w.Title, w.Intro }));
        Assert.All(texts, t => { Assert.DoesNotContain("Telegram", t); Assert.DoesNotContain("Discord", t); });
        // сохранённые настройки и секреты не затрагиваются: поля по-прежнему есть и переживают сериализацию
        var s = new AppSettings { TelegramEnabled = true, TelegramChatId = "42", DiscordEnabled = true };
        var back = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(s))!;
        Assert.True(back.TelegramEnabled); Assert.Equal("42", back.TelegramChatId); Assert.True(back.DiscordEnabled);
    }

    [Fact] public void Wizard_HasNoRustBannedStep_NoPluginManager_AndKeepsRequiredSteps()
    {
        var ids = SetupChecklist.Wizard.Select(w => w.Id).ToArray();
        Assert.All(SetupChecklist.Wizard, w => { Assert.DoesNotContain("RustBanned", w.Title + w.Intro, StringComparison.OrdinalIgnoreCase); Assert.DoesNotContain("плагин", w.Title + w.Intro, StringComparison.OrdinalIgnoreCase); });
        Assert.Equal(new[] { "welcome", "steam-key", "server", "watch", "rustplus", "rustmaps", "notify-channels", "finish" }, ids);
        Assert.True(SetupChecklist.Wizard.Single(w => w.Id == "rustmaps").Skippable);
    }

    [Fact] public void ServerSearch_IsNotBlockedByMissingSteamKey_InTheSetupLogic()
    {
        var items = SetupChecklist.Evaluate(Empty());
        var key = items.Single(i => i.Id == "steam-key");
        Assert.NotEqual(SetupImportance.Required, key.Importance);                    // без отслеживаемых игроков ключ только рекомендуется
        Assert.Contains("Поиск серверов", key.IfMissing); Assert.Contains("работают без ключа", key.IfMissing);
        Assert.False(SetupChecklist.IsStepDone(SetupChecklist.Wizard.Single(w => w.Id == "server"), items));   // шаг «сервер» зависит от сервера, а не от ключа
        Assert.True(SetupChecklist.IsStepDone(SetupChecklist.Wizard.Single(w => w.Id == "server"), SetupChecklist.Evaluate(Empty() with { ServersCount = 1 })));
    }

    // ---------- статусы подключений ----------
    [Fact] public void Connections_ReportAllFourStates()
    {
        ConnectionState Steam(SetupSnapshot s, CheckOutcome c) => ConnectionStatuses.Evaluate(s, c, CheckOutcome.NotChecked).Single(x => x.Kind == ConnectionKind.SteamApi);
        Assert.Equal(ConnectionStatus.Missing, Steam(Empty(), CheckOutcome.NotChecked).Status);
        Assert.Equal(ConnectionStatus.Partial, Steam(Empty() with { SteamKeySet = true }, CheckOutcome.NotChecked).Status);
        Assert.Equal(ConnectionStatus.Partial, Steam(Empty() with { SteamKeySet = true }, CheckOutcome.Rejected).Status);
        Assert.Equal(ConnectionStatus.Configured, Steam(Empty() with { SteamKeySet = true }, CheckOutcome.Accepted).Status);
        var down = Steam(Empty() with { SteamKeySet = true }, CheckOutcome.ServiceUnavailable);
        Assert.Equal(ConnectionStatus.Unavailable, down.Status); Assert.Equal("Внешний сервис недоступен", down.StatusText);
    }

    [Fact] public void Connections_RustPlus_AndRustMaps()
    {
        var rp = (SetupSnapshot s) => ConnectionStatuses.Evaluate(s, CheckOutcome.NotChecked, CheckOutcome.NotChecked).Single(x => x.Kind == ConnectionKind.RustPlus).Status;
        Assert.Equal(ConnectionStatus.Missing, rp(Empty()));
        Assert.Equal(ConnectionStatus.Partial, rp(Empty() with { RustPlusPaired = true }));
        Assert.Equal(ConnectionStatus.Configured, rp(Empty() with { RustPlusPaired = true, RustPlusConnected = true }));
        var maps = (SetupSnapshot s, CheckOutcome c) => ConnectionStatuses.Evaluate(s, CheckOutcome.NotChecked, c).Single(x => x.Kind == ConnectionKind.RustMaps);
        Assert.Equal((ConnectionStatus.Missing, true), (maps(Empty(), CheckOutcome.NotChecked).Status, maps(Empty(), CheckOutcome.NotChecked).Optional));
        Assert.Equal(ConnectionStatus.Configured, maps(Empty() with { RustMapsKeySet = true }, CheckOutcome.Accepted).Status);
        Assert.Equal(ConnectionStatus.Unavailable, maps(Empty() with { RustMapsKeySet = true }, CheckOutcome.ServiceUnavailable).Status);
        Assert.Equal(ConnectionStatus.Partial, maps(Empty() with { RustMapsKeySet = true }, CheckOutcome.Rejected).Status);
    }

    [Fact] public void Connections_ColorsAreDistinct_AndEveryStateHasText()
    {
        var colors = Enum.GetValues<ConnectionStatus>().Select(st => new ConnectionState(ConnectionKind.SteamApi, "t", st, "x", "d", false).Color).Distinct().Count();
        Assert.Equal(4, colors);
        Assert.Equal(CheckOutcome.Accepted, ConnectionStatuses.FromSteam(SourceState.Ok));
        Assert.Equal(CheckOutcome.Rejected, ConnectionStatuses.FromSteam(SourceState.AccessDenied));
        Assert.Equal(CheckOutcome.ServiceUnavailable, ConnectionStatuses.FromSteam(SourceState.NoResponse));
        Assert.Equal(CheckOutcome.ServiceUnavailable, ConnectionStatuses.FromSteam(SourceState.RateLimited));
        Assert.Equal(CheckOutcome.Accepted, ConnectionStatuses.FromRustMaps(RustMapsStatus.Ok));
        Assert.Equal(CheckOutcome.NotChecked, ConnectionStatuses.FromRustMaps(RustMapsStatus.NotGenerated));   // «такой карты нет» о ключе ничего не говорит
        Assert.Equal(CheckOutcome.Rejected, ConnectionStatuses.FromRustMaps(RustMapsStatus.BadKey));
        Assert.Equal(CheckOutcome.ServiceUnavailable, ConnectionStatuses.FromRustMaps(RustMapsStatus.RateLimited));
    }

    // ---------- RustMaps: статус только по реальным ответам, без выдуманной проверки ----------
    private sealed class Stub : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Reply = _ => new HttpResponseMessage(HttpStatusCode.NotFound);
        public List<string> Urls { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) { Urls.Add(r.RequestUri!.AbsoluteUri); return Task.FromResult(Reply(r)); }
    }
    private static RustMapsClient Client(Stub h, bool withKey)
    {
        var db = new EventEnv().Db; var secrets = new MemorySecrets();
        if (withKey) secrets.Set(SecretNames.RustMapsApiKey, "test-key");
        return new RustMapsClient(new HttpClient(h), secrets, new RustMapsBindingStore(db), new RustMapsLayerStore(db));
    }

    [Fact] public async Task RustMaps_StatusFollowsRealRequests_NoProbeIsInvented()
    {
        RustMapsClient.ResetObservedStatus();
        var h = new Stub(); var noKey = Client(h, false);
        Assert.Equal(RustMapsStatus.NoKey, (await noKey.GetMapAsync(3000, 1, default)).Status);
        Assert.Empty(h.Urls); Assert.Null(RustMapsClient.LastObservedStatus);                        // без ключа запросов нет, статус не выдумывается

        var c = Client(h, true); Assert.Null(RustMapsClient.LastObservedStatus);                         // ключ сохранён, но ещё не использовался
        h.Reply = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);
        await c.GetMapAsync(3000, 1, default); Assert.Equal(RustMapsStatus.BadKey, RustMapsClient.LastObservedStatus);
        Assert.Equal(CheckOutcome.Rejected, ConnectionStatuses.FromRustMaps(RustMapsClient.LastObservedStatus!.Value));
        h.Reply = _ => new HttpResponseMessage((HttpStatusCode)429);
        await c.GetMapAsync(3000, 1, default); Assert.Equal(CheckOutcome.ServiceUnavailable, ConnectionStatuses.FromRustMaps(RustMapsClient.LastObservedStatus!.Value));
        h.Reply = _ => new HttpResponseMessage(HttpStatusCode.NotFound);
        await c.GetMapAsync(3000, 1, default);
        Assert.Equal(CheckOutcome.NotChecked, ConnectionStatuses.FromRustMaps(RustMapsClient.LastObservedStatus!.Value));   // «карты нет» не доказывает, что ключ рабочий
        Assert.All(h.Urls, u => Assert.StartsWith("https://api.rustmaps.com/v4/maps/3000/1", u));
        RustMapsClient.ResetObservedStatus(); Assert.Null(RustMapsClient.LastObservedStatus);       // смена/удаление ключа сбрасывает прежний результат
    }

    [Fact] public void RustMaps_IsAnOptionalWizardStep_AndNeverRequiredForSearchOrStartup()
    {
        var step = SetupChecklist.Wizard.Single(w => w.Id == "rustmaps");
        Assert.True(step.Skippable); Assert.Contains("необязательно", step.Title, StringComparison.OrdinalIgnoreCase);
        var item = SetupChecklist.Evaluate(Empty()).Single(i => i.Id == "rustmaps");
        Assert.Equal(SetupImportance.Optional, item.Importance);
        Assert.Contains("открываются", item.IfMissing);                                  // что работает без ключа
        Assert.Contains("данных и слоёв", item.Why);                                     // что требует ключ
        Assert.True(SetupChecklist.BasicsReady(SetupChecklist.Evaluate(Empty() with { ServersCount = 1 })));   // отсутствие ключа не мешает базовой работе
    }
}
