using System;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using osu.Game.Online.Multiplayer;
using osu.Game.Online.Rooms;
using osu.Game.Online.Spectator;
using osu.Server.Spectator.Hubs;

namespace osu.Server.Spectator;

// Keep SignalR's failure reply intact. Only coalesce console messages for calls the hub filter handled.
internal static class TomYumDiagnostics
{
    internal const string MissingMap = "This beatmap isn't available on the server. Refresh the beatmap listing and try again, or choose another map.";
    internal const string DifferentMap = "Your beatmap differs from the server's copy. Download the latest version before adding it to the playlist.";

    private static readonly object playlistKey = new();
    private static readonly object streamKey = new();
    private sealed record Rejection(string Method, int Beatmap, string Reason, long At);
    private sealed record FailedStart(long Token, long At);

    public static void Report(ILogTarget target, HubInvocationContext invocation, Exception error)
    {
        var method = invocation.HubMethodName;
        var items = invocation.Context.Items;
        var args = invocation.HubMethodArguments;
        var now = Environment.TickCount64;
        if (method is "AddPlaylistItem" or "EditPlaylistItem" &&
            args.FirstOrDefault() is MultiplayerPlaylistItem map &&
            error is InvalidStateException { Message: MissingMap or DifferentMap })
        {
            var reason = error.Message == MissingMap ? "missing_map" : "checksum_mismatch";
            if (!items.TryGetValue(playlistKey, out var last) || last is not Rejection previous ||
                previous.Method != method || previous.Beatmap != map.BeatmapID || previous.Reason != reason ||
                now - previous.At >= 30000)
            {
                items[playlistKey] = new Rejection(method, map.BeatmapID, reason, now);
                target.Log($"Playlist rejected method={method} beatmap={map.BeatmapID} reason={reason}");
            }
        }
        else if (method == "BeginPlaySessionV2" && error is UnsupportedRulesetException &&
                 args.Count == 2 && args[0] is long token && args[1] is SpectatorState state)
        {
            items[streamKey] = new FailedStart(token, now);
            target.Log($"Replay outcome=unsupported_ruleset beatmap={state.BeatmapID} ruleset={state.RulesetID}", LogLevel.Warning);
        }
        else if (method is "SendFrameDataV2" or "EndPlaySessionV2" &&
                 error is InvalidOperationException { Message: "Incorrect score token supplied." } &&
                 args.FirstOrDefault() is long failed && items.TryGetValue(streamKey, out var start) &&
                 start is FailedStart previousStart && failed == previousStart.Token && now - previousStart.At < 30000)
        {
            // The rejected start was logged above. This is the same stream. The original error is still sent.
            if (method == "EndPlaySessionV2") items.Remove(streamKey);
        }
        else
            target.Error($"Failed to invoke hub method: {method}", error);

        reported.GetValue(error, static _ => new object());
    }

    // Use reference identity, never just a category or severity. Unrelated dispatcher failures must remain visible.
    private static readonly ConditionalWeakTable<Exception, object> reported = new();

    public static void AddConsole(ILoggingBuilder logging)
    {
        logging.AddConsole();
        var services = logging.Services;
        services.Remove(services.Single(d => d.ServiceType == typeof(ILoggerProvider) && d.ImplementationType == typeof(ConsoleLoggerProvider)));
        services.AddSingleton<ConsoleLoggerProvider>();
        services.AddSingleton<ILoggerProvider, ConsoleProvider>();
    }

    [ProviderAlias("Console")]
    private sealed class ConsoleProvider(ConsoleLoggerProvider inner) : ILoggerProvider, ISupportExternalScope
    {
        public ILogger CreateLogger(string category)
        {
            var logger = inner.CreateLogger(category);
            return category.StartsWith("Microsoft.AspNetCore.SignalR.Internal.DefaultHubDispatcher", StringComparison.Ordinal)
                ? new DispatcherLogger(logger) : logger;
        }

        public void SetScopeProvider(IExternalScopeProvider provider) => inner.SetScopeProvider(provider);
        public void Dispose() { } // services own the inner provider
    }

    internal sealed class DispatcherLogger(ILogger inner) : ILogger
    {
        public bool IsEnabled(LogLevel level) => inner.IsEnabled(level);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> formatter)
        {
            if (error != null && reported.Remove(error)) return;
            inner.Log(level, id, state, error, formatter);
        }
    }
}
