using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using osu.Game.Online.Multiplayer;
using osu.Game.Online.Rooms;
using osu.Game.Online.Spectator;
using osu.Game.Rulesets;
using osu.Game.Rulesets.Osu;
using osu.Game.Scoring;
using osu.Server.Spectator.Database;
using osu.Server.Spectator.Database.Models;
using osu.Server.Spectator.Hubs;
using osu.Server.Spectator.Storage;
using Xunit;

namespace osu.Server.Spectator.Tests;

[Collection("Tests that adjust global AppSettings")]
public class TomYumDiagnosticsTests
{
    [Fact]
    public void DispatcherConsoleCanBeResolved()
    {
        using var services = new ServiceCollection().AddLogging(TomYumDiagnostics.AddConsole).BuildServiceProvider();
        var factory = services.GetRequiredService<ILoggerFactory>();
        Assert.True(factory.CreateLogger("Microsoft.AspNetCore.SignalR.Internal.DefaultHubDispatcher").IsEnabled(LogLevel.Error));
        Assert.True(factory.CreateLogger("Spectator").IsEnabled(LogLevel.Information));
    }

    private sealed class TestHub : Hub, ILogTarget
    {
        public readonly List<string> Messages = new();
        public void Log(string message, LogLevel level) => Messages.Add(message);
        public void Error(string message, Exception error) => Messages.Add(message);
        public void AddPlaylistItem() { }
        public void EditPlaylistItem() { }
        public void BeginPlaySessionV2() { }
        public void SendFrameDataV2() { }
        public TestHub()
        {
            var context = new Mock<HubCallerContext>();
            context.SetupGet(c => c.Items).Returns(new Dictionary<object, object?>());
            Context = context.Object;
        }

        public async Task Fail(string method, Exception error, params object[] args)
        {
            var invocation = new HubInvocationContext(Context, Mock.Of<IServiceProvider>(), this,
                GetType().GetMethod(method)!, args);
            var filter = new LoggingHubFilter();
            var thrown = await Record.ExceptionAsync(() => filter.InvokeMethodAsync(invocation,
                _ => throw error).AsTask());
            Assert.Same(error, thrown);
        }
    }

    [Fact]
    public async Task PlaylistRepeatsStillRejectEachCall()
    {
        using var hub = new TestHub();
        var item = new MultiplayerPlaylistItem { BeatmapID = 123 };
        for (int i = 0; i < 22; i++)
            await hub.Fail("AddPlaylistItem", new InvalidStateException(TomYumDiagnostics.DifferentMap), item);
        Assert.Contains("checksum_mismatch", Assert.Single(hub.Messages));
        await hub.Fail("AddPlaylistItem", new InvalidStateException(TomYumDiagnostics.MissingMap), item);
        await hub.Fail("EditPlaylistItem", new InvalidStateException(TomYumDiagnostics.MissingMap), item);
        item.BeatmapID++;
        await hub.Fail("EditPlaylistItem", new InvalidStateException(TomYumDiagnostics.MissingMap), item);
        Assert.Equal(4, hub.Messages.Count);
        using var another = new TestHub();
        await another.Fail("EditPlaylistItem", new InvalidStateException(TomYumDiagnostics.MissingMap), item);
        Assert.Single(another.Messages);
    }

    [Fact]
    public async Task OnlyDuplicateDispatcherExceptionIsSuppressed()
    {
        using var hub = new TestHub();
        var original = new InvalidOperationException("test");
        await hub.Fail("AddPlaylistItem", original);
        Assert.Single(hub.Messages);
        var logger = new Mock<ILogger>();
        var dispatcher = new TomYumDiagnostics.DispatcherLogger(logger.Object);
        dispatcher.LogError(original, "duplicate");
        Assert.Empty(logger.Invocations);
        dispatcher.LogError(new InvalidOperationException("test"), "separate");
        Assert.Single(logger.Invocations);
    }

    [Fact]
    public async Task RejectedStartGroupsOnlyItsOwnFollowupFrames()
    {
        using var hub = new TestHub();
        await hub.Fail("BeginPlaySessionV2", new UnsupportedRulesetException(), 1234567L,
            new SpectatorState { BeatmapID = 123, RulesetID = 727 });
        await hub.Fail("SendFrameDataV2", new InvalidOperationException("Incorrect score token supplied."), 1234567L);
        Assert.DoesNotContain("1234567", Assert.Single(hub.Messages));
        await hub.Fail("SendFrameDataV2", new InvalidOperationException("Incorrect score token supplied."), 1234568L);
        Assert.Equal(2, hub.Messages.Count);
    }

    // The client has its own local ruleset id, but the spectator saves the website's pinned one.
    public sealed class FixtureRuleset : OsuRuleset
    {
        public FixtureRuleset() => RulesetInfo.OnlineID = 727;
    }

    [Fact]
    public void LoadedRulesetUsesPinnedOnlineId()
    {
        Assert.Equal(727, new FixtureRuleset().RulesetInfo.OnlineID);
        var fixture = File.ReadAllBytes(typeof(FixtureRuleset).Assembly.Location);
        Assert.Equal(26, TomYumRulesets.Load(fixture, 26).RulesetInfo.OnlineID);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyWrittenReplaysAreMarked(bool skip)
    {
        var db = new Mock<IDatabaseAccess>();
        db.Setup(x => x.GetScoreFromTokenAsync(123)).ReturnsAsync(new SoloScore { id = 456, passed = true });
        var factory = new Mock<IDatabaseFactory>();
        factory.Setup(x => x.GetInstance()).Returns(db.Object);
        var logger = new Mock<ILogger>();
        var logs = new Mock<ILoggerFactory>();
        logs.Setup(x => x.CreateLogger(It.IsAny<string>())).Returns(logger.Object);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        // No beatmap information, so the real custom encoder must decline the replay.
        IScoreStorage storage = skip ? new FileScoreStorage(logs.Object) : Mock.Of<IScoreStorage>();
        using var uploader = new ScoreUploader(logs.Object, factory.Object, storage, cache) { SaveReplays = true };
        var score = new Score { ScoreInfo = { Ruleset = new RulesetInfo { OnlineID = 26, ShortName = "test" }, BeatmapInfo = null } };
        await uploader.EnqueueAsync(123, new BufferedScore(score, new database_beatmap()));
        for (int i = 0; i < 250 && uploader.RemainingUsages != 0; i++) await Task.Delay(20);
        Assert.Equal(0, uploader.RemainingUsages);
        db.Verify(x => x.MarkScoreHasReplay(score), skip ? Times.Never() : Times.Once());
        Assert.Contains(logger.Invocations, i => i.Method.Name == "Log" &&
            i.Arguments[2]!.ToString()!.Contains(skip ? "outcome=encoding_skipped score=456" : "outcome=saved score=456"));
    }
}
