using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Optimisarr.Api.Library;
using Optimisarr.Api.Queue;
using Optimisarr.Api.Workers;
using Optimisarr.Core.Queue;
using Optimisarr.Api.Replacement;
using Optimisarr.Data;

namespace Optimisarr.Tests;

/// <summary>A finished local encode frees its video slot while it waits for a check, up to a bounded backlog.</summary>
[Collection(TokenedApiCollection.Name)]
public sealed class CheckLaneTests : IAsyncLifetime
{
    private readonly string _root = Directory.CreateTempSubdirectory("optimisarr-check-lane-").FullName;
    private readonly ServiceProvider _services;
    private readonly QueueDispatcher _dispatcher;
    private readonly CancellationTokenSource _cancellation = new();

    public CheckLaneTests(AdminTokenAuthEndpointTests.TokenedApi api)
    {
        var services = new ServiceCollection();
        services.AddDbContext<OptimisarrDbContext>(options =>
            options.UseSqlite($"Data Source={Path.Combine(_root, "lanes.db")};Pooling=False"));
        services.AddScoped<SettingsStore>();
        services.AddSingleton(api.Services.GetRequiredService<RemoteWorkersFeature>());
        services.AddSingleton(api.Services.GetRequiredService<ReplacementCoordinator>());
        _services = services.BuildServiceProvider();
        _dispatcher = ActivatorUtilities.CreateInstance<QueueDispatcher>(api.Services,
            _services.GetRequiredService<IServiceScopeFactory>());
    }

    public async Task InitializeAsync()
    {
        await using var scope = _services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<OptimisarrDbContext>().Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync()
    {
        await _cancellation.CancelAsync();
        _cancellation.Dispose();
        _dispatcher.Dispose();
        await _services.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task A_finished_encode_takes_a_free_check_slot_and_gives_up_its_video_slot()
    {
        Start(1, WorkloadLane.Video);

        await Enter(1).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(new WorkloadSlots(0, 0, 0, 1), _dispatcher.RunningSlots());
    }

    [Fact]
    public async Task A_finished_encode_releases_its_video_slot_while_it_waits_for_a_check()
    {
        Start(1, WorkloadLane.Checks);
        Start(2, WorkloadLane.Video);

        var waiting = Enter(2);
        await Task.Delay(200);

        Assert.False(waiting.IsCompleted);
        Assert.True(_dispatcher.IsWaitingForCheck(2));
        Assert.Equal(new WorkloadSlots(0, 0, 0, 1), _dispatcher.RunningSlots());
        var lanes = (await _dispatcher.GetDispatchStatusAsync(default)).WorkloadLanes!;
        Assert.Equal(new WorkloadLaneStatus("Checks", 1, 1, 1, "All check slots are busy."),
            lanes.Single(lane => lane.Lane == "Checks"));
        Assert.Equal(["Video", "Checks"], lanes.Take(2).Select(lane => lane.Lane));

        _dispatcher.Release(1);
        await waiting.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(_dispatcher.IsWaitingForCheck(2));
        Assert.Equal(new WorkloadSlots(0, 0, 0, 1), _dispatcher.RunningSlots());
    }

    [Fact]
    public async Task A_full_backlog_keeps_the_video_slot_and_checks_run_oldest_first()
    {
        Start(1, WorkloadLane.Checks);
        var waiting = new List<Task>();
        foreach (var id in new[] { 2, 3, 4 })
        {
            Start(id, WorkloadLane.Video);
            waiting.Add(Enter(id));
        }
        await Task.Delay(200);

        Assert.Equal(new WorkloadSlots(1, 0, 0, 1), _dispatcher.RunningSlots());

        _dispatcher.Release(1);
        await waiting[0].WaitAsync(TimeSpan.FromSeconds(10));
        // The backlog has room again, so the job that was holding a video slot gives it up.
        await Task.Delay(TimeSpan.FromSeconds(4));

        Assert.False(waiting[1].IsCompleted);
        Assert.False(waiting[2].IsCompleted);
        Assert.Equal(new WorkloadSlots(0, 0, 0, 1), _dispatcher.RunningSlots());
    }

    [Fact]
    public async Task A_raised_limit_applies_to_a_job_already_waiting()
    {
        Start(1, WorkloadLane.Checks);
        Start(2, WorkloadLane.Video);
        var waiting = Enter(2);

        await using (var scope = _services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
            var settings = await store.GetQueueSettingsAsync(default);
            await store.SetQueueSettingsAsync(settings with { CheckSlots = 2 }, default);
        }
        await waiting.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(new WorkloadSlots(0, 0, 0, 2), _dispatcher.RunningSlots());
    }

    [Fact]
    public async Task Two_waiting_jobs_cannot_both_take_one_check_slot()
    {
        Start(1, WorkloadLane.Video);
        Start(2, WorkloadLane.Video);

        var first = Task.Run(() => Enter(1));
        var second = Task.Run(() => Enter(2));
        await Task.WhenAny(first, second).WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(200);

        Assert.False(first.IsCompleted && second.IsCompleted);
        Assert.Equal(new WorkloadSlots(0, 0, 0, 1), _dispatcher.RunningSlots());
    }

    [Fact]
    public async Task Cancelling_a_waiting_job_stops_the_wait()
    {
        Start(1, WorkloadLane.Checks);
        Start(2, WorkloadLane.Video);
        var waiting = Enter(2);

        await _cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(new WorkloadSlots(0, 0, 0, 1), _dispatcher.RunningSlots());
    }

    [Theory]
    [InlineData(WorkloadLane.NonVideo)]
    [InlineData(WorkloadLane.Evidence)]
    [InlineData(WorkloadLane.Checks)]
    public async Task Jobs_outside_the_video_lane_do_not_wait(WorkloadLane lane)
    {
        Start(1, WorkloadLane.Checks);
        Start(2, lane);
        var before = _dispatcher.RunningSlots();

        await Enter(2).WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(before, _dispatcher.RunningSlots());
    }

    [Fact]
    public async Task A_software_retry_returns_to_the_video_lane_without_waiting()
    {
        Start(1, WorkloadLane.Video);
        await Enter(1).WaitAsync(TimeSpan.FromSeconds(10));
        Start(2, WorkloadLane.Video);

        _dispatcher.ReturnToVideoLane(1);

        Assert.Equal(new WorkloadSlots(2, 0, 0, 0), _dispatcher.RunningSlots());
    }

    [Fact]
    public void A_full_lane_refuses_a_delivered_candidate()
    {
        Start(1, WorkloadLane.Checks);

        Assert.False(_dispatcher.TryRegister(2, _cancellation, WorkloadLane.Checks, capacity: 1));
        Assert.False(_dispatcher.IsRunning(2));
    }

    private void Start(int jobId, WorkloadLane lane) =>
        Assert.True(_dispatcher.TryRegister(jobId, new CancellationTokenSource(), lane, capacity: int.MaxValue));

    private Task Enter(int jobId) => _dispatcher.EnterCheckLaneAsync(jobId, _cancellation.Token);
}
