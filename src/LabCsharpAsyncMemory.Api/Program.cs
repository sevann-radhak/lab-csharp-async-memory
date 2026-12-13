using LabCsharpAsyncMemory.Api;
using Microsoft.OpenApi;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton<LabPool>();
builder.Services.AddSingleton<BufferTracker>();
builder.Services.AddScoped<ReportBuffer>();

builder.Services.AddOpenApi(options =>
{
    _ = options.AddDocumentTransformer((document, _, _) =>
    {
        document.Info.Title = "lab-csharp-async-memory";
        document.Info.Version = "v1";
        document.Info.Description =
            """
            Where a wait holds a worker, where a token stops the loop, and what a request still owes after it returns 200.

            GET /async/wait-burst compares waitMode=await with waitMode=block. await does not hold a worker during the delay. block holds one with GetResult. Do not copy the blocking path into a real API.

            GET /async/cancellable-wait runs for durationMs and checks the token between steps. cancelAfterMs fires that token without closing the browser.

            GET /async/channel pushes a fast producer into a bounded Channel with a slow consumer. fullMode=wait slows the producer down. fullMode=dropOldest loses items without an error.

            GET /async/timeout links the request token with CancelAfter and reports completed, timedOut or clientCancelled.

            GET /memory/scoped-buffer disposes the buffer with the scope. GET /memory/orphaned-buffer does not. GET /memory/string-concat and GET /memory/string-builder build the same text at different allocation cost. GET /memory/pooled-buffer and GET /memory/new-buffer do the same for byte buffers.
            """;
        return Task.CompletedTask;
    });

    // Swagger UI rejects a required integer when OpenAPI emits type ["integer", "string"].
    _ = options.AddSchemaTransformer((schema, _, _) =>
    {
        if (schema.Type is JsonSchemaType type
            && type.HasFlag(JsonSchemaType.Integer)
            && type.HasFlag(JsonSchemaType.String))
        {
            JsonSchemaType integer = JsonSchemaType.Integer;
            if (type.HasFlag(JsonSchemaType.Null))
            {
                integer |= JsonSchemaType.Null;
            }

            schema.Type = integer;
        }

        return Task.CompletedTask;
    });
});

WebApplication app = builder.Build();

if (app.Environment.IsDevelopment())
{
    _ = app.MapOpenApi();
    _ = app.UseSwaggerUI(options =>
    {
        options.SwaggerEndpoint("/openapi/v1.json", "lab-csharp-async-memory v1");
        options.DocumentTitle = "lab-csharp-async-memory";
        options.DisplayRequestDuration();
        options.EnableTryItOutByDefault();
    });
}

app.MapGet("/health", () => Results.Ok(new { status = "ok" }))
    .WithName("GetHealth")
    .WithTags("Health")
    .WithSummary("Liveness probe")
    .WithDescription("Returns 200 when the process can serve HTTP. It does not run a wait or allocate a buffer.")
    .AllowAnonymous();

app.MapGet("/async/wait-burst", async (
        [Description("How the wait is observed. await releases the worker during the delay. block holds a worker with GetResult. Required.")] string waitMode,
        [Description("How many waits to run. Required. From 1 to 32. The guide uses 16.")] int waitCount,
        LabPool pool,
        CancellationToken cancellationToken) =>
    {
        if (waitMode is not ("await" or "block"))
        {
            return QueryProblems.Invalid(
                "waitMode",
                "waitMode must be await or block. await releases the worker during the delay. block holds a worker with GetResult.");
        }

        if (waitCount is < 1 or > 32)
        {
            return QueryProblems.Invalid(
                "waitCount",
                "waitCount must be from 1 to 32. The guide compares 16 waits.");
        }

        BurstResult result = await pool.RunAsync(waitMode, waitCount, cancellationToken);
        return Results.Ok(result);
    })
    .WithName("GetWaitBurst")
    .WithTags("Async")
    .WithSummary("Compare an awaited delay with a blocking delay")
    .WithDescription(
        "Runs waitCount delays of 150 milliseconds on a lab pool of two workers. " +
        "waitMode=await leaves peakThreads at 0. waitMode=block keeps a worker for each delay, so peakThreads is 2 and elapsedMs is several times longer. " +
        "Do not copy waitMode=block into a real API.")
    .Produces<BurstResult>(StatusCodes.Status200OK)
    .ProducesValidationProblem(StatusCodes.Status400BadRequest);

