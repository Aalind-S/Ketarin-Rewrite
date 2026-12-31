using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;

internal static partial class DirectDownload
{
    private static async Task CopyWithIdleTimeoutAsync(
        HttpContent content, Stream destination, TimeSpan timeout, CancellationToken cancellationToken, Action<string> log,
        Action<int?>? transferProgress, ReadOnlyMemory<byte> prefix = default, Action<TransferStatus>? statusProgress = null, IncrementalHash? checkpoint = null)
    {
        await using var source = await content.ReadAsStreamAsync(cancellationToken);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var buffer = new byte[64 * 1024];
        await BandwidthLimiter.WaitAsync(prefix.Length, cancellationToken);
        await destination.WriteAsync(prefix, cancellationToken);
        var offset = checkpoint is null ? 0 : destination.Position;
        var received = offset + prefix.Length;
        var total = content.Headers.ContentLength + offset;
        statusProgress?.Invoke(new(TransferPhase.Downloading, received, total) { Restarted = true });
        var lastStatus = System.Diagnostics.Stopwatch.StartNew();
        var lastPercent = total > 0 ? (int)(offset * 100.0 / total.Value) : 0;
        transferProgress?.Invoke(total > 0 ? lastPercent : null);
        var progress = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            int count;
            idle.CancelAfter(timeout);
            try
            {
                count = await source.ReadAsync(buffer, idle.Token);
            }
            catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
            {
                throw new HttpRequestException(
                    $"Download stalled for {timeout.TotalSeconds:g} seconds without receiving data.", error);
            }
            finally
            {
                idle.CancelAfter(Timeout.InfiniteTimeSpan);
            }

            if (count == 0)
                break;

            await BandwidthLimiter.WaitAsync(count, cancellationToken);
            await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
            checkpoint?.AppendData(buffer, 0, count);
            received += count;
            if (transferProgress is not null && total > 0)
            {
                var percent = (int)Math.Min(100, received * 100.0 / total.Value);
                if (percent != lastPercent)
                    transferProgress(lastPercent = percent);
            }
            if (lastStatus.ElapsedMilliseconds >= 100 && total != received)
            {
                statusProgress?.Invoke(new(TransferPhase.Downloading, received, total));
                lastStatus.Restart();
            }
            if (progress.Elapsed >= TimeSpan.FromSeconds(2))
            {
                log(total is null
                    ? $"Received {received:N0} bytes."
                    : $"Received {received:N0} of {total:N0} bytes.");
                progress.Restart();
            }
        }
        if (total is { } expected && expected != received)
            throw new HttpIOException(HttpRequestError.ResponseEnded, $"Incomplete download: expected {expected:N0} bytes, received {received:N0}.");
        statusProgress?.Invoke(new(TransferPhase.Downloading, received, total));
    }

    internal static async Task<string> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        if (SynchronizationContext.Current is not null)
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
    }
}
