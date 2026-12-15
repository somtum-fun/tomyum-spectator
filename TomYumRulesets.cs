// TomYum: custom rulesets (rulesets.info) in lazer multiplayer and spectating.
// ppy's server knows osu!'s four rulesets only (LegacyHelper, MAX_LEGACY_RULESET_ID). TomYum's website pins custom
// rulesets (osu-web table tomyum_custom_rulesets: id 10+, the DLL's download_url and sha256, enabled): this loads the
// pinned DLL, checked against its SHA-256, into its own load context sharing the server's osu! libraries, and gives
// its ruleset the website's id, so rooms, user styles, mods and saved replays work for it as for osu!'s own.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using MySqlConnector;
using osu.Framework.Bindables;
using osu.Framework.Extensions;
using osu.Framework.Localisation;
using osu.Game.Beatmaps;
using osu.Game.Beatmaps.Formats;
using osu.Game.Configuration;
using osu.Game.Extensions;
using osu.Game.IO.Legacy;
using osu.Game.IO.Serialization;
using osu.Game.Replays.Legacy;
using osu.Game.Rulesets;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Osu;
using osu.Game.Rulesets.Osu.Mods;
using osu.Game.Rulesets.Replays;
using osu.Game.Rulesets.Replays.Types;
using osu.Game.Scoring;
using osu.Game.Scoring.Legacy;
using SharpCompress.Compressors.LZMA;

namespace osu.Server.Spectator
{
    public static class TomYumRulesets
    {
        private static readonly TimeSpan pinned_checked_every = TimeSpan.FromMinutes(1);
        private const int max_dll_bytes = 32 * 1024 * 1024;

        private static readonly HttpClient http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        private static readonly ConcurrentDictionary<string, Ruleset> by_sha256 = new ConcurrentDictionary<string, Ruleset>(StringComparer.OrdinalIgnoreCase);
        private static readonly object gate = new object();
        private static Pin[] pins = Array.Empty<Pin>();
        private static DateTime pinsAt = DateTime.MinValue;

        private sealed record Pin(int Id, string DownloadUrl, string Sha256);

        // The custom rulesets' assemblies by name. Each lives in its own load context, which Type.GetType can't see, so
        // osu!'s RulesetInfo.CreateInstance (used when a play ends, to work out its rank) gets them from here.
        private static readonly ConcurrentDictionary<string, Assembly> loaded_assemblies = new ConcurrentDictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);

        static TomYumRulesets()
        {
            AppDomain.CurrentDomain.AssemblyResolve += (_, args) =>
                loaded_assemblies.TryGetValue(new AssemblyName(args.Name).Name ?? string.Empty, out var assembly) ? assembly : null;
        }

        /// <summary>Whether <paramref name="id"/> is osu!'s or an enabled custom ruleset (no id: nothing to check).</summary>
        public static bool IsKnown(int? id) => id is null || id is >= 0 and <= 3 || pinFor(id.Value) != null;

        /// <summary>Custom ruleset <paramref name="id"/>, loaded (once per pinned DLL).</summary>
        public static Ruleset Get(int id)
        {
            var pin = pinFor(id) ?? throw new UnsupportedRulesetException();
            var ruleset = by_sha256.GetOrAdd(pin.Sha256, _ => load(pin));
            ruleset.RulesetInfo.OnlineID = id;
            return ruleset;
        }

        private static Pin? pinFor(int id)
        {
            if (id < 10)
                return null;

            lock (gate)
            {
                if (DateTime.UtcNow - pinsAt > pinned_checked_every)
                {
                    try
                    {
                        using var connection = new MySqlConnection(
                            $"Server={AppSettings.DatabaseHost};Port={AppSettings.DatabasePort};Database=osu;User ID={AppSettings.DatabaseUser};"
                            + $"Password={Environment.GetEnvironmentVariable("DB_PASS")};ConnectionTimeout=5");
                        pins = connection.Query<(int id, string download_url, string sha256)>(
                                             "SELECT id, download_url, sha256 FROM tomyum_custom_rulesets WHERE enabled = 1")
                                         .Select(r => new Pin(r.id, r.download_url, r.sha256)).ToArray();
                    }
                    catch (Exception ex) when (ex is MySqlException or InvalidOperationException)
                    {
                        // No table (a server without TomYum's website), or the database is away: what was known stays.
                        Console.Error.WriteLine($"TomYum: couldn't read the custom rulesets: {ex.Message}");
                    }

                    pinsAt = DateTime.UtcNow;
                }

                return pins.FirstOrDefault(p => p.Id == id);
            }
        }

