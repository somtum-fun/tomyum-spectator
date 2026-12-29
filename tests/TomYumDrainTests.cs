using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Moq;
using osu.Game.Online.Multiplayer;
using osu.Game.Online.Multiplayer.MatchTypes.RankedPlay;
using osu.Server.Spectator.Database.Models;
using osu.Server.Spectator.Hubs.Multiplayer.Matchmaking.RankedPlay.Stages;
using osu.Server.Spectator.Tests.RankedPlay;
using Xunit;

namespace osu.Server.Spectator.Tests;

[Collection("Tests that adjust global AppSettings")]
public class TomYumDrainTests : RankedPlayStageImplementationTest
{
    public TomYumDrainTests() : base(RankedPlayStage.Results) { }

    [Fact]
    public void HeartbeatIncludesHandoffsAndCountsOnly()
    {
        string Status() => TomYumRecordingStatus.Snapshot(Guid.Empty, 123, 4, 5);
        using (new TomYumRecordingStatus.Handoff())
        {
            using (new TomYumRecordingStatus.Handoff())
                Assert.Equal($"{Guid.Empty:N} 123 4 2 5", Status());
            Assert.Equal($"{Guid.Empty:N} 123 4 1 5", Status());
        }
        Assert.Equal($"{Guid.Empty:N} 123 4 0 5", Status());
    }

    [Fact]
    public async Task ResultsWaitForTheCorrectFinisherEvenWhenAnotherScoreIsPresent()
    {
        Room.Users.Single(u => u.UserID == USER_ID_2).State = MultiplayerUserState.Results;
        ((ResultsStage)MatchController.Stage).BaseDamage = 0;
        var polls = 0;
        Database.Setup(db => db.GetAllScoresForPlaylistItem(It.IsAny<long>()))
                .Returns<long>(_ => Task.FromResult<IEnumerable<SoloScore>>(++polls == 1
                    ? [new SoloScore { user_id = USER_ID, total_score = 500_000 }]
                    : [new SoloScore { user_id = USER_ID, total_score = 500_000 },
                       new SoloScore { user_id = USER_ID_2, total_score = 250_000 }]));
        await MatchController.Stage.Enter();
        Assert.Equal(2, polls);
        Assert.Equal(250_000, User2State.DamageInfo!.RawDamage);
    }

    [Fact]
    public async Task ResultsDoNotWaitForAQuitter()
    {
        Room.Users.Single(u => u.UserID == USER_ID).State = MultiplayerUserState.FinishedPlay;
        Database.Invocations.Clear();
        Database.Setup(db => db.GetAllScoresForPlaylistItem(It.IsAny<long>()))
                .ReturnsAsync([new SoloScore { user_id = USER_ID, total_score = 500_000 }]);
        await MatchController.Stage.Enter();
        Database.Verify(db => db.GetAllScoresForPlaylistItem(It.IsAny<long>()), Times.Once());
    }
}
