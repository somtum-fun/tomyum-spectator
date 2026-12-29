using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using osu.Server.Spectator.Hubs;

namespace osu.Server.Spectator;

// Operational status for the container host only. No tokens, users or HTTP endpoint.
internal sealed class TomYumRecordingStatus(ScoreBuffer buffer, ScoreUploader uploader,
                                           ILogger<TomYumRecordingStatus> logger) : BackgroundService
{
    private const string path = "/dev/shm/tomyum-recordings";
    private static int handoffs;

    // Includes the intervals before a buffer is created and between dequeue and upload.
    internal sealed class Handoff : IDisposable
    {
        public Handoff() => Interlocked.Increment(ref handoffs);
        public void Dispose() => Interlocked.Decrement(ref handoffs);
    }

    internal static string Snapshot(Guid generation, long now, int buffered, int uploads) =>
        FormattableString.Invariant($"{generation:N} {now} {buffered} {Volatile.Read(ref handoffs)} {uploads}");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var generation = Guid.NewGuid();
        string next = path + "." + generation.ToString("N");
        bool failed = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                string line = Snapshot(generation, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), buffer.RemainingUsages, uploader.RemainingUsages);
                await File.WriteAllTextAsync(next, line, stoppingToken);
                File.Move(next, path, true);
                failed = false;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                if (!failed)
                    logger.LogWarning("Recording status unavailable. Deployment checks will block.");
                failed = true;
            }
            await Task.Delay(1000, stoppingToken);
        }
    }
}
