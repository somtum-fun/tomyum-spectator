// Added by TomYum's build of osu-server-spectator (Dockerfile).
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;
using osu.Game.Beatmaps;
using osu.Game.Beatmaps.Formats;
using osu.Game.Beatmaps.Legacy;
using osu.Game.IO;
using osu.Game.Online.API;
using osu.Game.Online.Metadata;
using osu.Game.Online.Spectator;
using osu.Game.Replays.Legacy;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Objects;
using osu.Game.Rulesets.Scoring;
using osu.Game.Scoring;
using osu.Game.Users;
using osu.Server.Spectator.Database;
using osu.Server.Spectator.Entities;
using osu.Server.Spectator.Hubs.Metadata;
using StackExchange.Redis;

namespace osu.Server.Spectator.Hubs.Spectator
{
    /// <summary>
    /// Experimental: osu!lazer players watch osu!(stable) players. A TumThai client with "Show osu!(stable) players"
    /// on calls <c>TomYumWatchStablePlayers(true)</c> on MetadataHub; only those clients get the stable players
    /// (in the online list while they watch it, and their stable friends always), and only their users may
    /// spectate them. TomYum's <c>tomyum.stable-spectate</c> plugin keeps <see cref="PLAYERS_KEY"/> (the stable
    /// players online) and publishes the watched players' frame bundles on <see cref="FRAMES_CHANNEL"/>; this
    /// service keeps <see cref="WATCHED_KEY"/> (who is watched: TomYum's bot then spectates them, so their client
    /// streams its frames) and passes the frames to the watchers as lazer frames (the same replay frames, the mods
    /// as lazer's plus Classic, the score so far). A player also online on lazer shows lazer's own presence and is spectated on lazer only: the bridge stays out (StartWatching, frames).
    /// SpectatorHub (StartWatchingUser, EndWatchingUser, clean-up) and MetadataHub (TomYumWatchStablePlayers,
    /// Begin/EndWatchingUserPresence, clean-up) call in through the static methods.
    /// </summary>
    public sealed class TomYumStableSpectate : BackgroundService
    {
        public const string NODES_KEY = "tomyum:stable-spectate:nodes";
        public const string PLAYERS_KEY = "tomyum:stable-spectate:players";
        public const string SPECTATOR_NODES_KEY = "tomyum:stable-spectate:spectator-nodes";
        public const string WATCHED_KEY = "tomyum:stable-spectate:watched";
        public const string FRAMES_CHANNEL = "tomyum:stable-spectate:frames";
        public const string WAKE_CHANNEL = "tomyum:stable-spectate:wake";

        /// <summary>Who on lazer watches each stable player (<c>{"player id": [watcher ids]}</c>), so the player's client can show them.</summary>
        public const string WATCHERS_KEY = "tomyum:stable-spectate:watchers";

        private const string playing_verb = "Playing on osu!(stable) (experimental)";
        private const long node_stale_ms = 12_000;
        private const int max_beatmap_cache = 512;
        private const int max_osu_bytes = 4 * 1024 * 1024;

        private static readonly string instance_id = $"{Environment.MachineName}:{Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture)[..8]}";
        private static readonly TimeSpan interval = TimeSpan.FromSeconds(2);
        private static readonly JsonSerializerOptions json = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        private static readonly HttpClient beatmap_http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        private static readonly string beatmap_url_template = Environment.GetEnvironmentVariable("TOMYUM_BEATMAP_URL") ?? "http://server:8080/osu/{0}";

        private static readonly ConcurrentDictionary<int, ConcurrentDictionary<string, int>> watchers = new ConcurrentDictionary<int, ConcurrentDictionary<string, int>>();
        private static readonly ConcurrentDictionary<int, SpectatorState> plays = new ConcurrentDictionary<int, SpectatorState>();

        // The last frame time sent to the watchers of each play: an older frame (stable sometimes repeats or reorders a
        // few) is dropped, as lazer's replay can't go back in time.
        private static readonly ConcurrentDictionary<int, float> last_frame_time = new ConcurrentDictionary<int, float>();
        private static readonly ConcurrentDictionary<int, float> first_frame_time = new ConcurrentDictionary<int, float>();
        private static readonly ConcurrentDictionary<int, (float X, float Y)> last_cursor = new ConcurrentDictionary<int, (float X, float Y)>();
        private static readonly ConcurrentDictionary<int, StableScore> last_score = new ConcurrentDictionary<int, StableScore>();
        private static readonly ConcurrentDictionary<int, FrameDataBundle> last_seed_bundle = new ConcurrentDictionary<int, FrameDataBundle>();
        private static readonly ConcurrentDictionary<int, CancellationTokenSource> pending_pass_cts = new ConcurrentDictionary<int, CancellationTokenSource>();
        private static readonly ConcurrentDictionary<string, BeatmapSummary?> beatmap_summaries = new ConcurrentDictionary<string, BeatmapSummary?>(StringComparer.Ordinal);

        // When each play's last bundle came. A play whose player stopped playing isn't quit until none has come for a while:
        // stable's status changes before its last bundle (passed or failed) arrives, and that bundle gives lazer the results.
        private static readonly ConcurrentDictionary<int, DateTimeOffset> last_bundle_at = new ConcurrentDictionary<int, DateTimeOffset>();
        private static readonly TimeSpan last_bundle_wait = TimeSpan.FromSeconds(10);
        private static readonly ConcurrentDictionary<string, Subscriber> subscribers = new ConcurrentDictionary<string, Subscriber>();
        private static readonly SemaphoreSlim sending = new SemaphoreSlim(1, 1);
        private static readonly SemaphoreSlim watcher_sync_lock = new SemaphoreSlim(1, 1);
        private static volatile Dictionary<int, StablePlayer> players = new Dictionary<int, StablePlayer>();
        private static volatile Dictionary<int, UserPresence> shown = new Dictionary<int, UserPresence>();
        private static DateTimeOffset friendsReadAt = DateTimeOffset.MinValue;

