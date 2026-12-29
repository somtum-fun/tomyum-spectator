# ppy's osu-server-spectator (multiplayer, spectating, online presence, lazer replays) for TomYum.
# Built from ppy's source with a few changes (see README.md): the database password comes from DB_PASS, and lazer
# replays are written to a local folder (mounted
# as the website's public/uploads/replay, where osu-web's "local-replay" disk reads them) instead
# of Amazon S3, which ppy's build always uses. See TomYum docs/lazer.md.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build-env
ARG SPECTATOR_REPO=https://github.com/ppy/osu-server-spectator
ARG SPECTATOR_REF=b6464981751527a632c04ef8518d37394b75fd64
RUN git clone "$SPECTATOR_REPO" /src && git -C /src checkout "$SPECTATOR_REF"
WORKDIR /src/osu.Server.Spectator
# ppy's packages are on 10.0.13 (October 2026's fixes), but ppy.osu.Game still brings MessagePack 3.1.8:
# 3.1.9 fixes a denial of service (CVE-2026-92707), 3.1.10 a ReDoS.
# The game packages, pinned: server and clients move to a new lazer release together (somtum-dev-46). NuGet has no
# package for every lazer release, so this is the newest published one that behaves like the clients (1124.0 changes
# the legacy max-score estimate, dac23f461e). ppy's spectator may be on a newer tag.
ARG OSU_GAME_VERSION=2026.1026.0
RUN for p in ppy.osu.Game ppy.osu.Game.Rulesets.Osu ppy.osu.Game.Rulesets.Taiko ppy.osu.Game.Rulesets.Catch ppy.osu.Game.Rulesets.Mania; do \
        dotnet add package "$p" --version "$OSU_GAME_VERSION" || exit 1; done
RUN dotnet add package MessagePack --version 3.1.12
# MySqlConnector 2.6.1 fixes a password leak in zero-configuration TLS (GHSA-473q-m89c-ghf8). AutoMapper stays on osu.Game's 13.0.1 (MIT), as in TomYum.
RUN dotnet add package MySqlConnector --version 2.6.2
RUN grep -q 'IScoreStorage, S3ScoreStorage>' Extensions/ServiceCollectionExtensions.cs \
    && sed -i 's/IScoreStorage, S3ScoreStorage>/IScoreStorage, FileScoreStorage>/' Extensions/ServiceCollectionExtensions.cs
# ppy's build connects to MySQL without a password (their deployment authenticates otherwise):
# take it from DB_PASS, like ppy's score processor does.
RUN grep -q 'User ID={AppSettings.DatabaseUser};' Database/DatabaseAccess.cs \
    && sed -i 's/User ID={AppSettings.DatabaseUser};/User ID={AppSettings.DatabaseUser};Password={System.Environment.GetEnvironmentVariable("DB_PASS")};/' Database/DatabaseAccess.cs
# Publish lazer presence to Redis for TomYum (online lists, the website's online graph).
COPY TomYumPresencePublisher.cs Hubs/Metadata/TomYumPresencePublisher.cs
RUN grep -q '.AddHostedService<MultiplayerRoomLifetimeBackgroundService>();' Extensions/ServiceCollectionExtensions.cs     && sed -i 's/.AddHostedService<MultiplayerRoomLifetimeBackgroundService>();/.AddHostedService<MultiplayerRoomLifetimeBackgroundService>().AddHostedService<TomYumPresencePublisher>();/' Extensions/ServiceCollectionExtensions.cs
# Tell TomYum whether a lazer play was paused (osu!dan's "no pausing"): see TomYumPauseTracker.cs.
COPY TomYumPauseTracker.cs Hubs/Spectator/TomYumPauseTracker.cs
RUN grep -q 'usage.Item.ScoreTokens.Add(scoreToken.Value);' Hubs/Spectator/SpectatorHub.cs \
    && grep -q 'await scoreBuffer.UpdateAsync(scoreToken.Value, data);' Hubs/Spectator/SpectatorHub.cs \
    && grep -q 'var score = await scoreBuffer.DequeueAsync(scoreToken.Value);' Hubs/Spectator/SpectatorHub.cs \
    && sed -i -e 's/usage.Item.ScoreTokens.Add(scoreToken.Value);/usage.Item.ScoreTokens.Add(scoreToken.Value); TomYumPauseTracker.Begin(scoreToken.Value, state);/' \
        -e 's/await scoreBuffer.UpdateAsync(scoreToken.Value, data);/await scoreBuffer.UpdateAsync(scoreToken.Value, data); TomYumPauseTracker.Frames(scoreToken.Value, data);/' \
        -e 's/var score = await scoreBuffer.DequeueAsync(scoreToken.Value);/TomYumPauseTracker.End(scoreToken.Value); var score = await scoreBuffer.DequeueAsync(scoreToken.Value);/' \
        Hubs/Spectator/SpectatorHub.cs \
    && sed -i 's/.AddHostedService<TomYumPresencePublisher>();/.AddHostedService<TomYumPresencePublisher>().AddHostedService<osu.Server.Spectator.Hubs.Spectator.TomYumPauseTracker>();/' Extensions/ServiceCollectionExtensions.cs \
    && grep -q 'TomYumPauseTracker>()' Extensions/ServiceCollectionExtensions.cs
