using LabCsharpAsyncMemory.Api;
using System.Net;
using System.Text.Json;

namespace LabCsharpAsyncMemory.Tests;

public sealed class BehaviorTests(AsyncApiFactory factory) : IClassFixture<AsyncApiFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public async Task Blocking_holds_workers_and_takes_longer()
    {
        BurstPayload awaited = await GetBurst("await", 16);
        BurstPayload blocked = await GetBurst("block", 16);

        Assert.Equal("await", awaited.Pattern);
        Assert.Equal("GetResult", blocked.Pattern);
        Assert.True(awaited.PeakThreads <= 1);
        Assert.True(blocked.PeakThreads > awaited.PeakThreads);
        Assert.True(blocked.ElapsedMs > awaited.ElapsedMs * 2, $"block {blocked.ElapsedMs} await {awaited.ElapsedMs}");
    }

    [Fact]
    public async Task Cancel_after_stops_the_wait()
    {
        WorkPayload cancelled = await GetWork("durationMs=4000&cancelAfterMs=200");
        WorkPayload finished = await GetWork("durationMs=400");

        Assert.False(cancelled.Completed);
        Assert.True(cancelled.Cancelled);
        Assert.True(cancelled.ElapsedMs < 1000);
        Assert.True(finished.Completed);
        Assert.False(finished.Cancelled);
    }

    [Fact]
    public async Task Scoped_buffer_returns_and_orphaned_buffer_does_not()
    {
        int first = await GetLive("/memory/scoped-buffer");
        int second = await GetLive("/memory/scoped-buffer");
        int orphan = await GetLive("/memory/orphaned-buffer");
        int again = await GetLive("/memory/orphaned-buffer");

        Assert.Equal(first, second);
        Assert.Equal(orphan + 1, again);
    }

    [Fact]
    public async Task Concat_allocates_more_than_the_builder_for_the_same_text()
    {
        AllocationPayload concat = await GetAllocation("/memory/string-concat?partCount=2000");
        AllocationPayload builder = await GetAllocation("/memory/string-builder?partCount=2000");

        Assert.Equal(concat.Length, builder.Length);
        Assert.Equal(2000, concat.Length);
        Assert.True(concat.AllocatedBytes > builder.AllocatedBytes * 5);
    }

    [Fact]
    public async Task Invalid_query_names_the_field_and_the_allowed_range()
    {
        HttpResponseMessage burst = await _client.GetAsync("/async/wait-burst?waitMode=spin&waitCount=16");
        HttpResponseMessage duration = await _client.GetAsync("/async/cancellable-wait?durationMs=0");
        HttpResponseMessage cancel = await _client.GetAsync("/async/cancellable-wait?durationMs=400&cancelAfterMs=0");
        HttpResponseMessage parts = await _client.GetAsync("/memory/string-concat?partCount=9000");

        Assert.Equal(HttpStatusCode.BadRequest, burst.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, duration.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, cancel.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, parts.StatusCode);

        string burstBody = await burst.Content.ReadAsStringAsync();
        string durationBody = await duration.Content.ReadAsStringAsync();
        string cancelBody = await cancel.Content.ReadAsStringAsync();
        string partsBody = await parts.Content.ReadAsStringAsync();

        Assert.Contains("waitMode must be await or block", burstBody, StringComparison.Ordinal);
        Assert.Contains("durationMs must be from 1 to 10000", durationBody, StringComparison.Ordinal);
        Assert.Contains("cancelAfterMs must be from 1 to 10000", cancelBody, StringComparison.Ordinal);
        Assert.Contains("partCount must be from 1 to 5000", partsBody, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/async/wait-burst?waitMode=await&waitCount=33", "waitCount must be from 1 to 32")]
    [InlineData("/async/wait-burst?waitMode=await&waitCount=0", "waitCount must be from 1 to 32")]
    [InlineData("/async/cancellable-wait?durationMs=10001", "durationMs must be from 1 to 10000")]
    [InlineData("/memory/string-builder?partCount=0", "partCount must be from 1 to 5000")]
    [InlineData("/async/channel?capacity=5&items=50&fullMode=dropNewest", "fullMode must be wait or dropOldest")]
    [InlineData("/async/channel?capacity=0&items=50&fullMode=wait", "capacity must be from 1 to 100")]
    [InlineData("/async/channel?capacity=5&items=201&fullMode=wait", "items must be from 1 to 200")]
    [InlineData("/async/timeout?durationMs=0&timeoutMs=100", "durationMs must be from 1 to 10000")]
    [InlineData("/async/timeout?durationMs=100&timeoutMs=0", "timeoutMs must be from 1 to 10000")]
    [InlineData("/async/timeout?durationMs=100&timeoutMs=100&clientCancelAfterMs=0", "clientCancelAfterMs must be from 1 to 10000")]
    [InlineData("/memory/pooled-buffer?size=0&iterations=100", "size must be from 1 to 65536")]
    [InlineData("/memory/new-buffer?size=65537&iterations=100", "size must be from 1 to 65536")]
    [InlineData("/memory/pooled-buffer?size=4096&iterations=1001", "iterations must be from 1 to 1000")]
    public async Task Every_range_in_the_readme_is_enforced_with_the_same_wording(string path, string expected)
    {
        HttpResponseMessage response = await _client.GetAsync(path);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(expected, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Health_returns_ok()
    {
        HttpResponseMessage response = await _client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Channel_wait_slows_the_producer_and_loses_nothing()
    {
        ChannelPayload waited = await GetChannel("capacity=5&items=50&fullMode=wait");
        ChannelPayload dropping = await GetChannel("capacity=5&items=50&fullMode=dropOldest");

        Assert.Equal("wait", waited.FullMode);
        Assert.Equal(50, waited.Produced);
        Assert.Equal(50, waited.Consumed);
        Assert.Equal(0, waited.Dropped);
        Assert.True(waited.ProducerWaits > 0);
        Assert.InRange(waited.MaxQueueDepth, 1, 5);
        Assert.True(
            waited.ProducerElapsedMs > dropping.ProducerElapsedMs,
            $"wait producer {waited.ProducerElapsedMs} dropOldest producer {dropping.ProducerElapsedMs}");
    }

    [Fact]
    public async Task Channel_drop_oldest_loses_items_without_an_error()
    {
        ChannelPayload dropping = await GetChannel("capacity=5&items=50&fullMode=dropOldest");

        Assert.Equal("dropOldest", dropping.FullMode);
        Assert.Equal(50, dropping.Produced);
        Assert.True(dropping.Dropped > 0);
        Assert.True(dropping.Consumed < dropping.Produced);
        Assert.Equal(dropping.Produced, dropping.Consumed + dropping.Dropped);
        Assert.Equal(0, dropping.ProducerWaits);
        Assert.InRange(dropping.MaxQueueDepth, 1, 5);
    }

    [Fact]
    public async Task Channel_cancelled_mid_run_waits_for_the_consumer_to_stop()
    {
        using CancellationTokenSource cancellation = new();
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool consumerStopped = false;

        // The consumer holds the first item, so the producer fills the channel and waits. After the cancel,
        // the consumer needs a moment to clean up, and RunAsync must not finish before it does.
        Task<ChannelResult> run = ChannelLab.RunAsync(
            capacity: 1,
            items: 50,
            fullMode: "wait",
            processItem: async token =>
            {
                _ = started.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, token);
                }
                finally
                {
                    await Task.Delay(200, CancellationToken.None);
                    Volatile.Write(ref consumerStopped, true);
                }
            },
            cancellation.Token);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await cancellation.CancelAsync();

        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.True(Volatile.Read(ref consumerStopped), "RunAsync finished while the consumer was still running.");
    }

    [Fact]
    public async Task Pooled_buffer_allocates_less_than_a_new_buffer_each_time()
    {
        BufferAllocationPayload pooled = await GetBufferAllocation("/memory/pooled-buffer?size=3000&iterations=100");
        BufferAllocationPayload allocated = await GetBufferAllocation("/memory/new-buffer?size=3000&iterations=100");

        Assert.Equal("ArrayPool.Shared", pooled.Pattern);
        Assert.Equal("new byte[]", allocated.Pattern);
        Assert.True(pooled.ArrayLength > 3000, $"rented length {pooled.ArrayLength}");
        Assert.Equal(3000, allocated.ArrayLength);
        Assert.True(allocated.AllocatedBytes >= 3000L * 100);
        Assert.True(pooled.AllocatedBytes * 10 < allocated.AllocatedBytes, $"pool {pooled.AllocatedBytes} new {allocated.AllocatedBytes}");
    }

    [Fact]
    public async Task Timeout_tells_completed_timed_out_and_client_cancelled_apart()
    {
        TimeoutPayload completed = await GetTimeout("durationMs=50&timeoutMs=5000");
        TimeoutPayload timedOut = await GetTimeout("durationMs=4000&timeoutMs=100");
        TimeoutPayload clientCancelled = await GetTimeout("durationMs=8000&timeoutMs=5000&clientCancelAfterMs=100");

        Assert.Equal("completed", completed.Outcome);
        Assert.Equal("timedOut", timedOut.Outcome);
        Assert.True(timedOut.ElapsedMs < 4000);
        Assert.Equal("clientCancelled", clientCancelled.Outcome);
        Assert.True(clientCancelled.ElapsedMs < 5000);
    }

    [Fact]
    public async Task Duration_parameter_is_a_single_integer_in_the_openapi_document()
    {
        HttpResponseMessage response = await _client.GetAsync("/openapi/v1.json");
        _ = response.EnsureSuccessStatusCode();
        using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        JsonElement parameters = document.RootElement
            .GetProperty("paths")
            .GetProperty("/async/cancellable-wait")
            .GetProperty("get")
            .GetProperty("parameters");

        JsonElement duration = parameters.EnumerateArray().First(item => item.GetProperty("name").GetString() == "durationMs");
        JsonElement type = duration.GetProperty("schema").GetProperty("type");

        Assert.Equal(JsonValueKind.String, type.ValueKind);
        Assert.Equal("integer", type.GetString());
        Assert.True(duration.GetProperty("required").GetBoolean());
    }

    [Fact]
    public async Task Swagger_ui_is_available_in_development()
    {
        HttpResponseMessage response = await _client.GetAsync("/swagger/index.html");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private async Task<BurstPayload> GetBurst(string mode, int count)
    {
        HttpResponseMessage response = await _client.GetAsync($"/async/wait-burst?waitMode={mode}&waitCount={count}");
        _ = response.EnsureSuccessStatusCode();
        using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        JsonElement root = document.RootElement;
        return new BurstPayload(
            root.GetProperty("pattern").GetString()!,
            root.GetProperty("peakThreads").GetInt32(),
            root.GetProperty("elapsedMs").GetInt64());
    }

    private async Task<WorkPayload> GetWork(string query)
    {
        HttpResponseMessage response = await _client.GetAsync($"/async/cancellable-wait?{query}");
        _ = response.EnsureSuccessStatusCode();
        using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        JsonElement root = document.RootElement;
        return new WorkPayload(
            root.GetProperty("completed").GetBoolean(),
            root.GetProperty("cancelled").GetBoolean(),
            root.GetProperty("elapsedMs").GetInt64());
    }

    private async Task<int> GetLive(string path)
    {
        HttpResponseMessage response = await _client.GetAsync(path);
        _ = response.EnsureSuccessStatusCode();
        using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("liveBuffers").GetInt32();
    }

    private async Task<AllocationPayload> GetAllocation(string path)
    {
        HttpResponseMessage response = await _client.GetAsync(path);
        _ = response.EnsureSuccessStatusCode();
        using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        JsonElement root = document.RootElement;
        return new AllocationPayload(root.GetProperty("length").GetInt32(), root.GetProperty("allocatedBytes").GetInt64());
    }

    private async Task<ChannelPayload> GetChannel(string query)
    {
        HttpResponseMessage response = await _client.GetAsync($"/async/channel?{query}");
        _ = response.EnsureSuccessStatusCode();
        using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        JsonElement root = document.RootElement;
        return new ChannelPayload(
            root.GetProperty("fullMode").GetString()!,
            root.GetProperty("produced").GetInt32(),
            root.GetProperty("consumed").GetInt32(),
            root.GetProperty("dropped").GetInt32(),
            root.GetProperty("maxQueueDepth").GetInt32(),
            root.GetProperty("producerWaits").GetInt32(),
            root.GetProperty("producerElapsedMs").GetInt64());
    }

    private async Task<BufferAllocationPayload> GetBufferAllocation(string path)
    {
        HttpResponseMessage response = await _client.GetAsync(path);
        _ = response.EnsureSuccessStatusCode();
        using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        JsonElement root = document.RootElement;
        return new BufferAllocationPayload(
            root.GetProperty("pattern").GetString()!,
            root.GetProperty("arrayLength").GetInt32(),
            root.GetProperty("allocatedBytes").GetInt64());
    }

    private async Task<TimeoutPayload> GetTimeout(string query)
    {
        HttpResponseMessage response = await _client.GetAsync($"/async/timeout?{query}");
        _ = response.EnsureSuccessStatusCode();
        using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        JsonElement root = document.RootElement;
        return new TimeoutPayload(root.GetProperty("outcome").GetString()!, root.GetProperty("elapsedMs").GetInt64());
    }

    private sealed record ChannelPayload(
        string FullMode,
        int Produced,
        int Consumed,
        int Dropped,
        int MaxQueueDepth,
        int ProducerWaits,
        long ProducerElapsedMs);

    private sealed record BufferAllocationPayload(string Pattern, int ArrayLength, long AllocatedBytes);

    private sealed record TimeoutPayload(string Outcome, long ElapsedMs);

    private sealed record BurstPayload(string Pattern, int PeakThreads, long ElapsedMs);

    private sealed record WorkPayload(bool Completed, bool Cancelled, long ElapsedMs);

    private sealed record AllocationPayload(int Length, long AllocatedBytes);
}

public sealed class AsyncApiFactory : Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>;
