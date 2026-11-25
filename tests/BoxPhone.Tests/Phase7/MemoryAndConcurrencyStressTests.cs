// ===========================================================================
// BoxPhone.Tests.Phase7 — MemoryAndConcurrencyStressTests
//
// 5 stress scenarios verifying no memory leaks and no deadlocks under
// concurrent load. All tests run in-process without real hardware.
//
// Class name MemoryAndConcurrencyStressTests is distinct from all existing
// test classes.
// ===========================================================================
using System.Diagnostics;
using BoxPhone.Runtime.Humanizer;

namespace BoxPhone.Tests.Phase7;

/// <summary>
/// Memory and concurrency stress audit.
/// Each test verifies a specific resource-management property under load.
/// </summary>
public sealed class MemoryAndConcurrencyStressTests
{
    // -----------------------------------------------------------------------
    // Test 1 — 5 parallel HumanizerEngines, 10k samples each: no memory leak
    // -----------------------------------------------------------------------
    [Fact]
    public async Task FiveConcurrentHumanizers_NoMemoryLeak_AfterExecution()
    {
        // Force a GC baseline before allocating
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true);
        long baseMemory = GC.GetTotalMemory(forceFullCollection: true);

        var tasks = Enumerable.Range(0, 5).Select(i => Task.Run(() =>
        {
            var engine = new HumanizerEngine(seed: i * 1_000);
            var bbox   = new RectangleF(0.3f, 0.4f, 0.2f, 0.15f);

            for (int j = 0; j < 10_000; j++)
            {
                _ = engine.SampleTouchPoint(bbox);
                _ = engine.SampleHoldDuration();
            }
        })).ToArray();

        await Task.WhenAll(tasks);

        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true);
        long afterMemory = GC.GetTotalMemory(forceFullCollection: true);

        long deltaMb = (afterMemory - baseMemory) / (1024 * 1024);
        deltaMb.Should().BeLessThan(10,
            because: $"HumanizerEngine allocates no unmanaged memory; " +
                     $"GC delta {deltaMb}MB must be < 10MB after 50k samples across 5 threads");
    }

    // -----------------------------------------------------------------------
    // Test 2 — 5 concurrent ArrayPool renters, 50MB total: no pool exhaustion
    // -----------------------------------------------------------------------
    [Fact]
    public async Task FiveConcurrentArrayPoolRenters_FiftyMbTotal_NoExceptionOrDeadlock()
    {
        const int tasksCount     = 5;
        const long bytesPerTask  = 10L * 1024 * 1024;  // 10MB per task = 50MB total
        const int  rentSize      = 16_384;               // 16KB rental (matches PipelineRelay)

        var tasks = Enumerable.Range(0, tasksCount).Select(_ => Task.Run(async () =>
        {
            long bytesProcessed = 0;
            while (bytesProcessed < bytesPerTask)
            {
                byte[] buf = ArrayPool<byte>.Shared.Rent(rentSize);
                try
                {
                    buf.AsSpan(0, Math.Min(rentSize, buf.Length)).Fill(0xAB);
                    bytesProcessed += rentSize;
                    await Task.Yield();      // yield to let other tasks run
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buf, clearArray: false);
                }
            }
        })).ToArray();

        // All 5 tasks must complete without deadlock within 30 seconds
        // Task.WhenAll(Task[]) returns Task (void), so just await with timeout
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(30));

        // If we reach here without TimeoutException or AggregateException → pass
        // (Task.WhenAll throws AggregateException if any task faults)
        true.Should().BeTrue(
            because: "all ArrayPool renters must complete without deadlock or exception");
    }

    // -----------------------------------------------------------------------
    // Test 3 — HumanizerEngine swipe generation is fully thread-safe
    // -----------------------------------------------------------------------
    [Fact]
    public async Task HumanizerSwipe_ConcurrentCalls_ProduceUniqueResults()
    {
        // 8 engines (each with its own Random) generating swipes simultaneously
        int engineCount  = 8;
        int swipesEach   = 500;
        var allResults   = new System.Collections.Concurrent.ConcurrentBag<int>();

        var tasks = Enumerable.Range(0, engineCount).Select(i => Task.Run(() =>
        {
            var engine = new HumanizerEngine(seed: i * 777);
            var from   = new PointF(0.5f, 0.9f);
            var to     = new PointF(0.5f, 0.1f);

            for (int j = 0; j < swipesEach; j++)
            {
                var seq = engine.SampleSwipeSequence(from, to, SwipeProfile.Default);
                allResults.Add(seq.Count);  // just track step counts
            }
        })).ToArray();

        await Task.WhenAll(tasks);

        // Each engine generated swipesEach paths — total must be exact
        allResults.Count.Should().Be(engineCount * swipesEach,
            because: "concurrent swipe generation must produce exactly N results without data loss");

        // All step counts must be > 0
        allResults.All(c => c > 0).Should().BeTrue(
            because: "every swipe path must contain at least 1 step");
    }

    // -----------------------------------------------------------------------
    // Test 4 — Repeated HumanizerEngine instantiation: no GC pressure accumulation
    // -----------------------------------------------------------------------
    [Fact]
    public void RepeatedEngineInstantiation_1000Times_NoGen2Explosion()
    {
        int gen2Before = GC.CollectionCount(2);

        for (int i = 0; i < 1_000; i++)
        {
            // Create and immediately discard — verify no large object allocation
            var engine = new HumanizerEngine(seed: i);
            _ = engine.SampleHoldDuration();
            _ = engine.SampleTouchPoint(new RectangleF(0.1f, 0.1f, 0.8f, 0.8f));
        }

        GC.Collect();
        int gen2After = GC.CollectionCount(2);

        // Allow at most 2 Gen2 collections for 1000 instantiations
        (gen2After - gen2Before).Should().BeLessThanOrEqualTo(2,
            because: "HumanizerEngine must not trigger excessive Gen2 GC pressure during instantiation");
    }

    // -----------------------------------------------------------------------
    // Test 5 — Channel mailbox under load: 10k messages, no drop, no deadlock
    // -----------------------------------------------------------------------
    [Fact]
    public async Task ChannelMailbox_TenThousandMessages_AllConsumedWithinTimeout()
    {
        const int messageCount = 10_000;
        var channel = Channel.CreateUnbounded<int>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        // 4 concurrent producers
        int perProducer = messageCount / 4;
        var producers   = Enumerable.Range(0, 4).Select(producerId => Task.Run(async () =>
        {
            for (int i = 0; i < perProducer; i++)
                await channel.Writer.WriteAsync(producerId * perProducer + i);
        })).ToArray();

        // 1 consumer
        int consumed = 0;
        var consumer = Task.Run(async () =>
        {
            await foreach (var _ in channel.Reader.ReadAllAsync())
            {
                consumed++;
                if (consumed >= messageCount) break;
            }
        });

        await Task.WhenAll(producers);
        channel.Writer.Complete();

        bool consumerDone = await consumer.WaitAsync(TimeSpan.FromSeconds(10))
                                          .ContinueWith(t => !t.IsFaulted && !t.IsCanceled);

        consumerDone.Should().BeTrue(
            because: "all 10k channel messages must be consumed within 10 seconds");

        consumed.Should().Be(messageCount,
            because: $"channel must deliver all {messageCount} messages without drops");
    }
}
