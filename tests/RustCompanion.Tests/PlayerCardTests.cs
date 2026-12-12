using RustCompanion.Core.Models;
using RustCompanion.Core.Net;
using RustCompanion.Core.Watch;
using Xunit;

namespace RustCompanion.Tests;

public class PlayerCardTests
{
    private static LiveStatus L(LivePresence p, string? server = null, bool? online = null, string detail = "") => new(p, "t", detail, DateTimeOffset.UtcNow, null, server, online);

    [Theory]
    [InlineData(LivePresence.OnServer, PresenceStatus.NoData, WatchBadge.OnServer, "На сервере")]
    [InlineData(LivePresence.OtherServer, PresenceStatus.NoData, WatchBadge.OtherServer, "Другой сервер")]
    [InlineData(LivePresence.OtherServer, PresenceStatus.OnServer, WatchBadge.OtherServer, "Другой сервер")]      // Steam сообщает текущий сервер — он важнее моментального снимка списка
    [InlineData(LivePresence.InRustServerUnknown, PresenceStatus.NotDetected, WatchBadge.Online, "В сети")]
    [InlineData(LivePresence.OnlineGameHidden, PresenceStatus.NoData, WatchBadge.Online, "В сети")]
    [InlineData(LivePresence.NotInRust, PresenceStatus.NoData, WatchBadge.Offline, "Не в сети")]
    [InlineData(LivePresence.InRustServerUnknown, PresenceStatus.OnServer, WatchBadge.OnServer, "На сервере")]    // игрок найден в списке отслеживаемого сервера
    [InlineData(LivePresence.Hidden, PresenceStatus.NoData, WatchBadge.Unknown, "Статус скрыт")]
    [InlineData(LivePresence.Unknown, PresenceStatus.ExitConfirmed, WatchBadge.NotOnServer, "Не на сервере")]
    [InlineData(LivePresence.Unknown, PresenceStatus.NoData, WatchBadge.Unknown, "Нет данных")]
    public void Badge_FollowsConfirmedSources(LivePresence live, PresenceStatus a2s, WatchBadge expected, string text)
    {
        var b = WatchBadgeRules.Compute(IdentityLevel.SteamConfirmed, L(live, "1.2.3.4:28015"), a2s);
        Assert.Equal(expected, b.Kind); Assert.Equal(text, b.Text);
        Assert.False(string.IsNullOrWhiteSpace(b.Detail));
    }

    [Fact] public void Badge_NickOnly_IsNeverColored()
    {
        foreach (var p in Enum.GetValues<LivePresence>())
            foreach (var a in Enum.GetValues<PresenceStatus>())
            {
                var b = WatchBadgeRules.Compute(IdentityLevel.Unconfirmed, L(p), a);
                Assert.Equal(WatchBadge.NickOnly, b.Kind); Assert.Equal("#8A94A0", b.Color);
            }
    }

    [Fact] public void Badge_OnlineButNotOnTrackedServer_IsBlue_AndColorsAreDistinct()
    {
        var online = WatchBadgeRules.Compute(IdentityLevel.UserConfirmed, L(LivePresence.NotInRust, online: true), PresenceStatus.NotDetected);
        Assert.Equal((WatchBadge.Online, "В сети"), (online.Kind, online.Text));
        var colors = new[] { online, WatchBadgeRules.Compute(IdentityLevel.UserConfirmed, L(LivePresence.OnServer), PresenceStatus.NoData),
            WatchBadgeRules.Compute(IdentityLevel.UserConfirmed, L(LivePresence.OtherServer), PresenceStatus.NoData) }.Select(b => b.Color).Distinct().Count();
        Assert.Equal(3, colors);                                                        // синий, зелёный и жёлтый различаются
    }