        private static IConnectionMultiplexer? shared_redis;
        private static IHubContext<SpectatorHub>? spectatorHub;
        private static IHubContext<MetadataHub>? metadataHub;
        private static EntityStore<MetadataClientState>? metadataStore;

        static TomYumStableSpectate()
        {
            LegacyBeatmapDecoder.Register();
        }

        private readonly IConnectionMultiplexer redis;
        private readonly IDatabaseFactory databaseFactory;

        public TomYumStableSpectate(IConnectionMultiplexer redis, IDatabaseFactory databaseFactory, IHubContext<SpectatorHub> spectatorHub,
                                    IHubContext<MetadataHub> metadataHub, EntityStore<MetadataClientState> metadataStore)
        {
            this.redis = redis;
            this.databaseFactory = databaseFactory;
            shared_redis = redis;
            TomYumStableSpectate.spectatorHub = spectatorHub;
            TomYumStableSpectate.metadataHub = metadataHub;
            TomYumStableSpectate.metadataStore = metadataStore;
        }

        /// <summary>SpectatorHub.StartWatchingUser: a lazer player starts watching <paramref name="userId"/>.</summary>
        public static async Task StartWatching(string connectionId, int watcherUserId, int userId)
        {
            try
            {
                if (!players.TryGetValue(userId, out var player) || !subscribers.Values.Any(s => s.Enabled && s.UserId == watcherUserId))
                    return;
                // Online on lazer too: the watcher gets lazer's own play (SpectatorHub), never the stable one alongside it.
                if (onLazer(userId))
                    return;

                watchers.GetOrAdd(userId, _ => new ConcurrentDictionary<string, int>())[connectionId] = watcherUserId;
                _ = pushWatchersNowAsync();

                // Mid-play: the watcher gets the play now, and its frames once the bot has joined.
                var state = plays.TryGetValue(userId, out var current)
                    ? current
                    : (player.Playing && player.BeatmapId > 0 ? begin(userId, player) : null);
                if (state != null && spectatorHub != null)
                {
                    await spectatorHub.Clients.Client(connectionId).SendAsync(nameof(ISpectatorClient.UserBeganPlaying), userId, state);
                    if (last_seed_bundle.TryGetValue(userId, out var seed))
                        await spectatorHub.Clients.Client(connectionId).SendAsync(nameof(ISpectatorClient.UserSentFrames), userId, seed);
                }
            }
            catch (Exception e)
            {
                Console.WriteLine($"TomYum stable spectate: watching {userId} failed: {e.Message}");
            }
        }

        /// <summary>SpectatorHub.EndWatchingUser and a connection's clean-up.</summary>
        public static void EndWatching(string connectionId, int userId)
        {
            if (watchers.TryGetValue(userId, out var set) && set.TryRemove(connectionId, out _))
            {
                if (set.IsEmpty)
                    watchers.TryRemove(userId, out _);
                _ = pushWatchersNowAsync();
            }
        }

        private static async Task pushWatchersNowAsync()
        {
            var mux = shared_redis;
            if (mux == null)
                return;

            await watcher_sync_lock.WaitAsync();
            try
            {
                var db = mux.GetDatabase();
                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await writeLocalWatchersAndMerge(db, nowMs);
                await mux.GetSubscriber().PublishAsync(RedisChannel.Literal(WAKE_CHANNEL), "1", CommandFlags.FireAndForget);
            }
            catch (Exception e)
            {
                Console.WriteLine($"TomYum stable spectate: immediate watcher sync failed: {e.Message}");
            }
            finally
            {
                watcher_sync_lock.Release();
            }
        }

        /// <summary>MetadataHub.TomYumWatchStablePlayers: a client turns "Show osu!(stable) players" on or off.</summary>
        public static async Task SetEnabled(string connectionId, int userId, bool enabled)
        {
            var subscriber = subscribers.GetOrAdd(connectionId, _ => new Subscriber(userId));
            subscriber.Enabled = enabled;
            if (enabled)
                subscriber.FriendsStale = true;
            await sendTo(connectionId, subscriber);
        }

        /// <summary>MetadataHub.BeginWatchingUserPresence / EndWatchingUserPresence.</summary>
        public static async Task SetWatchingAll(string connectionId, int userId, bool watching)
        {
            var subscriber = subscribers.GetOrAdd(connectionId, _ => new Subscriber(userId));
            subscriber.WatchingAll = watching;
            if (!watching)
                subscriber.SentAll.Clear(); // the client forgets the online list itself
            await sendTo(connectionId, subscriber);
        }

