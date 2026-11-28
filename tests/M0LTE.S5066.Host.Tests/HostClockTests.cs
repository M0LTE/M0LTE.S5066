using M0LTE.S5066.Client;
using M0LTE.S5066.Core.Runtime;
using M0LTE.S5066.Core.Sis;
using M0LTE.S5066.Host.Modem;
using Microsoft.Extensions.Time.Testing;

namespace M0LTE.S5066.Host.Tests;

/// <summary>
/// The host on a fake clock (issue #125). No test here waits on real time: the loop is a thread-pool
/// task, so a test that needs it parked blocks on <see cref="NodeHost.Waiting"/>; the timeout on that
/// block only turns a hang into a failure.
/// </summary>
public class HostClockTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task A_protocol_timer_does_not_fire_until_the_fake_clock_passes_it()
    {
        var time = new FakeTimeProvider();
        await using Rig rig = await Rig.StartAsync(time);
        using var cts = new CancellationTokenSource(HangGuard);
        await rig.Client.BindAsync(5, new ServiceType(1), cts.Token);
        Task<SendResult> send = await rig.Client.StartSendAsync(new UnidataSend(SisAddress.FromParts(0, 0, 1, 2), 5, new byte[] { 1 }) { DeliveryMode = new ServiceType(1) }, cts.Token);
        await rig.WaitForOutputAsync(o => o is TimerStart { Name.Kind: TimerKind.CsmaLbtWait }, cts.Token);
        long? deadline = await rig.WaitIdleAsync(cts.Token);
        deadline.Should().NotBeNull();
        rig.Seen(o => o is Transmit).Should().BeFalse();
        int started = rig.Count(o => o is TimerStart);

        // Up to one millisecond short of the deadline: nothing happens.
        // The loop is not woken, so there is no notification to wait for: it stays parked.
        int parks = rig.ParkCount;
        rig.Advance(deadline!.Value - rig.Host.Now - 1);
        long? next = deadline;
        rig.Host.Idle.Should().BeTrue();
        rig.ParkCount.Should().Be(parks, "the loop has not woken");
        rig.Count(o => o is TimerStart).Should().Be(started, "the timer has not expired");
        rig.Seen(o => o is Transmit).Should().BeFalse();

        // Onto it: the expiry is handled, and the node goes on (more timers, then the transmission).
        int steps = 0;
        while (!rig.Seen(o => o is Transmit) && steps++ < 20)
        {
            rig.Advance(Math.Max(next!.Value - rig.Host.Now, 1));
            next = await rig.WaitIdleAsync(cts.Token);
        }

        rig.Seen(o => o is Transmit).Should().BeTrue();
        _ = send;
    }

    [Fact]
    public async Task Idle_is_false_between_a_post_and_the_loop_handling_it_and_true_once_parked()
    {
        var time = new FakeTimeProvider();
        await using Rig rig = await Rig.StartAsync(time);
        using var cts = new CancellationTokenSource(HangGuard);
        await rig.WaitIdleAsync(cts.Token);
        rig.Host.Idle.Should().BeTrue();

        // Hold the loop inside the first output of the next input, so the input is taken but the
        // loop is not parked; then post a second input behind it, which stays queued.
        var inHandler = new SemaphoreSlim(0);
        var release = new SemaphoreSlim(0);
        int gated = 0;
        rig.Host.OutputProduced += _ =>
        {
            if (Interlocked.Exchange(ref gated, 1) == 0)
            {
                inHandler.Release();
                release.Wait(HangGuard);
            }
        };

        rig.ExpectNewPark();
        Task<SisBindAccepted> bind = rig.Client.BindAsync(5, new ServiceType(1), cts.Token);
        await inHandler.WaitAsync(HangGuard, cts.Token);
        rig.Host.Idle.Should().BeFalse("the loop is handling an input");
        rig.Host.UpdateConfig(rig.Host.Config);   // posted, not taken: the loop is held
        rig.Host.Idle.Should().BeFalse("an input is posted and not taken");

        release.Release();
        await bind;
        await rig.WaitIdleAsync(cts.Token);
        rig.Host.Idle.Should().BeTrue();
    }

    [Fact]
    public async Task Idle_is_false_once_the_clock_passes_a_deadline_and_before_the_loop_takes_it()
    {
        var time = new FakeTimeProvider();
        await using Rig rig = await Rig.StartAsync(time);
        using var cts = new CancellationTokenSource(HangGuard);
        await rig.Client.BindAsync(5, new ServiceType(1), cts.Token);
        _ = await rig.Client.StartSendAsync(new UnidataSend(SisAddress.FromParts(0, 0, 1, 2), 5, new byte[] { 1 }) { DeliveryMode = new ServiceType(1) }, cts.Token);
        await rig.WaitForOutputAsync(o => o is TimerStart, cts.Token);
        long deadline = (await rig.WaitIdleAsync(cts.Token))!.Value;
        rig.Host.Idle.Should().BeTrue();

        // Hold the loop in the first output it produces after taking the expiry.
        var inHandler = new SemaphoreSlim(0);
        var release = new SemaphoreSlim(0);
        int gated = 0;
        rig.Host.OutputProduced += _ =>
        {
            if (Interlocked.Exchange(ref gated, 1) == 0)
            {
                inHandler.Release();
                release.Wait(HangGuard);
            }
        };

        rig.Advance(deadline - rig.Host.Now);

        // The timer is due, so Idle is false from the instant the clock moves: while the loop has yet
        // to take it, and (the loop being held) while it handles it.
        rig.Host.Idle.Should().BeFalse();
        await inHandler.WaitAsync(HangGuard, cts.Token);
        rig.Host.Idle.Should().BeFalse();

        release.Release();
        await rig.WaitIdleAsync(cts.Token);
        rig.Host.Idle.Should().BeTrue();
    }

    [Fact]
    public async Task Waiting_carries_the_next_deadline_and_null_when_no_timer_runs()
    {
        var time = new FakeTimeProvider();
        await using Rig rig = await Rig.StartAsync(time);
        using var cts = new CancellationTokenSource(HangGuard);
        (await rig.WaitIdleAsync(cts.Token)).Should().BeNull("a fresh node has no timer");

        await rig.Client.BindAsync(5, new ServiceType(1), cts.Token);
        _ = await rig.Client.StartSendAsync(new UnidataSend(SisAddress.FromParts(0, 0, 1, 2), 5, new byte[] { 1 }) { DeliveryMode = new ServiceType(1) }, cts.Token);
        TimerStart lbt = (TimerStart)await rig.WaitForOutputAsync(o => o is TimerStart { Name.Kind: TimerKind.CsmaLbtWait }, cts.Token);
        long? deadline = await rig.WaitIdleAsync(cts.Token);

        deadline.Should().Be(rig.Host.Now + lbt.Ms, "the fake clock has not moved since the timer started");
    }

    [Fact]
    public async Task The_epoch_and_now_come_from_the_given_clock()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2030, 5, 6, 7, 8, 9, 250, TimeSpan.Zero));
        await using Rig rig = await Rig.StartAsync(time);

        rig.Host.Epoch.Should().Be(new DateTimeOffset(2030, 5, 6, 7, 8, 9, TimeSpan.Zero));
        rig.Host.Now.Should().Be(250);
        time.Advance(TimeSpan.FromMilliseconds(1750));
        rig.Host.Now.Should().Be(2000);
    }

    [Fact]
    public async Task A_host_given_no_clock_uses_the_system_clock()
    {
        HostConfig c = TestNodes.Loopback("0.0.1.1");
        await using var host = new NodeHost(c.Node, c.PrngSeed, new LoopbackMedium().CreateModem(c.Node.Modem),
            new NodeHostOptions { SisEndpoint = null });

        host.Epoch.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5));
        host.Now.Should().BeGreaterThanOrEqualTo(0);
    }

    /// <summary>A host on a fake clock with a modem that transmits nothing, and a client for its SIS server.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        private readonly SemaphoreSlim _parked = new(0);
        private readonly Queue<Park> _parks = new();
        private readonly List<CoreOutput> _outputs = [];
        private int _parkCount;
        private int _minPark;
        private int _minOutputs;
        private TaskCompletionSource _output = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // One loop notification: its deadline, whether the host read Idle there (on the loop, so the
        // pair is exact), its place in order and how many outputs the loop had produced by then.
        private readonly record struct Park(long? Deadline, bool Idle, int Seq, int Outputs);

        private Rig(NodeHost host) => Host = host;

        public NodeHost Host { get; private set; }

        public int ParkCount
        {
            get
            {
                lock (_parks)
                {
                    return _parkCount;
                }
            }
        }

        public SisClient Client { get; private set; } = null!;

        public FakeTimeProvider Time { get; private set; } = null!;

        public static async Task<Rig> StartAsync(FakeTimeProvider time)
        {
            HostConfig c = TestNodes.Loopback("0.0.1.1");
            var rig = new Rig(null!) { Time = time };
            rig.Host = new NodeHost(c.Node, c.PrngSeed, new SilentModem(c.Node.Modem),
                new NodeHostOptions { SisEndpoint = c.SisEndpoint, Time = time });
            rig.Host.Waiting += d =>
            {
                lock (rig._parks)
                {
                    int outputs;
                    lock (rig._outputs)
                    {
                        outputs = rig._outputs.Count;
                    }

                    rig._parks.Enqueue(new Park(d, rig.Host.Idle, ++rig._parkCount, outputs));
                }

                rig._parked.Release();
            };
            rig.Host.OutputProduced += o =>
            {
                lock (rig._outputs)
                {
                    rig._outputs.Add(o);
                }

                rig._output.TrySetResult();
            };
            rig.Host.Start();
            rig.Client = await SisClient.ConnectAsync(TestNodes.Endpoint(rig.Host));
            return rig;
        }

        /// <summary>From now on, only a park that happens after this call counts for <see cref="WaitIdleAsync"/>.</summary>
        public void ExpectNewPark()
        {
            lock (_parks)
            {
                _minPark = _parkCount + 1;
            }
        }

        /// <summary>Moves the fake clock; only a park after it counts for <see cref="WaitIdleAsync"/>.</summary>
        public void Advance(long ms)
        {
            ExpectNewPark();
            Time.Advance(TimeSpan.FromMilliseconds(ms));
        }

        /// <summary>
        /// Blocks on <see cref="NodeHost.Waiting"/> (never a sleep) until the loop parked with nothing
        /// due, after the last <see cref="Advance"/> or <see cref="ExpectNewPark"/> and after the last
        /// output waited for, and returns the deadline it reported.
        /// </summary>
        public async Task<long?> WaitIdleAsync(CancellationToken ct)
        {
            while (true)
            {
                await _parked.WaitAsync(HangGuard, ct);
                Park p;
                lock (_parks)
                {
                    p = _parks.Dequeue();
                    if (!p.Idle || p.Seq < _minPark || p.Outputs < _minOutputs)
                    {
                        continue;
                    }
                }

                return p.Deadline;
            }
        }

        public async Task<CoreOutput> WaitForOutputAsync(Func<CoreOutput, bool> match, CancellationToken ct)
        {
            while (true)
            {
                Task signal;
                lock (_outputs)
                {
                    int at = _outputs.FindIndex(o => match(o));
                    if (at >= 0)
                    {
                        lock (_parks)
                        {
                            _minOutputs = Math.Max(_minOutputs, at + 1);
                        }

                        return _outputs[at];
                    }

                    _output = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    signal = _output.Task;
                }

                await signal.WaitAsync(HangGuard, ct);
            }
        }

        public bool Seen(Func<CoreOutput, bool> match)
        {
            lock (_outputs)
            {
                return _outputs.Any(o => match(o));
            }
        }

        public int Count(Func<CoreOutput, bool> match)
        {
            lock (_outputs)
            {
                return _outputs.Count(o => match(o));
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Client is not null)
            {
                await Client.DisposeAsync();
            }

            await Host.DisposeAsync();
        }
    }

    /// <summary>A modem that plans bursts from the fixture and never completes a transmission.</summary>
    private sealed class SilentModem(ModemFixture fixture) : IHostModem
    {
        public BurstPlan PlanBurst(int wn, Interleaver interleaver, int byteCount) => FixturePlanner.Plan(fixture, wn, interleaver, byteCount);

        public void Start(IModemEvents events)
        {
        }

        public void Transmit(ReadOnlyMemory<byte> bytes, int wn, Interleaver interleaver, int k, bool eom)
        {
        }

        public void TerminateReceive()
        {
        }

        public void SetMaxInputBlocks(int n)
        {
        }
    }
}
