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

    public static async ValueTask<long> RelayAsync(
        Stream clientStream,
        Stream upstreamStream,
        CancellationToken ct)
    {
        // Two independent pipelines, one per direction
        var pipeOpts = new PipeOptions(
            minimumSegmentSize:    SegmentSize,
            pauseWriterThreshold:  SegmentSize * 4,
            resumeWriterThreshold: SegmentSize * 2,
            useSynchronizationContext: false);

        var c2u = new Pipe(pipeOpts);
        var u2c = new Pipe(pipeOpts);

        // Shared CTS: when either fill side finishes (EOF or error), cancel
        // the OTHER fill side so it doesn't block forever.
        using var innerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        // ── 4 tasks: fill C→U, drain C→U, fill U→C, drain U→C ───────────────
        //
        // Important: drain tasks are started with the OUTER ct, not innerCts.Token.
        // This allows them to finish draining buffered pipe data after the
        // fill side has completed the writer (signalled via Pipe.Writer.Complete).
        //
        Task<long> fillC = FillPipeAsync(clientStream,   c2u.Writer, innerCts);
        Task<long> drainC = DrainPipeAsync(c2u.Reader,  upstreamStream, ct);
        Task<long> fillU  = FillPipeAsync(upstreamStream, u2c.Writer, innerCts);
        Task<long> drainU = DrainPipeAsync(u2c.Reader,  clientStream, ct);

        // Wait for BOTH fill sides to finish (they cancel each other on EOF)
        await Task.WhenAll(fillC, fillU);

        // Cancel any remaining drains that may still be waiting for data
        // (they will drain buffered data first before stopping)
        await innerCts.CancelAsync();

        // Collect all results — await drain tasks after fills are done
        long[] results = await Task.WhenAll(fillC, drainC, fillU, drainU);

        // results[1] = bytes drained client→upstream
        // results[3] = bytes drained upstream→client
        return results[1] + results[3];
    }

    // -------------------------------------------------------------------------

    private static async Task<long> FillPipeAsync(
        Stream source, PipeWriter writer,
        CancellationTokenSource doneCts)
    {
        long bytes = 0;
        try
        {
            while (true)
            {
                Memory<byte> buffer = writer.GetMemory(SegmentSize);
                int n = await source.ReadAsync(buffer, doneCts.Token);
                if (n == 0) break; // EOF — stop filling

                writer.Advance(n);
                bytes += n;

                FlushResult flush = await writer.FlushAsync(doneCts.Token);
                if (flush.IsCompleted || flush.IsCanceled) break;
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException)                { }
        catch (SocketException)            { }
        finally
        {
            // Signal the drain side that no more data is coming
            await writer.CompleteAsync();
            // Also signal the other fill side to stop
            try { await doneCts.CancelAsync(); } catch { }
        }
        return bytes;
    }

    private static async Task<long> DrainPipeAsync(
        PipeReader reader, Stream dest, CancellationToken ct)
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
                }

                reader.AdvanceTo(buffer.End);

                if (result.IsCompleted || result.IsCanceled) break;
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
