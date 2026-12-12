using RustCompanion.Core.Services;
using Xunit;

namespace RustCompanion.Tests;

public class SetupChecklistTests
{
    private static SetupSnapshot Empty() => new(false, false, 0, 0, 0, false, false, true, true, true, 2, 2);
    private static SetupItem Item(IReadOnlyList<SetupItem> l, string id) => l.Single(i => i.Id == id);

    [Fact] public void EveryItem_ExplainsWhatItIsFor_AndWhatHappensWithoutIt()
    {
        foreach (var i in SetupChecklist.Evaluate(Empty()))
        {
            Assert.False(string.IsNullOrWhiteSpace(i.Why), i.Id); Assert.False(string.IsNullOrWhiteSpace(i.IfMissing), i.Id);
            Assert.False(string.IsNullOrWhiteSpace(i.StatusText), i.Id); Assert.False(string.IsNullOrWhiteSpace(i.Target), i.Id);
        }
    }

    [Fact] public void FreshInstall_NeedsServer_AndRecommendsSteamKey()
    {
        var items = SetupChecklist.Evaluate(Empty());
        Assert.Equal((SetupImportance.Recommended, SetupState.Missing), (Item(items, "steam-key").Importance, Item(items, "steam-key").State));
        Assert.Equal((SetupImportance.Required, SetupState.Missing), (Item(items, "server").Importance, Item(items, "server").State));
        Assert.False(SetupChecklist.BasicsReady(items)); Assert.True(SetupChecklist.IsFreshInstall(Empty()));
    }

    [Fact] public void SteamKey_BecomesRequired_OnceThereArePlayersToWatch()
    {
        var items = SetupChecklist.Evaluate(Empty() with { WatchedPlayers = 2 });
        Assert.Equal(SetupImportance.Required, Item(items, "steam-key").Importance);
        Assert.Contains("аватар", Item(items, "steam-key").IfMissing);
        Assert.False(SetupChecklist.IsFreshInstall(Empty() with { WatchedPlayers = 2 }));
    }

    [Fact] public void PlayersWithoutSteamId_AreAWarning_NotSilentlyFine()
    {
        var w = Item(SetupChecklist.Evaluate(Empty() with { WatchedPlayers = 3, WatchedWithoutSteamId = 1 }), "watch");
        Assert.Equal(SetupState.Warning, w.State); Assert.Contains("по нику", w.IfMissing);
    }

    [Fact] public void RustPlus_States()
    {
        Assert.Equal(SetupState.Missing, Item(SetupChecklist.Evaluate(Empty()), "rustplus").State);
        Assert.Equal(SetupState.Warning, Item(SetupChecklist.Evaluate(Empty() with { RustPlusPaired = true }), "rustplus").State);
        Assert.Equal(SetupState.Done, Item(SetupChecklist.Evaluate(Empty() with { RustPlusPaired = true, RustPlusConnected = true }), "rustplus").State);
    }

    [Theory]
    [InlineData(0, 0, true, false, SetupState.Warning)]    // всё отключено
    [InlineData(1, 1, true, false, SetupState.Warning)]    // только Team Chat, соединения нет
    [InlineData(1, 1, true, true, SetupState.Done)]
    [InlineData(2, 2, false, false, SetupState.Warning)]   // Overlay выключен
    [InlineData(3, 3, false, false, SetupState.Warning)]   // оба канала выбраны, но ни один не может доставить
    [InlineData(3, 3, false, true, SetupState.Done)]       // Team Chat работает
    [InlineData(2, 2, true, false, SetupState.Done)]
    public void NotifyChannels_WarnWhenNothingCanDeliver(int join, int exit, bool overlay, bool rustPlus, SetupState expected)
    {
        var s = Empty() with { PlayerJoinChannel = join, PlayerExitChannel = exit, OverlayEnabled = overlay, RustPlusConnected = rustPlus, RustPlusPaired = rustPlus };
        Assert.Equal(expected, Item(SetupChecklist.Evaluate(s), "notify-channels").State);
    }

    [Fact] public void OptionalItems_NeverBlockBasics()
    {
        var ready = Empty() with { ServersCount = 1 };
        var items = SetupChecklist.Evaluate(ready);
        Assert.True(SetupChecklist.BasicsReady(items));
        Assert.All(items.Where(i => i.Importance == SetupImportance.Optional), i => Assert.Equal(SetupImportance.Optional, i.Importance));
        var (done, total, problems) = SetupChecklist.Summary(items);
        Assert.True(done < total); Assert.True(problems >= 1);   // Рекомендуемые пункты ещё не готовы
    }

    [Fact] public void DisabledPolling_IsReportedAsWarning()
    {
        var items = SetupChecklist.Evaluate(Empty() with { ServerPollingEnabled = false, SteamPollingEnabled = false });
        Assert.Equal(SetupState.Warning, Item(items, "server-polling").State); Assert.Equal(SetupState.Warning, Item(items, "steam-polling").State);
        Assert.False(SetupChecklist.BasicsReady(items));
    }

    [Fact] public void Wizard_StepsPointToExistingItems_AndInformationalStepsAreAlwaysDone()
    {
        var items = SetupChecklist.Evaluate(Empty());
        foreach (var st in SetupChecklist.Wizard.Where(s => s.ItemId is not null)) Assert.Contains(items, i => i.Id == st.ItemId);
        Assert.True(SetupChecklist.IsStepDone(SetupChecklist.Wizard[0], items));
        Assert.False(SetupChecklist.IsStepDone(SetupChecklist.Wizard.Single(s => s.Id == "steam-key"), items));
        Assert.True(SetupChecklist.IsStepDone(SetupChecklist.Wizard.Single(s => s.Id == "steam-key"), SetupChecklist.Evaluate(Empty() with { SteamKeySet = true })));
        Assert.Equal("welcome", SetupChecklist.Wizard.First().Id); Assert.Equal("finish", SetupChecklist.Wizard.Last().Id);
    }
}