# Custom rulesets (rulesets.info, pinned on TomYum's website) in multiplayer and spectating: see TomYumRulesets.cs.
COPY TomYumRulesets.cs TomYumRulesets.cs
RUN grep -q 'throw new UnsupportedRulesetException();' LegacyHelper.cs \
    && grep -q 'return new OsuRuleset();' LegacyHelper.cs \
    && sed -i -e 's/throw new UnsupportedRulesetException();/return TomYumRulesets.Get(id);/' \
        -e 's/return new OsuRuleset();/return new TomYumOsuRuleset();/' LegacyHelper.cs \
    && test "$(grep -rlE '[A-Za-z.]+ < 0 \|\| [A-Za-z.]+ > ILegacyRuleset.MAX_LEGACY_RULESET_ID' --include=*.cs Hubs | wc -l)" = 3 \
    && grep -rlE '[A-Za-z.]+ < 0 \|\| [A-Za-z.]+ > ILegacyRuleset.MAX_LEGACY_RULESET_ID' --include=*.cs Hubs \
       | xargs perl -0pi -e 's/\b([A-Za-z.]+) < 0 \|\| \1 > ILegacyRuleset\.MAX_LEGACY_RULESET_ID/!osu.Server.Spectator.TomYumRulesets.IsKnown($1)/g' \
    && ! grep -rq 'MAX_LEGACY_RULESET_ID' --include=*.cs Hubs \
    && grep -q 'new LegacyScoreEncoder(score.Score, new Beatmap { BeatmapVersion = item.Score.Beatmap.osu_file_version });' Storage/FileScoreStorage.cs \
    && perl -0pi -e 's/\Qvar legacyEncoder = new LegacyScoreEncoder(score.Score, new Beatmap { BeatmapVersion = item.Score.Beatmap.osu_file_version });\E\s*\Qstring filename = score.Score.ScoreInfo.OnlineID.ToString();\E\s*\Qlogger.LogInformation("Writing replay for score {scoreId} to {filename}",\E\s*\Qscore.Score.ScoreInfo.OnlineID,\E\s*\Qfilename);\E\s*\Qusing (var outStream = File.Create(Path.Combine(AppSettings.ReplaysPath, filename)))\E\s*\QlegacyEncoder.Encode(outStream);\E/var beatmap = new Beatmap { BeatmapVersion = item.Score.Beatmap.osu_file_version };\n            string filename = score.Score.ScoreInfo.OnlineID.ToString();\n\n            if (!osu.Game.Extensions.ModelExtensions.IsLegacyRuleset(score.Score.ScoreInfo.Ruleset))\n            {\n                if (!TomYumRulesets.CanEncodeCustom(score.Score, beatmap))\n                {\n                    logger.LogWarning("Skipping custom ruleset replay for score {scoreId} ({ruleset}): cannot encode",\n                        score.Score.ScoreInfo.OnlineID,\n                        score.Score.ScoreInfo.Ruleset.ShortName);\n                    return Task.CompletedTask;\n                }\n\n                logger.LogInformation("Writing custom ruleset replay for score {scoreId} ({ruleset}) to {filename}",\n                    score.Score.ScoreInfo.OnlineID,\n                    score.Score.ScoreInfo.Ruleset.ShortName,\n                    filename);\n\n                using (var outStream = File.Create(Path.Combine(AppSettings.ReplaysPath, filename)))\n                    TomYumRulesets.EncodeCustomReplay(score.Score, beatmap, outStream);\n\n                return Task.CompletedTask;\n            }\n\n            var legacyEncoder = new LegacyScoreEncoder(score.Score, beatmap);\n\n            logger.LogInformation("Writing replay for score {scoreId} to {filename}",\n                score.Score.ScoreInfo.OnlineID,\n                filename);\n\n            using (var outStream = File.Create(Path.Combine(AppSettings.ReplaysPath, filename)))\n                legacyEncoder.Encode(outStream);/s or die "FileScoreStorage patch failed"' Storage/FileScoreStorage.cs \
    && grep -q 'TomYumRulesets.EncodeCustomReplay' Storage/FileScoreStorage.cs