    [Fact] public void CurrentServer_OnlyConfirmedData_NeverLastVisited()
    {
        var known = new[] { new KnownServer("5.5.5.5:28016", "Rustafied EU", "5.5.5.5", 28016, true, null, null) };
        var tracked = CurrentServerResolver.Resolve(L(LivePresence.OnServer, "1.1.1.1:28015"), "Мой сервер");
        Assert.Equal(CurrentServerKind.OnTracked, tracked.Kind); Assert.Contains("Мой сервер", tracked.Text);

        var other = CurrentServerResolver.Resolve(L(LivePresence.OtherServer, "5.5.5.5:28015"), "Мой сервер", known);
        Assert.Equal(CurrentServerKind.OnOther, other.Kind); Assert.Contains("Rustafied EU", other.Text);
        var unknownName = CurrentServerResolver.Resolve(L(LivePresence.OtherServer, "9.9.9.9:28015"), "Мой сервер", known);
        Assert.Contains("9.9.9.9:28015", unknownName.Text);                           // имя не угадывается

        foreach (var p in new[] { LivePresence.InRustServerUnknown, LivePresence.OnlineGameHidden, LivePresence.NotInRust, LivePresence.Hidden, LivePresence.Error, LivePresence.Unknown })
        {
            var r = CurrentServerResolver.Resolve(L(p), "Мой сервер", known);
            Assert.Equal(CurrentServerKind.Unknown, r.Kind); Assert.Equal("Текущий сервер неизвестен", r.Text); Assert.Null(r.Address);
        }
        Assert.Equal(CurrentServerKind.Unknown, CurrentServerResolver.Resolve(null, "x").Kind);
    }

    [Fact] public void CurrentServer_NameNeedsAnUnambiguousHost()
    {
        var two = new[] { new KnownServer("5.5.5.5:28016", "A", "5.5.5.5", 28016, true, null, null), new KnownServer("5.5.5.5:28017", "B", "5.5.5.5", 28017, true, null, null) };
        Assert.Null(CurrentServerResolver.NameFor("5.5.5.5:28015", two));
    }

