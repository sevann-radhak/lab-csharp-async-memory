using System.ComponentModel;

namespace LabCsharpAsyncMemory.Api;

public sealed record BurstResult(
    [property: Description("await when the wait released the worker. GetResult when the wait held it.")]
    string Pattern,
    [property: Description("Workers held at once during the wait. The lab pool has two.")]
    int PeakThreads,
    [property: Description("Milliseconds from the start of the burst until every call finished.")]
    long ElapsedMs,
    [property: Description("How many waits ran.")]
    int Count);

public sealed record WorkResult(
    [property: Description("True when the handler finished the requested wait.")]
    bool Completed,
    [property: Description("True when the token was cancelled before the wait finished.")]
    bool Cancelled,
    [property: Description("Milliseconds the handler actually ran.")]
    long ElapsedMs);

public sealed record BufferResult(
    [property: Description("Buffers created and not yet disposed.")]
    int LiveBuffers);

public sealed record AllocationResult(
    [property: Description("Length of the text both approaches build.")]
    int Length,
    [property: Description("Bytes allocated on this thread while building the text.")]
    long AllocatedBytes);

public sealed record ChannelResult(
    [property: Description("wait when the producer stopped at a full queue. dropOldest when the channel discarded the oldest item instead.")]
    string FullMode,
    [property: Description("Items the producer wrote into the channel.")]
    int Produced,
    [property: Description("Items the slow consumer finished.")]
    int Consumed,
    [property: Description("Items the channel discarded without an error. Always 0 with wait.")]
    int Dropped,
    [property: Description("Most items waiting in the channel at once. Never above capacity.")]
    int MaxQueueDepth,
    [property: Description("Writes that found the queue full and had to wait for the consumer. Always 0 with dropOldest.")]
    int ProducerWaits,
    [property: Description("Milliseconds until the producer finished writing.")]
    long ProducerElapsedMs,
    [property: Description("Milliseconds until the consumer finished.")]
    long ElapsedMs);

public sealed record BufferAllocationResult(
    [property: Description("ArrayPool.Shared when the buffer was rented. new byte[] when it was allocated every time.")]
    string Pattern,
    [property: Description("Bytes each iteration asked for.")]
    int Size,
    [property: Description("Length of the array actually used. A rented array can be longer than size.")]
    int ArrayLength,
    [property: Description("How many times the buffer was obtained, written and released.")]
    int Iterations,
    [property: Description("Bytes allocated on this thread across all iterations.")]
    long AllocatedBytes);

public sealed record TimeoutResult(
    [property: Description("completed when the work finished. timedOut when timeoutMs fired first. clientCancelled when the caller went away first.")]
    string Outcome,
    [property: Description("Milliseconds the handler actually ran.")]
    long ElapsedMs);