# Experimental: TumThai players with "Show osu!(stable) players" on see and watch osu!(stable) players, with TomYum's
# tomyum.stable-spectate plugin: see TomYumStableSpectate.cs. TumThai calls TomYumWatchStablePlayers (a method added
# to MetadataHub here); other clients never get stable players.
COPY TomYumStableSpectate.cs Hubs/Spectator/TomYumStableSpectate.cs
RUN grep -q 'Log(\$"Watching {userId}");' Hubs/Spectator/SpectatorHub.cs \
    && grep -q 'await Groups.RemoveFromGroupAsync(Context.ConnectionId, GetGroupId(userId));' Hubs/Spectator/SpectatorHub.cs \
    && grep -q 'await Clients.User(watchedUserId.ToString()).UserEndedWatching(state.Item.UserId);' Hubs/Spectator/SpectatorHub.cs \
    && grep -q 'await Groups.AddToGroupAsync(Context.ConnectionId, ONLINE_PRESENCE_WATCHERS_GROUP);' Hubs/Metadata/MetadataHub.cs \
    && test "$(grep -c 'await base.CleanUpState(state);' Hubs/Metadata/MetadataHub.cs)" = 1 \
    && grep -q '=> Groups.RemoveFromGroupAsync(Context.ConnectionId, ONLINE_PRESENCE_WATCHERS_GROUP);' Hubs/Metadata/MetadataHub.cs \
    && sed -i -e 's/Log(\$"Watching {userId}");/Log($"Watching {userId}"); await TomYumStableSpectate.StartWatching(Context.ConnectionId, Context.GetUserId(), userId);/' \
        -e 's/await Groups.RemoveFromGroupAsync(Context.ConnectionId, GetGroupId(userId));/await Groups.RemoveFromGroupAsync(Context.ConnectionId, GetGroupId(userId)); TomYumStableSpectate.EndWatching(Context.ConnectionId, userId);/' \
        -e 's/await Clients.User(watchedUserId.ToString()).UserEndedWatching(state.Item.UserId);/{ TomYumStableSpectate.EndWatching(state.Item.ConnectionId, watchedUserId); await Clients.User(watchedUserId.ToString()).UserEndedWatching(state.Item.UserId); }/' \
        Hubs/Spectator/SpectatorHub.cs \
    && sed -i -e 's/await Groups.AddToGroupAsync(Context.ConnectionId, ONLINE_PRESENCE_WATCHERS_GROUP);/await Groups.AddToGroupAsync(Context.ConnectionId, ONLINE_PRESENCE_WATCHERS_GROUP); await TomYumStableSpectate.SetWatchingAll(Context.ConnectionId, Context.GetUserId(), true);/' \
        -e 's/await base.CleanUpState(state);/await base.CleanUpState(state); TomYumStableSpectate.Forget(state.Item.ConnectionId);/' \
        -e 's/=> Groups.RemoveFromGroupAsync(Context.ConnectionId, ONLINE_PRESENCE_WATCHERS_GROUP);/{ await Groups.RemoveFromGroupAsync(Context.ConnectionId, ONLINE_PRESENCE_WATCHERS_GROUP); await TomYumStableSpectate.SetWatchingAll(Context.ConnectionId, Context.GetUserId(), false); }\n\n        public Task TomYumWatchStablePlayers(bool enabled) => TomYumStableSpectate.SetEnabled(Context.ConnectionId, Context.GetUserId(), enabled);/' \
        -e 's/public Task EndWatchingUserPresence()/public async Task EndWatchingUserPresence()/' \
        Hubs/Metadata/MetadataHub.cs \
    && sed -i 's/.AddHostedService<osu.Server.Spectator.Hubs.Spectator.TomYumPauseTracker>();/.AddHostedService<osu.Server.Spectator.Hubs.Spectator.TomYumPauseTracker>().AddHostedService<osu.Server.Spectator.Hubs.Spectator.TomYumStableSpectate>();/' Extensions/ServiceCollectionExtensions.cs \
    && grep -q 'TomYumStableSpectate>()' Extensions/ServiceCollectionExtensions.cs \
    && test "$(grep -c TomYumStableSpectate Hubs/Spectator/SpectatorHub.cs)" = 3 \
    && test "$(grep -c TomYumStableSpectate Hubs/Metadata/MetadataHub.cs)" = 4
