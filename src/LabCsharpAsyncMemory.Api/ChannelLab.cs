using System.Diagnostics;
using System.Threading.Channels;

namespace LabCsharpAsyncMemory.Api;

public static class ChannelLab
{
    public const int ConsumerDelayMilliseconds = 10;

    public static Task<ChannelResult> RunAsync(int capacity, int items, string fullMode, CancellationToken cancellationToken)
    {
        return RunAsync(
            capacity,
            items,
            fullMode,
            static token => Task.Delay(ConsumerDelayMilliseconds, token),
            cancellationToken);
    }

    // processItem is the slow work. A test replaces it to see when the consumer really stops.
    public static async Task<ChannelResult> RunAsync(
        int capacity,
        int items,
        string fullMode,
        Func<CancellationToken, Task> processItem,
        CancellationToken cancellationToken)
    {
        int dropped = 0;
        BoundedChannelOptions options = new(capacity)
        {
            FullMode = fullMode == "dropOldest" ? BoundedChannelFullMode.DropOldest : BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = true,
        };

        // The callback is the only trace of a dropped item. Without it, DropOldest loses work in silence.
        Channel<int> channel = Channel.CreateBounded<int>(options, _ => Interlocked.Increment(ref dropped));

        Stopwatch clock = Stopwatch.StartNew();
        Task<int> consumer = ConsumeAsync(channel.Reader, processItem, cancellationToken);

        int produced = 0;
        int producerWaits = 0;
        int maxQueueDepth = 0;
        try
        {
            for (int item = 0; item < items; item++)
            {
                if (!channel.Writer.TryWrite(item))
                {
                    // Only FullMode.Wait gets here. The producer stops until the consumer frees a slot.
                    producerWaits++;
                    await channel.Writer.WriteAsync(item, cancellationToken);
                }

                produced++;
                maxQueueDepth = Math.Max(maxQueueDepth, channel.Reader.Count);
            }
        }
        catch
        {
            // The producer failed, usually because the request was cancelled. Wait for the consumer too, so no work
            // outlives the request. Its own cancellation is suppressed: the producer's exception is the one to report.
            _ = channel.Writer.TryComplete();
            await ((Task)consumer).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw;
        }

        _ = channel.Writer.TryComplete();
        long producerElapsedMs = clock.ElapsedMilliseconds;
        int consumed = await consumer;

        return new ChannelResult(
            fullMode,
            produced,
            consumed,
            Volatile.Read(ref dropped),
            maxQueueDepth,
            producerWaits,
            producerElapsedMs,
            clock.ElapsedMilliseconds);
    }

    private static async Task<int> ConsumeAsync(
        ChannelReader<int> reader,
        Func<CancellationToken, Task> processItem,
        CancellationToken cancellationToken)
    {
        int consumed = 0;
        await foreach (int _ in reader.ReadAllAsync(cancellationToken))
        {
            await processItem(cancellationToken);
            consumed++;
        }

        return consumed;
    }
}