        private static Ruleset load(Pin pin)
        {
            byte[] dll = http.GetByteArrayAsync(pin.DownloadUrl).GetAwaiter().GetResult();
            if (dll.Length > max_dll_bytes || !Convert.ToHexString(SHA256.HashData(dll)).Equals(pin.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Custom ruleset {pin.Id}: the DLL isn't the one pinned.");

            return Load(dll, pin.Id);
        }

        /// <summary>The ruleset in <paramref name="dll"/>, as custom ruleset <paramref name="id"/> (public for checks).</summary>
        public static Ruleset Load(byte[] dll, int id)
        {
            var assembly = new RulesetLoadContext(id).LoadFromStream(new MemoryStream(dll, false));
            if (assembly.GetName().Name is string name)
                loaded_assemblies[name] = assembly;
            Type[] types;

            try
            {
                types = assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                types = ex.Types.Where(t => t != null).ToArray()!;
            }

            var rulesetType = types.First(t => t.IsSubclassOf(typeof(Ruleset)) && !t.IsAbstract);
            Console.WriteLine($"TomYum: custom ruleset {id} is {rulesetType.FullName}.");
            var ruleset = (Ruleset)Activator.CreateInstance(rulesetType)!;
            ruleset.RulesetInfo.OnlineID = id;
            return ruleset;
        }

        // A ruleset on its own, with osu!'s libraries (and everything else) the server's.
        private sealed class RulesetLoadContext : AssemblyLoadContext
        {
            public RulesetLoadContext(int id)
                : base($"tomyum-ruleset-{id}")
            {
            }

            protected override Assembly? Load(AssemblyName assemblyName) =>
                Default.Assemblies.FirstOrDefault(a => a.GetName().Name == assemblyName.Name);
        }

        public const byte CUSTOM_RULESET_ID = 255;

        public static bool CanEncodeCustom(Score score, IBeatmap? beatmap = null) =>
            score?.ScoreInfo?.Ruleset != null
            && !score.ScoreInfo.Ruleset.IsLegacyRuleset()
            && !string.IsNullOrEmpty(score.ScoreInfo.Ruleset.ShortName)
            && score.ScoreInfo.BeatmapInfo != null
            && score.Replay != null
            && (beatmap != null || score.Replay.Frames.All(f => f is LegacyReplayFrame))
            && score.Replay.Frames.All(f => f is LegacyReplayFrame or IConvertibleReplayFrame);

        public static bool EncodeCustomReplay(Score score, IBeatmap? beatmap, Stream stream, bool leaveOpen = false)
        {
            if (!CanEncodeCustom(score, beatmap))
            {
                Console.Error.WriteLine($"TomYum: skipping custom replay for score {score?.ScoreInfo?.OnlineID} ({score?.ScoreInfo?.Ruleset?.ShortName}): cannot encode.");
                return false;
            }

            using (var sw = new SerializationWriter(stream, leaveOpen))
            {
                sw.Write(CUSTOM_RULESET_ID);
                sw.Write(score.ScoreInfo.Ruleset.ShortName);
                sw.Write(score.ScoreInfo.TotalScoreVersion);
                sw.Write(score.ScoreInfo.BeatmapInfo!.MD5Hash);
                sw.Write(score.ScoreInfo.User.Username);
                sw.Write(FormattableString.Invariant($"lazer-{score.ScoreInfo.User.Username}-{score.ScoreInfo.Date}").ComputeMD5Hash());
                sw.Write((ushort)(score.ScoreInfo.GetCount300() ?? 0));
                sw.Write((ushort)(score.ScoreInfo.GetCount100() ?? 0));
                sw.Write((ushort)(score.ScoreInfo.GetCount50() ?? 0));
                sw.Write((ushort)(score.ScoreInfo.GetCountGeki() ?? 0));
                sw.Write((ushort)(score.ScoreInfo.GetCountKatu() ?? 0));
                sw.Write((ushort)(score.ScoreInfo.GetCountMiss() ?? 0));
                sw.Write((int)score.ScoreInfo.TotalScore);
                sw.Write((ushort)score.ScoreInfo.MaxCombo);
                sw.Write(score.ScoreInfo.IsPerfect());

                int legacyMods = 0;
                try
                {
                    legacyMods = (int)score.ScoreInfo.Ruleset.CreateInstance().ConvertToLegacyMods(score.ScoreInfo.Mods);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"TomYum: couldn't convert legacy mods for {score.ScoreInfo.Ruleset.ShortName}, writing 0: {ex.Message}");
                }

                sw.Write(legacyMods);
                sw.Write(string.Empty);
                sw.Write(score.ScoreInfo.Date.DateTime);
                sw.WriteByteArray(compress(replayStringContent(score, beatmap)));
                sw.Write(score.ScoreInfo.LegacyOnlineID);
                // writeModSpecificData is empty in LegacyScoreEncoder
                sw.WriteByteArray(compress(LegacyReplaySoloScoreInfo.FromScore(score.ScoreInfo).Serialize()));
            }

            return true;
        }

        private static byte[] compress(string data)
        {
            byte[] content = new ASCIIEncoding().GetBytes(data);

            using (var outStream = new MemoryStream())
            {
                using (var lzma = LzmaStream.Create(new LzmaEncoderProperties(false, 1 << 21, 255), false, outStream))
                {
                    outStream.Write(lzma.Properties);

                    long fileSize = content.Length;
                    for (int i = 0; i < 8; i++)
                        outStream.WriteByte((byte)(fileSize >> (8 * i)));

                    lzma.Write(content);
                }

                return outStream.ToArray();
            }
        }

        private static string replayStringContent(Score score, IBeatmap? beatmap)
        {
            var replayData = new StringBuilder();

            double offset = beatmap?.BeatmapVersion < 5 ? -LegacyBeatmapDecoder.EARLY_VERSION_TIMING_OFFSET : 0;
            int lastTime = 0;

            if (score.Replay != null)
            {
                foreach (var f in score.Replay.Frames)
                {
                    var legacyFrame = f switch
                    {
                        LegacyReplayFrame legacy => legacy,
                        IConvertibleReplayFrame convertible => convertible.ToLegacy(beatmap!),
                        _ => throw new ArgumentException("Frame could not be converted to legacy frames", nameof(f)),
                    };

                    int time = (int)Math.Round(legacyFrame.Time + offset);
                    replayData.Append(FormattableString.Invariant($"{time - lastTime}|{legacyFrame.MouseX ?? 0}|{legacyFrame.MouseY ?? 0}|{(int)legacyFrame.ButtonState},"));
                    lastTime = time;
                }
            }

            replayData.Append(@"-12345|0|0|0");
            return replayData.ToString();
        }
    }