app.MapGet("/async/cancellable-wait", async (
        [Description("How long the handler should keep working, in milliseconds. Required. From 1 to 10000.")] int durationMs,
        [Description("Cancel the wait this many milliseconds after it starts. Optional. From 1 to 10000. Omit it to let durationMs finish.")] int? cancelAfterMs,
        CancellationToken requestAborted) =>
    {
        if (durationMs is < 1 or > 10000)
        {
            return QueryProblems.Invalid(
                "durationMs",
                "durationMs must be from 1 to 10000. It is the length of the wait in milliseconds. Example: durationMs=400.");
        }

        if (cancelAfterMs is < 1 or > 10000)
        {
            return QueryProblems.Invalid(
                "cancelAfterMs",
                "cancelAfterMs must be from 1 to 10000 when it is sent. It cancels the wait that many milliseconds after the call starts. Omit it to let durationMs finish.");
        }

        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        if (cancelAfterMs is int afterMs)
        {
            linked.CancelAfter(afterMs);
        }

        Stopwatch clock = Stopwatch.StartNew();
        int waited = 0;
        try
        {
            while (waited < durationMs)
            {
                linked.Token.ThrowIfCancellationRequested();
                int slice = Math.Min(50, durationMs - waited);
                await Task.Delay(slice, linked.Token);
                waited += slice;
            }

            return Results.Ok(new WorkResult(true, false, clock.ElapsedMilliseconds));
        }
        catch (OperationCanceledException)
        {
            return Results.Ok(new WorkResult(false, true, clock.ElapsedMilliseconds));
        }
    })
    .WithName("GetCancellableWait")
    .WithTags("Async")
    .WithSummary("Run a wait that stops when its token is cancelled")
    .WithDescription(
        "The handler checks the token between steps of at most 50 milliseconds. " +
        "durationMs=4000 and cancelAfterMs=200 returns completed false and cancelled true, with elapsedMs well under 4000. " +
        "durationMs=400 without cancelAfterMs finishes the wait. A token that the loop never reads would not stop it.")
    .Produces<WorkResult>(StatusCodes.Status200OK)
    .ProducesValidationProblem(StatusCodes.Status400BadRequest);

app.MapGet("/async/channel", async (
        [Description("How many items the channel holds before it is full. Required. From 1 to 100. The guide uses 5.")] int capacity,
        [Description("How many items the fast producer writes. Required. From 1 to 200. The guide uses 50.")] int items,
        [Description("What a full channel does. wait stops the producer. dropOldest discards the oldest item without an error. Required.")] string fullMode,
        CancellationToken requestAborted) =>
    {
        if (fullMode is not ("wait" or "dropOldest"))
        {
            return QueryProblems.Invalid(
                "fullMode",
                "fullMode must be wait or dropOldest. wait stops the producer at a full channel. dropOldest discards the oldest item.");
        }

        if (capacity is < 1 or > 100)
        {
            return QueryProblems.Invalid(
                "capacity",
                "capacity must be from 1 to 100. It is how many items the channel holds. The guide uses capacity=5.");
        }

        if (items is < 1 or > 200)
        {
            return QueryProblems.Invalid(
                "items",
                "items must be from 1 to 200. It is how many items the producer writes. The guide uses items=50.");
        }

        ChannelResult result = await ChannelLab.RunAsync(capacity, items, fullMode, requestAborted);
        return Results.Ok(result);
    })
    .WithName("GetChannel")
    .WithTags("Async")
    .WithSummary("Push a fast producer into a bounded channel with a slow consumer")
    .WithDescription(
        "The producer writes without delay. The consumer spends 10 milliseconds on each item. " +
        "fullMode=wait keeps dropped at 0 and consumed equal to items, and producerWaits shows how often the producer had to stop. " +
        "fullMode=dropOldest never stops the producer, and dropped counts the items the channel discarded while the response is still 200.")
    .Produces<ChannelResult>(StatusCodes.Status200OK)
    .ProducesValidationProblem(StatusCodes.Status400BadRequest);