        /// <summary>MetadataHub's clean-up of a connection.</summary>
        public static void Forget(string connectionId) => subscribers.TryRemove(connectionId, out _);

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                // One bundle at a time, in the order they came: two handled at once could reach the watchers swapped, and lazer
                // can't play frames that go back in time (FramedReplayInputHandler throws).
                var queue = await redis.GetSubscriber().SubscribeAsync(RedisChannel.Literal(FRAMES_CHANNEL));
                queue.OnMessage(message => onFrames(message.Message));
            }
            catch (Exception e) when (e is RedisException or TimeoutException)
            {
                Console.WriteLine($"TomYum stable spectate: subscribing failed: {e.Message}");
            }

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await tick();
                }
                catch (Exception e)
                {
                    Console.WriteLine($"TomYum stable spectate: {e.GetType().Name}: {e.Message}");
                }

                await Task.Delay(interval, stoppingToken);
            }
        }

        public override async Task StopAsync(CancellationToken cancellationToken)
        {
            await base.StopAsync(cancellationToken);

            try
            {
                var db = redis.GetDatabase();
                await db.HashDeleteAsync(SPECTATOR_NODES_KEY, instance_id);
                await publishMergedWatchers(db, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            }
            catch (Exception)
            {
            }
        }

        private async Task tick()
        {
            var db = redis.GetDatabase();
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            var next = await readOnlinePlayers(db, nowMs);
            players = next;

            // Plays that ended without a last bundle (the bot left, the player stopped): finished for the watchers.
            foreach (int userId in plays.Keys)
            {
                if (!next.TryGetValue(userId, out var p) || !p.Playing)
                {
                    if (last_bundle_at.TryGetValue(userId, out var at) && DateTimeOffset.UtcNow - at < last_bundle_wait)
                        continue;

                    Console.WriteLine($"TomYum stable spectate: {userId} stopped playing (status {p?.Action}) with no last bundle: quit");
                    await finish(userId, SpectatedUserState.Quit);
                }
            }

            // Watchers of a player who's gone: nothing more to watch.
            foreach (int userId in watchers.Keys.Where(id => !next.ContainsKey(id)).ToList())
                watchers.TryRemove(userId, out _);

            await watcher_sync_lock.WaitAsync();
            try
            {
                await writeLocalWatchersAndMerge(db, nowMs);
            }
            finally
            {
                watcher_sync_lock.Release();
            }

            shown = presences(next);

            // Friends lists: read again every minute (and right after a client turns it on).
            bool readAll = DateTimeOffset.UtcNow - friendsReadAt > TimeSpan.FromMinutes(1);
            if (readAll)
                friendsReadAt = DateTimeOffset.UtcNow;
            foreach (var subscriber in subscribers.Values.Where(s => s.Enabled && (readAll || s.FriendsStale)))
            {
                using (var database = databaseFactory.GetInstance())
                    subscriber.Friends = new HashSet<int>(await database.GetUserFriendsAsync(subscriber.UserId));
                subscriber.FriendsStale = false;
            }

            foreach (var (connectionId, subscriber) in subscribers)
                await sendTo(connectionId, subscriber);
        }

        private static Dictionary<int, UserPresence> presences(Dictionary<int, StablePlayer> stablePlayers)
        {
            var result = new Dictionary<int, UserPresence>();

            foreach (var (userId, player) in stablePlayers)
            {
                // On lazer as well: lazer's own presence is the one shown.
                if (onLazer(userId))
                    continue;

                result[userId] = new UserPresence
                {
                    Status = UserStatus.Online,
                    Activity = player.Playing && player.BeatmapId > 0
                        ? new UserActivity.InSoloGame
                        {
                            BeatmapID = (int)player.BeatmapId,
                            BeatmapDisplayTitle = player.Info,
                            RulesetID = player.Mode,
                            RulesetPlayingVerb = playing_verb,
                        }
                        : null,
                };
            }

            return result;
        }

        /// <summary>Brings what a client was sent up to date: the online list (while it watches it) and its friends.</summary>
        private static async Task sendTo(string connectionId, Subscriber subscriber)
        {
            if (metadataHub == null)
                return;

            await sending.WaitAsync();

            try
            {
                var client = metadataHub.Clients.Client(connectionId);
                var current = shown;

                var wantAll = subscriber.Enabled && subscriber.WatchingAll ? current : new Dictionary<int, UserPresence>();
                foreach (var (userId, message) in diff(subscriber.SentAll, wantAll))
                    await client.SendAsync(nameof(IMetadataClient.UserPresenceUpdated), userId, message);

                var wantFriends = subscriber.Enabled
                    ? current.Where(kv => subscriber.Friends.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value)
                    : new Dictionary<int, UserPresence>();
                foreach (var (userId, message) in diff(subscriber.SentFriends, wantFriends))
                    await client.SendAsync(nameof(IMetadataClient.FriendPresenceUpdated), userId, message);
            }
            catch (Exception e)
            {
                Console.WriteLine($"TomYum stable spectate: sending presences failed: {e.Message}");
            }
            finally
            {
                sending.Release();
            }
        }

        /// <summary>The updates that turn <paramref name="sent"/> into <paramref name="want"/> (null: gone), applied to <paramref name="sent"/>.</summary>
        private static List<(int, UserPresence?)> diff(Dictionary<int, UserPresence> sent, Dictionary<int, UserPresence> want)
        {
            var updates = new List<(int, UserPresence?)>();

            foreach (var (userId, presence) in want)
            {
                if (!sent.TryGetValue(userId, out var before) || !samePresence(before, presence))
                {
                    updates.Add((userId, presence));
                    sent[userId] = presence;
                }
            }

            foreach (int userId in sent.Keys.Where(id => !want.ContainsKey(id)).ToList())
            {
                sent.Remove(userId);
                // Now on lazer: lazer's presence has gone out from MetadataHub itself, don't clear it.
                if (!onLazer(userId))
                    updates.Add((userId, null));
            }

            return updates;
        }

        private static bool samePresence(UserPresence a, UserPresence b)
        {
            var x = a.Activity as UserActivity.InSoloGame;
            var y = b.Activity as UserActivity.InSoloGame;
            if (x == null || y == null)
                return x == null && y == null;

            return x.BeatmapID == y.BeatmapID && x.RulesetID == y.RulesetID && x.BeatmapDisplayTitle == y.BeatmapDisplayTitle;
        }

        private static async Task onFrames(RedisValue message)
        {
            try
            {
                var m = JsonSerializer.Deserialize<FramesMessage>(message.ToString(), json);
                if (m == null || m.UserId <= 0 || m.UserId > int.MaxValue || spectatorHub == null)
                    return;

                int userId = (int)m.UserId;
                if (!watchers.TryGetValue(userId, out var set) || set.IsEmpty)
                    return;

                // Online on lazer as well: lazer's play is the one watched. A stable play already shown ends here, so the two
                // never mix in one watcher's view.
                if (onLazer(userId))
                {
                    if (plays.ContainsKey(userId))
                        await finish(userId, SpectatedUserState.Quit);
                    return;
                }

                // Only the watchers who asked for stable players (StartWatching), not everyone in the player's lazer group.
                var group = spectatorHub.Clients.Clients(set.Keys.ToList());

                // Fallback PassedSubmitted (Action = 9) from TomYum's ScoreSubmittedEvent: update score metadata and
                // arm a short fallback pass in case osu!(stable) did not emit a separate Action = 3 bundle.
                if (m.Action == 9)
                {
                    if (!plays.TryGetValue(userId, out var activePlay))
                        return;

                    if (m.Score != null)
                    {
                        if (last_score.TryGetValue(userId, out var prevScore))
                        {
                            last_score[userId] = new StableScore
                            {
                                Count300 = prevScore.Count300,
                                Count100 = prevScore.Count100,
                                Count50 = prevScore.Count50,
                                CountGeki = prevScore.CountGeki,
                                CountKatu = prevScore.CountKatu,
                                CountMiss = m.Score.CountMiss,
                                TotalScore = m.Score.TotalScore > 0 ? m.Score.TotalScore : prevScore.TotalScore,
                                MaxCombo = Math.Max(m.Score.MaxCombo, prevScore.MaxCombo),
                                Combo = prevScore.Combo,
                            };
                        }
                        else
                        {
                            last_score[userId] = m.Score;
                        }
                    }

                    last_bundle_at[userId] = DateTimeOffset.UtcNow;
                    scheduleFallbackPass(userId, activePlay);
                    return;
                }

                // Mid-play join: StartWatching already announced UserBeganPlaying and is waiting for the first frame bundle;
                // don't send Quit + a duplicate UserBeganPlaying when BanchoBot attaches and stable sends its initial Action=1.
                bool samePendingPlay = plays.TryGetValue(userId, out var state)
                                       && (m.BeatmapId <= 0 || state.BeatmapID == (int)m.BeatmapId)
                                       && !last_frame_time.ContainsKey(userId);

                // Detect a quick retry on the same beatmap when BanchoBot joined or polled after Action=1 was already past:
                // frame time jumps back near 0 from > 5s into the map.
                bool unannouncedRetry = !samePendingPlay
                                        && state != null
                                        && m.Action == 0
                                        && m.Frames.Length > 0
                                        && m.Frames[0].Length >= 4
                                        && last_frame_time.TryGetValue(userId, out float prevTime)
                                        && prevTime > 5000f
                                        && m.Frames[0][0] >= -5000f
                                        && m.Frames[0][0] < 5000f
                                        && m.Frames[0][0] < prevTime - 3000f;

                // A new song (retry) or a different beatmap than the play we know: start a new play for the watchers.
                if (!samePendingPlay && (m.Action == 1 || unannouncedRetry || state == null || (m.BeatmapId > 0 && state.BeatmapID != (int)m.BeatmapId)))
                {
                    if (plays.ContainsKey(userId))
                        await finish(userId, SpectatedUserState.Quit);
                    if (m.BeatmapId <= 0 || m.Action is 3 or 4 or 7 or 8)
                        return;

                    state = begin(userId, new StablePlayer { BeatmapId = m.BeatmapId, Mode = m.Mode, Mods = m.Mods, Playing = true });
                    await group.SendAsync(nameof(ISpectatorClient.UserBeganPlaying), userId, state);
                }

                if (state == null)
                    return;

                if (m.Score != null)
                    last_score[userId] = m.Score;
                var effectiveScore = m.Score ?? (last_score.TryGetValue(userId, out var cachedScore) ? cachedScore : null);

                var frames = new List<LegacyReplayFrame>();
                if (m.Frames.Length > 0)
                {
                    float last = last_frame_time.GetValueOrDefault(userId, float.MinValue);

                    foreach (var f in m.Frames.Where(f => f.Length >= 4))
                    {
                        if (f[0] < last)
                            continue;

                        last = f[0];
                        if (!first_frame_time.ContainsKey(userId))
                            first_frame_time[userId] = last;
                        last_cursor[userId] = (f[1], f[2]);
                        frames.Add(new LegacyReplayFrame(f[0], f[1], f[2], (ReplayButtonState)(int)f[3]));
                    }

                    if (frames.Count > 0)
                        last_frame_time[userId] = last;
                }

                last_bundle_at[userId] = DateTimeOffset.UtcNow;
                if (m.Action != 0)
                    Console.WriteLine($"TomYum stable spectate: {userId} bundle action {m.Action}, {m.Frames.Length} frames");

                if (m.Action == 3)
                {
                    await completePassedPlayAsync(userId, state, group, frames, effectiveScore);
                    return;
                }

                if (frames.Count > 0)
                {
                    var bundleHeader = header(state, effectiveScore, null);
                    last_seed_bundle[userId] = new FrameDataBundle(bundleHeader, new List<LegacyReplayFrame> { frames[^1] });
                    await group.SendAsync(nameof(ISpectatorClient.UserSentFrames), userId, new FrameDataBundle(bundleHeader, frames));
                }

                switch (m.Action)
                {
                    case 4:
                        await finish(userId, SpectatedUserState.Failed);
                        break;

                    case 7:
                    case 8:
                        await finish(userId, SpectatedUserState.Quit);
                        break;
                }
            }
            catch (Exception e)
            {
                Console.WriteLine($"TomYum stable spectate: frames failed: {e.Message}");
            }
        }

        private static SpectatorState begin(int userId, StablePlayer player)
        {
            var ruleset = LegacyHelper.GetRulesetFromLegacyID(player.Mode);
            var mods = ruleset.ConvertFromLegacyMods((LegacyMods)player.Mods).ToList();
            // Stable's judgements and scoring.
            if (!mods.OfType<ModClassic>().Any() && ruleset.CreateAllMods().OfType<ModClassic>().FirstOrDefault() is { } classic)
                mods.Add(classic);

            var state = new SpectatorState
            {
                BeatmapID = (int)player.BeatmapId,
                RulesetID = player.Mode,
                Mods = mods.Select(mod => new APIMod(mod)).ToArray(),
                State = SpectatedUserState.Playing,
            };
            plays[userId] = state;
            last_bundle_at[userId] = DateTimeOffset.UtcNow;
            last_frame_time.TryRemove(userId, out _);
            first_frame_time.TryRemove(userId, out _);
            last_cursor.TryRemove(userId, out _);
            last_score.TryRemove(userId, out _);
            last_seed_bundle.TryRemove(userId, out _);
            cancelFallbackPass(userId);
            if (state.BeatmapID is int bid && bid > 0)
                _ = getBeatmapSummaryAsync(bid, state.RulesetID ?? 0, state.Mods.ToArray());
            return state;
        }

        private static void cancelFallbackPass(int userId)
        {
            if (pending_pass_cts.TryRemove(userId, out var cts))
            {
                cts.Cancel();
                cts.Dispose();
            }
        }

        private static void scheduleFallbackPass(int userId, SpectatorState expectedState)
        {
            cancelFallbackPass(userId);
            var cts = new CancellationTokenSource();
            pending_pass_cts[userId] = cts;

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(1500), cts.Token);
                    if (!plays.TryGetValue(userId, out var current) || !ReferenceEquals(current, expectedState) || spectatorHub == null)
                        return;
                    if (!watchers.TryGetValue(userId, out var set) || set.IsEmpty)
                        return;

                    var group = spectatorHub.Clients.Clients(set.Keys.ToList());
                    last_score.TryGetValue(userId, out var effectiveScore);
                    Console.WriteLine($"TomYum stable spectate: {userId} completing play via submitted score fallback");
                    await completePassedPlayAsync(userId, current, group, new List<LegacyReplayFrame>(), effectiveScore);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception e)
                {
                    Console.WriteLine($"TomYum stable spectate: fallback pass failed for {userId}: {e.Message}");
                }
            });
        }

        private static async Task completePassedPlayAsync(int userId, SpectatorState state, IClientProxy group, List<LegacyReplayFrame> frames, StableScore? effectiveScore)
        {
            cancelFallbackPass(userId);

            BeatmapSummary? summary = null;
            if (state.BeatmapID is int bid && bid > 0)
                summary = await getBeatmapSummaryAsync(bid, state.RulesetID ?? 0, state.Mods.ToArray());

            bool hasJudgedBeforeEnd = first_frame_time.TryGetValue(userId, out float firstT)
                                      && (summary == null || firstT <= summary.Value.LastObjectEndTime);

            float last = last_frame_time.GetValueOrDefault(userId, float.MinValue);
            float baseTime = last == float.MinValue ? 0f : last + 1f;
            float targetEnd = summary != null
                ? Math.Max(baseTime, (float)(summary.Value.LastObjectEndTime + 500))
                : Math.Max(baseTime, (last == float.MinValue ? 1000f : last + 250f));

            var cursor = last_cursor.TryGetValue(userId, out var pos) ? pos : (256f, 192f);
            if (frames.Count == 0 || frames[^1].Time < targetEnd)
            {
                frames.Add(new LegacyReplayFrame(targetEnd, cursor.Item1, cursor.Item2, ReplayButtonState.None));
                last_frame_time[userId] = targetEnd;
            }

            var finalHeader = header(state, effectiveScore, hasJudgedBeforeEnd ? summary?.MaxHits : null);
            await group.SendAsync(nameof(ISpectatorClient.UserSentFrames), userId, new FrameDataBundle(finalHeader, frames));
            await finish(userId, SpectatedUserState.Passed);
        }

        private static async Task finish(int userId, SpectatedUserState how)
        {
            cancelFallbackPass(userId);
            last_bundle_at.TryRemove(userId, out _);
            last_frame_time.TryRemove(userId, out _);
            first_frame_time.TryRemove(userId, out _);
            last_cursor.TryRemove(userId, out _);
            last_score.TryRemove(userId, out _);
            last_seed_bundle.TryRemove(userId, out _);
            if (!plays.TryRemove(userId, out var state) || spectatorHub == null)
                return;

            state.State = how;
            if (watchers.TryGetValue(userId, out var set) && !set.IsEmpty)
                await spectatorHub.Clients.Clients(set.Keys.ToList()).SendAsync(nameof(ISpectatorClient.UserFinishedPlaying), userId, state);
        }

        /// <summary>Whether <paramref name="userId"/> is online on lazer (MetadataHub has their presence).</summary>
        private static bool onLazer(int userId) => metadataStore?.GetEntityUnsafe(userId)?.ToUserPresence() != null;

        private static readonly ConcurrentDictionary<int, ScoreProcessor> score_processors = new ConcurrentDictionary<int, ScoreProcessor>();

        /// <summary>
        /// The frame header for a stable score frame. Lazer recomputes the shown score and accuracy from
        /// <see cref="ScoreProcessorStatistics"/> (ScoreProcessor.ResetFromReplayFrame), so those are filled in from
        /// stable's counts: the accuracy part exactly (lazer's base score of each judgement and of its best result),
        /// the combo part estimated (stable sends counts, not each hit's combo: one run as long as the max combo,
        /// the other hits shared out between the misses).
        /// </summary>
        private static FrameHeader header(SpectatorState state, StableScore? score, int? completeMaxHits = null)
        {
            var statistics = new Dictionary<HitResult, int>();
            var processorStatistics = new ScoreProcessorStatistics();
            double accuracy = 1;

            if (score != null)
            {
                int rulesetId = state.RulesetID ?? 0;
                // (result, count, best result, counts towards combo)
                var counts = rulesetId switch
                {
                    1 => new[]
                    {
                        (HitResult.Great, score.Count300, HitResult.Great, true),
                        (HitResult.Ok, score.Count100, HitResult.Great, true),
                        (HitResult.Miss, score.CountMiss, HitResult.Great, true),
                    },
                    2 => new[]
                    {
                        (HitResult.Great, score.Count300, HitResult.Great, true),
                        (HitResult.LargeTickHit, score.Count100, HitResult.LargeTickHit, true),
                        (HitResult.SmallTickHit, score.Count50, HitResult.SmallTickHit, false),
                        (HitResult.SmallTickMiss, score.CountKatu, HitResult.SmallTickHit, false),
                        (HitResult.Miss, score.CountMiss, HitResult.Great, true),
                    },
                    3 => new[]
                    {
                        (HitResult.Perfect, score.CountGeki, HitResult.Perfect, true),
                        (HitResult.Great, score.Count300, HitResult.Perfect, true),
                        (HitResult.Good, score.CountKatu, HitResult.Perfect, true),
                        (HitResult.Ok, score.Count100, HitResult.Perfect, true),
                        (HitResult.Meh, score.Count50, HitResult.Perfect, true),
                        (HitResult.Miss, score.CountMiss, HitResult.Perfect, true),
                    },
                    _ => new[]
                    {
                        (HitResult.Great, score.Count300, HitResult.Great, true),
                        (HitResult.Ok, score.Count100, HitResult.Great, true),
                        (HitResult.Meh, score.Count50, HitResult.Great, true),
                        (HitResult.Miss, score.CountMiss, HitResult.Great, true),
                    },
                };

                var processor = score_processors.GetOrAdd(rulesetId, id => LegacyHelper.GetRulesetFromLegacyID(id).CreateScoreProcessor());
                int comboHits = 0;
                double comboBase = 0;

                foreach (var (result, count, best, combo) in counts)
                {
                    statistics[result] = count;
                    if (count <= 0)
                        continue;

                    if (best.AffectsAccuracy())
                    {
                        processorStatistics.MaximumBaseScore += (double)processor.GetBaseScoreForResult(best) * count;
                        processorStatistics.AccuracyJudgementCount += count;
                    }

                    if (result.AffectsAccuracy())
                        processorStatistics.BaseScore += (double)processor.GetBaseScoreForResult(result) * count;

                    if (combo && result.IsHit())
                    {
                        comboHits += count;
                        comboBase += (double)processor.GetBaseScoreForResult(best) * count;
                    }
                }

                accuracy = ratio(processorStatistics.BaseScore, processorStatistics.MaximumBaseScore);
                processorStatistics.ComboPortion = comboPortion(comboHits, comboHits > 0 ? comboBase / comboHits : 0, score.MaxCombo, score.CountMiss);
            }

            if (completeMaxHits is int maxHits && maxHits > 0)
            {
                int currentJudged = statistics.Values.Sum();
                if (maxHits > currentJudged)
                    statistics[HitResult.IgnoreHit] = maxHits - currentJudged;
            }

            return new FrameHeader(
                score?.TotalScore ?? 0,
                accuracy,
                score?.Combo ?? 0,
                score?.MaxCombo ?? 0,
                statistics,
                processorStatistics,
                DateTimeOffset.Now,
                state.Mods.ToArray(),
                null,
                null);
        }

        /// <summary>
        /// Lazer's combo portion (base score × combo^0.5 for each hit) for <paramref name="hits"/> hits: one run of
        /// <paramref name="maxCombo"/>, the rest in equal runs between the misses.
        /// </summary>
        private static double comboPortion(int hits, double baseScore, int maxCombo, int misses)
        {
            static double run(int length)
            {
                if (length <= 0)
                    return 0;
                const int exactCutoff = 64;
                double sum = 0;
                int limit = Math.Min(length, exactCutoff);
                for (int c = 1; c <= limit; c++)
                    sum += Math.Pow(c, ScoreProcessor.COMBO_EXPONENT);
                if (length <= exactCutoff)
                    return sum;
                const double p = ScoreProcessor.COMBO_EXPONENT;
                static double antideriv(double n) =>
                    Math.Pow(n, p + 1) / (p + 1) + 0.5 * Math.Pow(n, p) + (p / 12.0) * Math.Pow(n, p - 1);
                return sum + antideriv(length) - antideriv(exactCutoff);
            }

            hits = Math.Max(0, hits);
            int longest = Math.Clamp(maxCombo, 0, hits);
            int rest = hits - longest;
            int otherRuns = Math.Max(1, misses);
            double total = run(longest);
            if (rest > 0)
                total += otherRuns * run(rest / otherRuns) + run(rest % otherRuns);

            return total * baseScore;
        }

        private static double ratio(double hit, double total) => total > 0 ? hit / total : 1;

        private static async Task<Dictionary<int, StablePlayer>> readOnlinePlayers(IDatabase db, long nowMs)
        {
            var nodeEntries = await db.HashGetAllAsync(NODES_KEY);
            if (nodeEntries.Length > 0)
            {
                var merged = new Dictionary<int, (long AtUnixMs, StablePlayer Player)>();
                var stale = new List<RedisValue>();

                foreach (var entry in nodeEntries)
                {
                    if (entry.Value.IsNullOrEmpty)
                    {
                        stale.Add(entry.Name);
                        continue;
                    }

                    GameNodeSnapshot? snap;
                    try
                    {
                        snap = JsonSerializer.Deserialize<GameNodeSnapshot>(entry.Value.ToString(), json);
                    }
                    catch (JsonException)
                    {
                        stale.Add(entry.Name);
                        continue;
                    }

                    if (snap == null || nowMs - snap.AtUnixMs > node_stale_ms)
                    {
                        stale.Add(entry.Name);
                        continue;
                    }

                    if (snap.Players == null)
                        continue;

                    foreach (var (k, v) in snap.Players)
                    {
                        if (!int.TryParse(k, NumberStyles.None, CultureInfo.InvariantCulture, out int uid))
                            continue;
                        if (!merged.TryGetValue(uid, out var prev) || snap.AtUnixMs >= prev.AtUnixMs)
                            merged[uid] = (snap.AtUnixMs, v);
                    }
                }

                if (stale.Count > 0)
                    await db.HashDeleteAsync(NODES_KEY, stale.ToArray(), CommandFlags.FireAndForget);

                if (merged.Count > 0 || nodeEntries.Length > stale.Count)
                    return merged.ToDictionary(kv => kv.Key, kv => kv.Value.Player);
            }

            var raw = await db.StringGetAsync(PLAYERS_KEY);
            return raw.IsNullOrEmpty
                ? new Dictionary<int, StablePlayer>()
                : (JsonSerializer.Deserialize<Dictionary<string, StablePlayer>>(raw.ToString(), json) ?? new Dictionary<string, StablePlayer>())
                  .Where(kv => int.TryParse(kv.Key, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                  .ToDictionary(kv => int.Parse(kv.Key, CultureInfo.InvariantCulture), kv => kv.Value);
        }

        private static async Task writeLocalWatchersAndMerge(IDatabase db, long nowMs)
        {
            int[] localWatched = watchers.Where(kv => !kv.Value.IsEmpty).Select(kv => kv.Key).ToArray();
            var localWatcherIds = watchers.Where(kv => !kv.Value.IsEmpty)
                                          .ToDictionary(kv => kv.Key.ToString(CultureInfo.InvariantCulture), kv => kv.Value.Values.Distinct().ToArray());
            var specSnapshot = JsonSerializer.Serialize(new SpectatorNodeSnapshot
            {
                AtUnixMs = nowMs,
                Watched = localWatched,
                Watchers = localWatcherIds,
            });
            await db.HashSetAsync(SPECTATOR_NODES_KEY, instance_id, specSnapshot);
            await db.KeyExpireAsync(SPECTATOR_NODES_KEY, TimeSpan.FromSeconds(30), CommandFlags.FireAndForget);
            await publishMergedWatchers(db, nowMs);
        }

        private static async Task<BeatmapSummary?> getBeatmapSummaryAsync(int beatmapId, int rulesetId, APIMod[] apiMods)
        {
            string modKey = string.Join(',', apiMods.Select(m => m.Acronym).OrderBy(a => a, StringComparer.Ordinal));
            string cacheKey = $"{beatmapId}:{rulesetId}:{modKey}";
            if (beatmap_summaries.TryGetValue(cacheKey, out var cached))
                return cached;

            try
            {
                string url = string.Format(CultureInfo.InvariantCulture, beatmap_url_template, beatmapId);
                using var response = await beatmap_http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
                if (!response.IsSuccessStatusCode)
                    return null;

                await using var netStream = await response.Content.ReadAsStreamAsync();
                using var ms = new MemoryStream();
                byte[] buffer = new byte[16 * 1024];
                int total = 0;
                int read;
                while ((read = await netStream.ReadAsync(buffer.AsMemory(0, buffer.Length))) > 0)
                {
                    total += read;
                    if (total > max_osu_bytes)
                        return null;
                    ms.Write(buffer, 0, read);
                }
                ms.Position = 0;

                if (ms.Length == 0)
                    return null;

                using var reader = new LineBufferedReader(ms);
                var decoder = osu.Game.Beatmaps.Formats.Decoder.GetDecoder<Beatmap>(reader);
                var rawBeatmap = decoder.Decode(reader);

                var ruleset = LegacyHelper.GetRulesetFromLegacyID(rulesetId);
                var mods = apiMods.Select(m => m.ToMod(ruleset)).ToArray();
                var playable = new FlatWorkingBeatmap(rawBeatmap).GetPlayableBeatmap(ruleset.RulesetInfo, mods);

                var processor = ruleset.CreateScoreProcessor();
                processor.Mods.Value = mods;
                processor.ApplyBeatmap(playable);

                int maxHits = processor.MaximumStatistics.Values.Sum();
                double lastObjectEnd = playable.HitObjects.Count > 0
                    ? playable.HitObjects.Max(h => h.GetEndTime())
                    : 0;

                var summary = new BeatmapSummary(maxHits, lastObjectEnd);
                if (beatmap_summaries.Count >= max_beatmap_cache)
                    beatmap_summaries.Clear();
                beatmap_summaries[cacheKey] = summary;
                return summary;
            }
            catch (Exception e)
            {
                Console.WriteLine($"TomYum stable spectate: beatmap {beatmapId} summary failed: {e.Message}");
                return null;
            }
        }

        private readonly record struct BeatmapSummary(int MaxHits, double LastObjectEndTime);

        private static async Task publishMergedWatchers(IDatabase db, long nowMs)
        {
            var entries = await db.HashGetAllAsync(SPECTATOR_NODES_KEY);
            var mergedWatched = new HashSet<int>();
            var mergedWatchers = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
            var stale = new List<RedisValue>();

            foreach (var entry in entries)
            {
                if (entry.Value.IsNullOrEmpty)
                {
                    stale.Add(entry.Name);
                    continue;
                }

                SpectatorNodeSnapshot? snap;
                try
                {
                    snap = JsonSerializer.Deserialize<SpectatorNodeSnapshot>(entry.Value.ToString(), json);
                }
                catch (JsonException)
                {
                    stale.Add(entry.Name);
                    continue;
                }

                if (snap == null || nowMs - snap.AtUnixMs > node_stale_ms)
                {
                    stale.Add(entry.Name);
                    continue;
                }

                if (snap.Watched != null)
                {
                    foreach (int uid in snap.Watched)
                        mergedWatched.Add(uid);
                }

                if (snap.Watchers != null)
                {
                    foreach (var (k, ids) in snap.Watchers)
                    {
                        if (ids == null || ids.Length == 0)
                            continue;
                        if (!mergedWatchers.TryGetValue(k, out var set))
                            mergedWatchers[k] = set = new HashSet<int>();
                        foreach (int wid in ids)
                            set.Add(wid);
                    }
                }
            }

            if (stale.Count > 0)
                await db.HashDeleteAsync(SPECTATOR_NODES_KEY, stale.ToArray(), CommandFlags.FireAndForget);

            await db.StringSetAsync(WATCHED_KEY, JsonSerializer.Serialize(mergedWatched.ToArray()), TimeSpan.FromSeconds(12));
            await db.StringSetAsync(
                WATCHERS_KEY,
                JsonSerializer.Serialize(mergedWatchers.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray(), StringComparer.Ordinal)),
                TimeSpan.FromSeconds(12));
        }

        public sealed class GameNodeSnapshot
        {
            public long AtUnixMs { get; set; }
            public Dictionary<string, StablePlayer>? Players { get; set; }
        }

        public sealed class SpectatorNodeSnapshot
        {
            public long AtUnixMs { get; set; }
            public int[]? Watched { get; set; }
            public Dictionary<string, int[]>? Watchers { get; set; }
        }

        /// <summary>A MetadataHub connection that asked for stable players (or watches the online list).</summary>
        private sealed class Subscriber
        {
            public readonly int UserId;
            public bool Enabled;
            public bool WatchingAll;
            public bool FriendsStale;
            public HashSet<int> Friends = new HashSet<int>();
            public readonly Dictionary<int, UserPresence> SentAll = new Dictionary<int, UserPresence>();
            public readonly Dictionary<int, UserPresence> SentFriends = new Dictionary<int, UserPresence>();

            public Subscriber(int userId)
            {
                UserId = userId;
            }
        }

        /// <summary>One stable player online in <see cref="PLAYERS_KEY"/> (the plugin's PlayerEntry).</summary>
        public sealed class StablePlayer
        {
            public string Username { get; set; } = string.Empty;
            public bool Playing { get; set; }
            public byte Action { get; set; }
            public string Info { get; set; } = string.Empty;
            public long BeatmapId { get; set; }
            public int Mode { get; set; }
            public uint Mods { get; set; }
        }

        /// <summary>One message on <see cref="FRAMES_CHANNEL"/> (the plugin's FramesMessage).</summary>
        public sealed class FramesMessage
        {
            public long UserId { get; set; }
            public long BeatmapId { get; set; }
            public int Mode { get; set; }
            public uint Mods { get; set; }
            public byte Action { get; set; }
            public float[][] Frames { get; set; } = Array.Empty<float[]>();
            public StableScore? Score { get; set; }
        }

        /// <summary>The score frame's counts (the plugin's StableScore).</summary>
        public sealed class StableScore
        {
            public int Count300 { get; set; }
            public int Count100 { get; set; }
            public int Count50 { get; set; }
            public int CountGeki { get; set; }
            public int CountKatu { get; set; }
            public int CountMiss { get; set; }
            public long TotalScore { get; set; }
            public int MaxCombo { get; set; }
            public int Combo { get; set; }
        }
    }
}