    /// <summary>
    /// osu!standard with TumThai's <see cref="TomYumDroidMod"/> (<c>DR</c>), so realtime multiplayer rooms and
    /// spectating recognize <c>DR</c> and its <c>precise_timing</c> setting against stock NuGet <c>ppy.osu.Game</c>.
    /// </summary>
    public sealed class TomYumOsuRuleset : OsuRuleset
    {
        public override IEnumerable<Mod> GetModsFor(ModType type) =>
            type == ModType.Conversion
                ? base.GetModsFor(type).Append(new TomYumDroidMod())
                : base.GetModsFor(type);
    }

    public sealed class TomYumDroidMod : Mod, IApplicableMod
    {
        public override string Name => "osu!droid";
        public override string Acronym => "DR";
        public override ModType Type => ModType.Conversion;
        public override LocalisableString Description => "osu!droid circle size, hit windows, and 3-cursor multi-touch controls.";
        public override string ExtendedIconInformation => PreciseTiming.Value ? "PR" : string.Empty;
        public override bool HasImplementation => true;
        public override bool UserPlayable => true;
        public override bool ValidForMultiplayer => true;
        public override bool ValidForMultiplayerAsFreeMod => true;
        public override bool ValidForFreestyleAsRequiredMod => false;
        public override bool Ranked => true;

        public override Type[] IncompatibleMods => new[]
        {
            typeof(ModAutoplay),
            typeof(OsuModAutopilot),
            typeof(ModTouchDevice),
            typeof(OsuModClassic),
            typeof(OsuModStrictTracking),
            typeof(InputBlockingMod),
            typeof(OsuModTargetPractice),
            typeof(OsuModBloom),
        };

        [SettingSource("Precise timing", "Use osu!droid Precise (PR) hit windows.")]
        public BindableBool PreciseTiming { get; } = new BindableBool();
    }
}
