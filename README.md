# lab-csharp-async-memory

ASP.NET Core API that shows a wait which holds a worker, a token the handler actually reads, a bounded queue that either slows its producer or drops work, a timeout that knows who cancelled it, a buffer the request forgets to dispose, and two ways each to build the same string and to get a byte buffer.

.NET 10. HTTP on port **5055**. Swagger UI in Development: [http://localhost:5055/swagger](http://localhost:5055/swagger).

The burst runs on a lab pool of **two workers**. That cap is what makes the blocking path slower on a laptop. Do not copy `waitMode=block` into a real API.

## Run

```powershell
dotnet run --project src/LabCsharpAsyncMemory.Api
dotnet test
```

Open `LabCsharpAsyncMemory.slnx` and start the `http` profile. The OpenAPI document is `/openapi/v1.json`. Swagger is not registered outside Development.

## Async

```mermaid
flowchart TD
    burst[GET /async/wait-burst]
    burst --> awaitMode[waitMode=await]
    burst --> blockMode[waitMode=block]
    awaitMode --> free[Delay holds no worker]
    blockMode --> held[GetResult holds a worker]
```

Each wait is 150 milliseconds. `waitCount=16`.

| waitMode | pattern | What the numbers show |
| --- | --- | --- |
| `await` | `await` | `peakThreads` stays at 0. `elapsedMs` stays near one delay. |
| `block` | `GetResult` | `peakThreads` reaches the pool cap of 2. `elapsedMs` is several times longer, because 16 waits share 2 workers. |

`GET /async/cancellable-wait?durationMs=4000&cancelAfterMs=200` checks the token between steps. `completed` is false, `cancelled` is true, and `elapsedMs` stays well under 4000. Without `cancelAfterMs`, `GET /async/cancellable-wait?durationMs=400` finishes and `completed` is true. Accepting the token and never reading it would not stop the loop.

### Backpressure with a bounded channel

```mermaid
flowchart LR
    producer[Fast producer] --> channel[Bounded Channel capacity]
    channel --> consumer[Slow consumer 10 ms per item]
    channel --> full{Channel full?}
    full -->|fullMode=wait| pause[Producer waits for a free slot]
    full -->|fullMode=dropOldest| drop[Oldest item discarded, no error]
```

`GET /async/channel?capacity=5&items=50&fullMode=wait` and the same query with `fullMode=dropOldest`. The producer writes without delay. The consumer spends 10 milliseconds on each item.

| fullMode | What the numbers show |
| --- | --- |
| `wait` | `dropped` is 0 and `consumed` equals `produced`. `producerWaits` counts the writes that found the channel full. `producerElapsedMs` is close to `elapsedMs`, because the producer moves at the consumer's pace. |
| `dropOldest` | `producerWaits` is 0 and `producerElapsedMs` is near 0. `dropped` is most of the items and `consumed + dropped` equals `produced`. The status is still 200. |

`maxQueueDepth` never passes `capacity` in either mode. A bounded channel caps memory. The full mode decides who pays for it: the producer's time or the items.

### Timeout and client cancellation

`GET /async/timeout?durationMs=&timeoutMs=` links `RequestAborted` with `CancelAfter(timeoutMs)` and says why the work stopped.

| Query | `outcome` |
| --- | --- |
| `durationMs=100&timeoutMs=2000` | `completed` |
| `durationMs=4000&timeoutMs=200` | `timedOut`, with `elapsedMs` near 200 |
| `durationMs=4000&timeoutMs=3000&clientCancelAfterMs=100` | `clientCancelled`, with `elapsedMs` near 100 |

`clientCancelAfterMs` simulates the caller hanging up, the same idea as `cancelAfterMs` above. A real disconnect fires the same token, but nobody is left to read the body, so the tests use the simulated one. The lab answers 200 for all three outcomes so the value can be read. A real API would map `timedOut` to an error status.

### Invalid queries

A query outside the allowed range is 400. The body names the parameter and the range with the same words as the Endpoints table: `<name> must be from <min> to <max>`, or `<name> must be <a> or <b>` for a mode. `durationMs=0` says it must be from 1 to 10000. `cancelAfterMs=0` says the same for the cancel delay. `waitMode=spin` says the value must be `await` or `block`. `fullMode=dropNewest` says it must be `wait` or `dropOldest`.

## Memory

| Path | What it does |
| --- | --- |
| `GET /memory/scoped-buffer` | Creates a scoped buffer and disposes it with the scope. A second call reports the same `liveBuffers`. |
| `GET /memory/orphaned-buffer` | Creates a buffer and does not dispose it. `liveBuffers` rises by one. The status is still 200. |
| `GET /memory/string-concat?partCount=2000` | Appends into a new string each time. `length` is 2000. `allocatedBytes` is the expensive one. |
| `GET /memory/string-builder?partCount=2000` | Builds the same length with a `StringBuilder`. |
| `GET /memory/new-buffer?size=4096&iterations=100` | Allocates a new `byte[]` every iteration. `allocatedBytes` is about `size` times `iterations`. |
| `GET /memory/pooled-buffer?size=4096&iterations=100` | Rents from `ArrayPool<byte>.Shared` and returns in `finally`. `allocatedBytes` is about one array plus a little pool bookkeeping on the first call, and near 0 once the pool holds it. `arrayLength` can be larger than `size`: `size=3000` rents 4096. |

`ArrayPool` rules the code follows:

- Return in `finally`. An exception between `Rent` and `Return` would otherwise keep the array out of the pool.
- The rented array can be longer than requested. Use only the first `size` bytes, or slice with `AsSpan(0, size)`.
- Never touch the array after `Return`. Another caller may already own it.
- Pass `clearArray: true` when the bytes are sensitive, so the next renter does not read them. The lab does it on every return.

## Endpoints

| Method | Path | Result |
| --- | --- | --- |
| GET | `/health` | 200 liveness. |
| GET | `/async/wait-burst?waitMode=&waitCount=` | Await or blocking burst. 400 when `waitMode` is not `await` or `block`, or `waitCount` is outside 1–32. |
| GET | `/async/cancellable-wait?durationMs=&cancelAfterMs=` | Completed or cancelled wait. `durationMs` is required, 1–10000. `cancelAfterMs` is optional, 1–10000. |
| GET | `/async/channel?capacity=&items=&fullMode=` | Bounded channel with a slow consumer. `fullMode` is `wait` or `dropOldest`. `capacity` is 1–100. `items` is 1–200. |
| GET | `/async/timeout?durationMs=&timeoutMs=&clientCancelAfterMs=` | `completed`, `timedOut` or `clientCancelled`. `durationMs` and `timeoutMs` are required, 1–10000. `clientCancelAfterMs` is optional, 1–10000. |
| GET | `/memory/scoped-buffer` | Live buffers after the scope disposes. |
| GET | `/memory/orphaned-buffer` | Live buffers after a skipped dispose. |
| GET | `/memory/string-concat?partCount=` | Allocations for repeated string append. 400 when `partCount` is outside 1–5000. |
| GET | `/memory/string-builder?partCount=` | Allocations for the builder. Same `partCount` rule. |
| GET | `/memory/new-buffer?size=&iterations=` | Allocations for a new `byte[]` per iteration. `size` is 1–65536. `iterations` is 1–1000. |
| GET | `/memory/pooled-buffer?size=&iterations=` | Allocations for `ArrayPool<byte>.Shared`. Same `size` and `iterations` rules. |

## Concepts

Each concept says what it is, where it is in the code, how it can fail in production, and what not to say. Every production failure below is hypothetical: a plausible scenario, not an incident that was seen.

### Await versus blocking

- **What it is.** `await` gives the thread back while the delay runs. `GetAwaiter().GetResult()` keeps the thread until the delay ends, so the number of threads limits how many waits can overlap.
- **Code.** `LabPool.cs`: `LabPool.RunAsync` starts every `Task.Delay` and awaits `Task.WhenAll` when the mode is `await`. When it is `block`, it queues `LabPool.Block` with `Task.Run`, and `Block` takes one of the `WorkerCap` slots and calls `GetResult`. The endpoint is the `/async/wait-burst` handler in `Program.cs`.
- **Production failure, hypothetical.** A handler calls an async HTTP client with `.Result`. It works with little traffic. In a peak, every request holds a thread pool thread, the pool adds threads slowly, and latency rises on all endpoints, including the ones that call nothing. CPU stays low, so the dashboard points away from the cause.
- **Do not say** "`await` makes the call faster" or "`await` runs it on another thread". One delay takes the same 150 milliseconds both ways. What changes is that no thread is held while it runs.

### Cancellation

- **What it is.** A `CancellationToken` is a request to stop, not a forced stop. The work ends early only where the code checks the token or passes it to a call that does.
- **Code.** `Program.cs`, the `/async/cancellable-wait` handler: `CreateLinkedTokenSource(requestAborted)` with `CancelAfter`, then `ThrowIfCancellationRequested` and `Task.Delay(slice, linked.Token)` in each step. `ChannelLab.cs`: when the producer is cancelled, `ChannelLab.RunAsync` also waits for the consumer to stop before it throws, so no work outlives the request.
- **Production failure, hypothetical.** A report endpoint accepts the token but does not pass it to the database query. Users who get tired of waiting reload the page. Each reload leaves the previous query running, and the database does the same work several times for callers that already left.
- **Do not say** "the action has a `CancellationToken` parameter, so it is cancellable". If nothing reads the token, the work runs to the end.

### Buffer disposal

- **What it is.** `Dispose` releases what an object holds at a known moment. The dependency injection container disposes what a scope created when that scope ends. An object created with `new` belongs to the code that created it.
- **Code.** `Buffers.cs`: the `ReportBuffer` constructor calls `BufferTracker.Increment` and `ReportBuffer.Dispose` calls `BufferTracker.Decrement` only once. `Program.cs`: the `/memory/scoped-buffer` handler resolves the buffer inside `await using` of an `AsyncServiceScope`. The `/memory/orphaned-buffer` handler uses `new ReportBuffer(tracker)` and never disposes it.
- **Production failure, hypothetical.** A handler creates a database connection with `new` and an early `return` skips its `Dispose`. Every response is 200. Hours later the connection pool is empty, and an unrelated endpoint starts to fail with timeouts while it waits for a connection.
- **Do not say** "the garbage collector calls `Dispose`". It reclaims memory and runs finalizers, when a type has one. `ReportBuffer` has none, so `liveBuffers` never goes back down, even after the object itself is collected.

### String building

- **What it is.** A `string` is immutable, so each `+=` in a loop copies all the text so far into a new string. The bytes copied grow with the square of the number of appends. `StringBuilder` appends into internal chunks and copies the text once, in `ToString`.
- **Code.** `Program.cs`: `text += "a"` in the `/memory/string-concat` handler, and `StringBuilder.Append` with one `ToString` in the `/memory/string-builder` handler. Both measure with `GC.GetAllocatedBytesForCurrentThread`.
- **Production failure, hypothetical.** An export builds a CSV with `+=` for each row. It is fine with the hundred rows of the test data. A customer exports fifty thousand, and the process spends its time copying and collecting large strings, which slows down every other request.
- **Do not say** "always use `StringBuilder` instead of `+`". For a few known pieces, one expression such as `a + b + c` or an interpolated string builds the result once. The cost comes from appending in a loop.

### Backpressure with `Channel<T>`

*Lab practice.*

- **What it is.** A bounded channel caps how much work waits in memory. When it is full, `BoundedChannelFullMode` decides: `Wait` makes the writer wait, `DropOldest` throws away the oldest item and accepts the new one.
- **Code.** `ChannelLab.cs`: `ChannelLab.RunAsync` calls `Channel.CreateBounded` with an `itemDropped` callback, then `TryWrite`, and `WriteAsync` when the channel is full. `ChannelLab.ConsumeAsync` reads with `ReadAllAsync`.
- **Production failure, hypothetical.** A queue consumer (for example a Service Bus processor) buffers messages in a `DropOldest` channel to keep up with a burst. The handler completes every message it received, the dashboard shows no errors, and the work in the dropped items is gone. Nothing logs it, because dropping is not an error. The `itemDropped` callback, or a `Wait` channel that pushes back on the receiver, is where it would show up.
- **Do not say** "a bounded channel never loses data". It only holds at most `capacity`. With `Wait` the producer slows down. With any drop mode, items leave without an exception.

### `ArrayPool<byte>`

*Lab practice.*

- **What it is.** A shared pool of arrays that a hot path rents and returns instead of allocating, so the garbage collector sees fewer short-lived buffers.
- **Code.** `PooledBuffers.cs`: `PooledBuffers.Rent` calls `ArrayPool<byte>.Shared.Rent`, and `Return` in `finally` with `clearArray: true`. `PooledBuffers.Allocate` is the other path, with `new byte[size]`.
- **Production failure, hypothetical.** A handler rents a buffer, starts an async write, and returns the array before the write finishes. The next request rents the same array and its bytes appear in the first response. No exception, no crash, only mixed data that is hard to reproduce.
- **Do not say** "`Rent(size)` gives me an array of length `size`". It gives one at least that long. Code that uses `buffer.Length` instead of `size` reads stale bytes.

### Timeout and client cancellation

- **What it is.** `CreateLinkedTokenSource(RequestAborted)` plus `CancelAfter(timeoutMs)` gives one token that fires on either cause. Checking which source fired tells a timeout apart from a caller that left.
- **Code.** `Program.cs`, the `/async/timeout` handler: the two linked sources, `clientGone` and `timeout`, and `catch (OperationCanceledException) when (clientGone.IsCancellationRequested)`.
- **Production failure, hypothetical.** A service counts every `OperationCanceledException` as a timeout. When users close the browser during slow pages, the timeout alert fires and someone raises the timeout, which does not help, because the callers were leaving, not waiting.
- **Do not say** "`CancelAfter` stops the work". It only cancels the token. The work stops when the code passes that token down or checks it, as `Task.Delay(durationMs, token)` does here.

## Limits

- The two-worker pool is artificial. It makes blocking visible on a laptop.
- `peakThreads` counts only the two lab slots. The `await` path never asks for one, so its 0 comes from the design and is not a thread measurement. In `block` mode the waits that are queued for a slot also hold real thread pool threads.
- `waitMode=block` is not a pattern for production.
- The memory counters use `GC.GetAllocatedBytesForCurrentThread`. They are lab numbers, not a profiler.
- The channel consumer waits 10 milliseconds per item. On Windows a short `Task.Delay` rounds up to the timer tick, so `fullMode=wait` with `items=50` takes under a second and `items=200` can take about three.
- A real client disconnect is not tested. `clientCancelAfterMs` fires the same kind of linked token without closing the connection.
- Swagger is only registered in Development.

---

I hope the counters in this repository help you see which wait kept a worker, and which request returned 200 without giving its objects back.

Sevann Radhak