app.MapGet("/async/timeout", async (
        [Description("How long the work takes, in milliseconds. Required. From 1 to 10000.")] int durationMs,
        [Description("Give up on the work after this many milliseconds. Required. From 1 to 10000.")] int timeoutMs,
        [Description("Simulate the caller hanging up this many milliseconds after the call starts. Optional. From 1 to 10000.")] int? clientCancelAfterMs,
        CancellationToken requestAborted) =>
    {
        if (durationMs is < 1 or > 10000)
        {
            return QueryProblems.Invalid(
                "durationMs",
                "durationMs must be from 1 to 10000. It is the length of the work in milliseconds. Example: durationMs=400.");
        }

        if (timeoutMs is < 1 or > 10000)
        {
            return QueryProblems.Invalid(
                "timeoutMs",
                "timeoutMs must be from 1 to 10000. The work is cancelled that many milliseconds after the call starts.");
        }

        if (clientCancelAfterMs is < 1 or > 10000)
        {
            return QueryProblems.Invalid(
                "clientCancelAfterMs",
                "clientCancelAfterMs must be from 1 to 10000 when it is sent. It simulates the caller hanging up. Omit it for a normal call.");
        }

        // clientGone follows RequestAborted. clientCancelAfterMs fires it as if the caller had closed the connection.
        using CancellationTokenSource clientGone = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        if (clientCancelAfterMs is int hangUpMs)
        {
            clientGone.CancelAfter(hangUpMs);
        }

        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(clientGone.Token);
        timeout.CancelAfter(timeoutMs);

        Stopwatch clock = Stopwatch.StartNew();
        try
        {
            await Task.Delay(durationMs, timeout.Token);
            return Results.Ok(new TimeoutResult("completed", clock.ElapsedMilliseconds));
        }
        catch (OperationCanceledException) when (clientGone.IsCancellationRequested)
        {
            // With a real disconnect nobody reads this body. The point is to stop the work and not log it as a timeout.
            return Results.Ok(new TimeoutResult("clientCancelled", clock.ElapsedMilliseconds));
        }
        catch (OperationCanceledException)
        {
            return Results.Ok(new TimeoutResult("timedOut", clock.ElapsedMilliseconds));
        }
    })
    .WithName("GetTimeout")
    .WithTags("Async")
    .WithSummary("Stop the work on a timeout or when the caller goes away, and say which one happened")
    .WithDescription(
        "Links RequestAborted with CancelAfter(timeoutMs). " +
        "durationMs=100 and timeoutMs=2000 returns completed. durationMs=4000 and timeoutMs=200 returns timedOut. " +
        "clientCancelAfterMs=100 with a longer timeoutMs returns clientCancelled. The lab returns 200 for all three so the outcome can be read.")
    .Produces<TimeoutResult>(StatusCodes.Status200OK)
    .ProducesValidationProblem(StatusCodes.Status400BadRequest);

app.MapGet("/memory/scoped-buffer", async (IServiceScopeFactory scopes, BufferTracker tracker) =>
    {
        await using (AsyncServiceScope scope = scopes.CreateAsyncScope())
        {
            _ = scope.ServiceProvider.GetRequiredService<ReportBuffer>();
        }

        return Results.Ok(new BufferResult(tracker.Live));
    })
    .WithName("GetScopedBuffer")
    .WithTags("Memory")
    .WithSummary("Create a scoped buffer and dispose it with the scope")
    .WithDescription("liveBuffers after the call does not include this buffer. A second call reports the same liveBuffers.")
    .Produces<BufferResult>(StatusCodes.Status200OK);

app.MapGet("/memory/orphaned-buffer", (BufferTracker tracker) =>
    {
        _ = new ReportBuffer(tracker);
        return Results.Ok(new BufferResult(tracker.Live));
    })
    .WithName("GetOrphanedBuffer")
    .WithTags("Memory")
    .WithSummary("Create a buffer and do not dispose it")
    .WithDescription("The response is still 200. liveBuffers rises by one on every call because Dispose never runs.")
    .Produces<BufferResult>(StatusCodes.Status200OK);