    [Fact] public void ParsePlaytimeDetails_ReadsTotal_TwoWeeks_AndLastPlayed()
    {
        var json = "{\"response\":{\"game_count\":1,\"games\":[{\"appid\":252490,\"playtime_forever\":6000,\"playtime_2weeks\":300,\"rtime_last_played\":1760000000}]}}";
        var p = SteamClient.ParsePlaytimeDetails(json).Value!;
        Assert.Equal((6000, 300), (p.TotalMinutes, p.Last14DaysMinutes)); Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1760000000), p.LastPlayedUtc);
        var noTwo = SteamClient.ParsePlaytimeDetails("{\"response\":{\"games\":[{\"appid\":252490,\"playtime_forever\":10}]}}").Value!;
        Assert.Equal(0, noTwo.Last14DaysMinutes); Assert.Null(noTwo.LastPlayedUtc);   // Steam не передаёт поле, если за две недели игры не было
    }

    [Fact] public void ParsePlaytimeDetails_PrivateOrMissing_IsNoData()
    {
        Assert.Equal(SourceState.NoData, SteamClient.ParsePlaytimeDetails("{\"response\":{}}").State);
        Assert.Equal(SourceState.NoData, SteamClient.ParsePlaytimeDetails("{\"response\":{\"games\":[{\"appid\":1,\"playtime_forever\":5}]}}").State);
        Assert.Equal(SourceState.Error, SteamClient.ParsePlaytimeDetails("not json").State);
    }

    [Fact] public void ProfileExtras_AreParsed()
    {
        var json = "{\"response\":{\"players\":[{\"steamid\":\"76561198000000001\",\"personaname\":\"A\",\"personastate\":1,\"communityvisibilitystate\":3,\"lastlogoff\":1760000000,\"timecreated\":1400000000,\"loccountrycode\":\"DE\"}]}}";
        var st = SteamClient.ParseMany(json)[0];
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1760000000), st.LastLogoffUtc); Assert.Equal("DE", st.CountryCode); Assert.NotNull(st.AccountCreatedUtc);
    }

    private sealed class FakeSteam : ISteamStatusSource
    {
        public SourceResult<SteamPlayerStatus> Profile = SourceResult<SteamPlayerStatus>.Fail(SourceState.NoData, "");
        public SourceResult<RustPlaytime> Play = SourceResult<RustPlaytime>.Fail(SourceState.NoData, "");
        public int ProfileCalls, PlayCalls;
        public Task<SourceResult<SteamPlayerStatus>> GetStatusAsync(string id, CancellationToken ct) { ProfileCalls++; return Task.FromResult(Profile); }
        public Task<SourceResult<RustPlaytime>> GetRustPlaytimeAsync(string id, CancellationToken ct) { PlayCalls++; return Task.FromResult(Play); }
    }
    private static SteamPlayerStatus Prof(bool open) => new("76561198000000001", "A", 1, open, null, null, DateTimeOffset.UtcNow, null, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(-5), "DE");

    [Fact] public async Task Details_CoverEveryState_WithUnderstandableMessages()
    {
        var steam = new FakeSteam(); var clock = new FakeClock(); var svc = new PlayerDetailsService(steam, clock);
        Assert.Equal(DetailsState.NoSteamId, (await svc.LoadAsync(null, false, default)).State);
        Assert.Equal(DetailsState.NoSteamId, (await svc.LoadAsync("abc", false, default)).State);

        steam.Profile = SourceResult<SteamPlayerStatus>.Fail(SourceState.NotConfigured, "нет ключа");
        Assert.Equal(DetailsState.NoKey, (await svc.LoadAsync("76561198000000001", true, default)).State);
        steam.Profile = SourceResult<SteamPlayerStatus>.Fail(SourceState.NoResponse, "нет ответа");
        Assert.Equal(DetailsState.Error, (await svc.LoadAsync("76561198000000001", true, default)).State);

        steam.Profile = SourceResult<SteamPlayerStatus>.Ok(Prof(open: false));
        var priv = await svc.LoadAsync("76561198000000001", true, default);
        Assert.Equal(DetailsState.PrivateProfile, priv.State); Assert.Contains("Профиль закрыт", priv.Message); Assert.Equal(0, steam.PlayCalls);

        steam.Profile = SourceResult<SteamPlayerStatus>.Ok(Prof(open: true));
        var none = await svc.LoadAsync("76561198000000001", true, default);
        Assert.Equal(DetailsState.NoStats, none.State); Assert.NotNull(none.LastLogoffUtc);   // метрики профиля остаются

        steam.Play = SourceResult<RustPlaytime>.Ok(new RustPlaytime(7200, 120, DateTimeOffset.UtcNow.AddHours(-3)));
        var ok = await svc.LoadAsync("76561198000000001", true, default);
        Assert.Equal(DetailsState.Ok, ok.State); Assert.Equal(7200, ok.Playtime!.TotalMinutes);
    }

    [Fact] public async Task Details_AreCached_ErrorsAreNot()
    {
        var steam = new FakeSteam { Profile = SourceResult<SteamPlayerStatus>.Ok(Prof(true)), Play = SourceResult<RustPlaytime>.Ok(new RustPlaytime(60, 0, null)) };
        var clock = new FakeClock(); var svc = new PlayerDetailsService(steam, clock);
        await svc.LoadAsync("76561198000000001", false, default); await svc.LoadAsync("76561198000000001", false, default);
        Assert.Equal(1, steam.PlayCalls);
        clock.Advance(PlayerDetailsService.CacheTtl + TimeSpan.FromSeconds(1)); await svc.LoadAsync("76561198000000001", false, default);
        Assert.Equal(2, steam.PlayCalls);
        steam.Play = SourceResult<RustPlaytime>.Fail(SourceState.NoResponse, "нет ответа");
        Assert.Equal(DetailsState.Error, (await svc.LoadAsync("76561198000000001", true, default)).State);
        steam.Play = SourceResult<RustPlaytime>.Ok(new RustPlaytime(60, 0, null));
        Assert.Equal(DetailsState.Ok, (await svc.LoadAsync("76561198000000001", false, default)).State);   // после ошибки запрос повторяется
    }

    [Fact] public void Text_NeverFabricatesSevenDays_AndNeverTurnsMissingIntoZero()
    {
        var now = DateTimeOffset.UtcNow;
        var ok = PlayerDetailsText.Lines(new PlayerDetails(DetailsState.Ok, "", new RustPlaytime(90, 30, now.AddDays(-2)), now.AddDays(-1), null, "DE", now), now, TimeZoneInfo.Utc);
        Assert.Contains(ok, x => x.Label == "Всего часов в Rust" && x.Value == "1.5 ч");
        Assert.Contains(ok, x => x.Label == "За последние 14 дней" && x.Value == "0.5 ч");
        Assert.Contains(ok, x => x.Label == "За последние 7 дней" && x.Value.StartsWith("недоступно"));
        var none = PlayerDetailsText.Lines(new PlayerDetails(DetailsState.NoStats, "x"), now, TimeZoneInfo.Utc);
        Assert.All(none.Where(x => x.Label.StartsWith("Всего") || x.Label.Contains("14")), x => Assert.Equal("недоступно", x.Value));
    }
}
