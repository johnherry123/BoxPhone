// ===========================================================================
// BoxPhone.Networking.Tunnel — Bidirectional Pipeline Relay
//
// Uses System.IO.Pipelines for zero-copy data forwarding between two streams.
// Back-pressure: PipeWriter.FlushAsync yields if the consumer falls behind.
//
// Fault model:
//   • FillPipeAsync reads from source until EOF or error; completes the writer.
//   • DrainPipeAsync reads from pipe until the pipe is complete or cancelled.
//   • When one FILL side encounters EOF/error, it completes its pipe writer and
//     cancels the shared CTS → causing the other fill side to also stop.
//   • We wait for ALL 4 tasks before returning, so DrainPipe always has a
//     chance to flush buffered bytes before we exit.
// ===========================================================================
namespace BoxPhone.Networking.Tunnel;

/// <summary>
/// Bidirectional relay between a client stream and an upstream stream.
/// Returns total bytes relayed across both directions.
/// </summary>
public static class PipelineRelay
{
    // 64 KB segments — matches typical TCP MSS × 44 (Nagle aggregation)
    private const int SegmentSize = 65_536;
    private static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromMinutes(3);

    public static async ValueTask<long> RelayAsync(
        Stream clientStream,
        Stream upstreamStream,
        CancellationToken ct)
    {
        // Two independent pipelines, one per direction (512 KB backpressure window for APK downloads)
        var pipeOpts = new PipeOptions(
            minimumSegmentSize:        SegmentSize,
            pauseWriterThreshold:      SegmentSize * 8,
            resumeWriterThreshold:     SegmentSize * 4,
            useSynchronizationContext: false);

        var c2u = new Pipe(pipeOpts);
        var u2c = new Pipe(pipeOpts);

        using var innerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        long lastActivityTick = Environment.TickCount64;

        Task idleWatch = WatchIdleAsync(() => Volatile.Read(ref lastActivityTick), innerCts);
        Task<long> fillC  = FillPipeAsync(clientStream,   c2u.Writer, innerCts, cancelPeerOnCleanEof: false, () => Volatile.Write(ref lastActivityTick, Environment.TickCount64));
        Task<long> drainC = DrainPipeAsync(c2u.Reader,    upstreamStream, halfCloseOnComplete: true, ct, () => Volatile.Write(ref lastActivityTick, Environment.TickCount64));
        Task<long> fillU  = FillPipeAsync(upstreamStream, u2c.Writer, innerCts, cancelPeerOnCleanEof: false, () => Volatile.Write(ref lastActivityTick, Environment.TickCount64));
        Task<long> drainU = DrainPipeAndCloseSessionAsync(u2c.Reader, clientStream, innerCts, ct, () => Volatile.Write(ref lastActivityTick, Environment.TickCount64));

        await Task.WhenAll(fillC, fillU);
        await innerCts.CancelAsync();

        await idleWatch;
        long[] results = await Task.WhenAll(fillC, drainC, fillU, drainU);
        return results[1] + results[3];
    }

    private static async Task WatchIdleAsync(Func<long> getLastActivityTick, CancellationTokenSource abortCts)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        try
        {
            while (await timer.WaitForNextTickAsync(abortCts.Token))
            {
                if (Environment.TickCount64 - getLastActivityTick() > (long)DefaultIdleTimeout.TotalMilliseconds)
                {
                    await abortCts.CancelAsync();
                    break;
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    // -------------------------------------------------------------------------

    private static async Task<long> FillPipeAsync(
        Stream source,
        PipeWriter writer,
        CancellationTokenSource abortCts,
        bool cancelPeerOnCleanEof,
        Action touchActivity)
    {
        long bytes = 0;
        bool faulted = false;
        try
        {
            while (true)
            {
                Memory<byte> buffer = writer.GetMemory(SegmentSize);
                int n = await source.ReadAsync(buffer, abortCts.Token);
                if (n == 0) break; // Clean EOF — allow opposite download direction to finish!

                touchActivity();
                writer.Advance(n);
                bytes += n;

                FlushResult flush = await writer.FlushAsync(abortCts.Token);
                if (flush.IsCompleted || flush.IsCanceled) break;
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException)                { faulted = true; }
        catch (SocketException)            { faulted = true; }
        finally
        {
            await writer.CompleteAsync();
            if (faulted || cancelPeerOnCleanEof)
            {
                try { await abortCts.CancelAsync(); } catch { }
            }
        }
        return bytes;
    }

    private static async Task<long> DrainPipeAndCloseSessionAsync(
        PipeReader reader,
        Stream dest,
        CancellationTokenSource sessionCts,
        CancellationToken ct,
        Action touchActivity)
    {
        long bytes = await DrainPipeAsync(reader, dest, halfCloseOnComplete: true, ct, touchActivity);
        // Once upstream->client has completely flushed all server bytes (and sent FIN),
        // cancel any idle client->upstream read so the session closes cleanly without hanging.
        try { await sessionCts.CancelAsync(); } catch { }
        return bytes;
    }

    private static async Task<long> DrainPipeAsync(
        PipeReader reader, Stream dest, bool halfCloseOnComplete, CancellationToken ct, Action touchActivity)
    {
        long bytes = 0;
        try
        {
            while (true)
            {
                ReadResult result = await reader.ReadAsync(ct);
                ReadOnlySequence<byte> buffer = result.Buffer;

                foreach (ReadOnlyMemory<byte> segment in buffer)
                {
                    await dest.WriteAsync(segment, ct);
                    bytes += segment.Length;
                    touchActivity();
                }

                if (!buffer.IsEmpty)
                    await dest.FlushAsync(ct);

                reader.AdvanceTo(buffer.End);

                if (result.IsCompleted || result.IsCanceled) break;
            }

            if (halfCloseOnComplete && dest is NetworkStream ns)
            {
                try { ns.Socket.Shutdown(SocketShutdown.Send); } catch { }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException)                { }
        catch (SocketException)            { }
        finally
        {
            await reader.CompleteAsync();
        }
        return bytes;
    }
}