# A player's frames reach their spectators in time order (one sending frames that go back in time would close every
# watcher's game): see TomYumFrameOrder.cs. Reset when each play begins and ends, in both the old and the V2 hub
# methods (current lazer uses V2; missing it dropped every frame and live score from a room's second map on).
COPY TomYumFrameOrder.cs Hubs/Spectator/TomYumFrameOrder.cs
RUN test "$(grep -c 'await Clients.Group(GetGroupId(Context.GetUserId())).UserSentFrames(Context.GetUserId(), data);' Hubs/Spectator/SpectatorHub.cs)" = 2 \
    && sed -i 's/await Clients.Group(GetGroupId(Context.GetUserId())).UserSentFrames(Context.GetUserId(), data);/var ordered = TomYumFrameOrder.Filter(Context.GetUserId(), data); if (ordered != null) await Clients.Group(GetGroupId(Context.GetUserId())).UserSentFrames(Context.GetUserId(), ordered);/' Hubs/Spectator/SpectatorHub.cs \
    && perl -0pi -e 's/(public async Task (?:Begin|End)PlaySession(?:V2)?\([^)]*\)\s*\{)/$1 TomYumFrameOrder.Reset(Context.GetUserId());/g' Hubs/Spectator/SpectatorHub.cs \
    && test "$(grep -c 'TomYumFrameOrder.Filter' Hubs/Spectator/SpectatorHub.cs)" = 2 \
    && test "$(grep -c 'TomYumFrameOrder.Reset' Hubs/Spectator/SpectatorHub.cs)" = 4 \
    && test "$(grep -A1 -E 'public async Task (Begin|End)PlaySession(V2)?\(' Hubs/Spectator/SpectatorHub.cs | grep -c 'TomYumFrameOrder.Reset')" = 4
# Realtime rooms a previous run left open (a restart doesn't wait for rooms to close) are closed at start, so their
# hosts can make rooms again: see TomYumOrphanedRooms.cs.
COPY TomYumOrphanedRooms.cs Hubs/Multiplayer/TomYumOrphanedRooms.cs
RUN sed -i 's/.AddHostedService<osu.Server.Spectator.Hubs.Spectator.TomYumStableSpectate>();/.AddHostedService<osu.Server.Spectator.Hubs.Spectator.TomYumStableSpectate>().AddHostedService<osu.Server.Spectator.Hubs.Multiplayer.TomYumOrphanedRooms>();/' Extensions/ServiceCollectionExtensions.cs \
    && grep -q 'TomYumOrphanedRooms>()' Extensions/ServiceCollectionExtensions.cs
# Ranked Play: the results stage waits for scores while it holds the room's lock; see patch-results-wait.pl.
COPY patch-results-wait.pl /tmp/patch-results-wait.pl
RUN f=Hubs/Multiplayer/Matchmaking/RankedPlay/Stages/ResultsStage.cs \
    && perl /tmp/patch-results-wait.pl < "$f" > "$f.new" && mv "$f.new" "$f" \
    && grep -q 'patch-results-wait.pl' "$f"
# Keep the outcome of each replay write and report expected hub rejections once.
COPY TomYumDiagnostics.cs TomYumDiagnostics.cs
COPY patch-diagnostics.diff /tmp/patch-diagnostics.diff
RUN cd /src && git apply --directory=osu.Server.Spectator /tmp/patch-diagnostics.diff
# Count calls that may transfer a recording between the live buffer and upload queue.
COPY TomYumRecordingStatus.cs TomYumRecordingStatus.cs
RUN sed -i 's/\.AddSingleton<ScoreUploader>()/.AddSingleton<ScoreUploader>().AddHostedService<TomYumRecordingStatus>()/' Extensions/ServiceCollectionExtensions.cs \
    && grep -q 'AddHostedService<TomYumRecordingStatus>' Extensions/ServiceCollectionExtensions.cs \
    && sed -i '/TomYumFrameOrder.Reset(Context.GetUserId());/a\            using var handoff = new TomYumRecordingStatus.Handoff();' Hubs/Spectator/SpectatorHub.cs \
    && test "$(grep -c 'new TomYumRecordingStatus.Handoff()' Hubs/Spectator/SpectatorHub.cs)" = 4
RUN dotnet publish -c Release -o /out && rm -rf /out/runtimes /out/osu.Game.Resources.dll

FROM mcr.microsoft.com/dotnet/aspnet:10.0
# ca-certificates: the base image's are older than Ubuntu's fix for the eMudhra CA key compromise
# (CVE-2026-111943, 20260816ubuntu0.24.04.1): upgrade them until Microsoft's image has it.
RUN apt-get update && apt-get install -y --only-upgrade ca-certificates && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build-env /out .
ENTRYPOINT ["dotnet", "osu.Server.Spectator.dll"]