app.MapGet("/memory/string-concat", (
        [Description("How many one-character pieces to append. Required. From 1 to 5000. The guide uses 2000.")] int partCount) =>
    {
        if (partCount is < 1 or > 5000)
        {
            return QueryProblems.Invalid(
                "partCount",
                "partCount must be from 1 to 5000. It is how many characters are appended. The guide uses partCount=2000.");
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        string text = "";
        for (int index = 0; index < partCount; index++)
        {
            text += "a";
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        return Results.Ok(new AllocationResult(text.Length, allocated));
    })
    .WithName("GetStringConcat")
    .WithTags("Memory")
    .WithSummary("Build a string by appending one character at a time")
    .WithDescription(
        "Each append copies the text so far into a new string. " +
        "Compare allocatedBytes with GET /memory/string-builder for the same partCount. length matches. allocatedBytes does not.")
    .Produces<AllocationResult>(StatusCodes.Status200OK)
    .ProducesValidationProblem(StatusCodes.Status400BadRequest);

app.MapGet("/memory/string-builder", (
        [Description("How many one-character pieces to append. Required. From 1 to 5000. The guide uses 2000.")] int partCount) =>
    {
        if (partCount is < 1 or > 5000)
        {
            return QueryProblems.Invalid(
                "partCount",
                "partCount must be from 1 to 5000. It is how many characters are appended. The guide uses partCount=2000.");
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        StringBuilder builderText = new();
        for (int index = 0; index < partCount; index++)
        {
            _ = builderText.Append('a');
        }

        string text = builderText.ToString();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        return Results.Ok(new AllocationResult(text.Length, allocated));
    })
    .WithName("GetStringBuilder")
    .WithTags("Memory")
    .WithSummary("Build the same string with a StringBuilder")
    .WithDescription(
        "The builder appends into internal chunks and copies the text once at the end. " +
        "length matches GET /memory/string-concat for the same partCount. allocatedBytes stays much lower.")
    .Produces<AllocationResult>(StatusCodes.Status200OK)
    .ProducesValidationProblem(StatusCodes.Status400BadRequest);

app.MapGet("/memory/pooled-buffer", (
        [Description("Bytes each iteration needs. Required. From 1 to 65536. The guide uses 4096.")] int size,
        [Description("How many times the buffer is rented, written and returned. Required. From 1 to 1000. The guide uses 100.")] int iterations) =>
    {
        IResult? invalid = BufferQuery.Validate(size, iterations);
        return invalid ?? Results.Ok(PooledBuffers.Rent(size, iterations));
    })
    .WithName("GetPooledBuffer")
    .WithTags("Memory")
    .WithSummary("Rent a byte buffer from ArrayPool.Shared and return it every iteration")
    .WithDescription(
        "Return runs in finally with clearArray true. arrayLength can be larger than size, because the pool hands out power-of-two buckets. " +
        "Compare allocatedBytes with GET /memory/new-buffer for the same size and iterations.")
    .Produces<BufferAllocationResult>(StatusCodes.Status200OK)
    .ProducesValidationProblem(StatusCodes.Status400BadRequest);

app.MapGet("/memory/new-buffer", (
        [Description("Bytes each iteration needs. Required. From 1 to 65536. The guide uses 4096.")] int size,
        [Description("How many times a new buffer is allocated and written. Required. From 1 to 1000. The guide uses 100.")] int iterations) =>
    {
        IResult? invalid = BufferQuery.Validate(size, iterations);
        return invalid ?? Results.Ok(PooledBuffers.Allocate(size, iterations));
    })
    .WithName("GetNewBuffer")
    .WithTags("Memory")
    .WithSummary("Allocate a new byte buffer every iteration")
    .WithDescription(
        "Every iteration is a new array for the garbage collector. " +
        "allocatedBytes grows with size times iterations. GET /memory/pooled-buffer does the same work with far fewer bytes.")
    .Produces<BufferAllocationResult>(StatusCodes.Status200OK)
    .ProducesValidationProblem(StatusCodes.Status400BadRequest);

app.Run();

public partial class Program;

internal static class QueryProblems
{
    public static IResult Invalid(string name, string message)
    {
        return Results.ValidationProblem(
            new Dictionary<string, string[]> { [name] = [message] },
            title: "The query is not valid.",
            detail: message);
    }
}

internal static class BufferQuery
{
    public static IResult? Validate(int size, int iterations)
    {
        if (size is < 1 or > 65536)
        {
            return QueryProblems.Invalid(
                "size",
                "size must be from 1 to 65536. It is how many bytes each iteration needs. The guide uses size=4096.");
        }

        return iterations is < 1 or > 1000
            ? QueryProblems.Invalid(
                "iterations",
                "iterations must be from 1 to 1000. It is how many buffers are used one after another. The guide uses iterations=100.")
            : null;
    }
}
