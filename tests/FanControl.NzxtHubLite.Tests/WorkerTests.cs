using System.Collections.Concurrent;
using FanControl.Plugins;

namespace FanControl.NzxtHubLite.Tests;

public sealed class WorkerTests
{
    private sealed class FakeTransport : IHubTransport
    {
        internal readonly ConcurrentQueue<byte[]> Writes = new();
        internal readonly BlockingCollection<byte[]> Reads = new();
        internal volatile bool Disposed;
        internal volatile bool FailReads;
        internal int ReadCalls;
        private Action? beforeNextReport;
        public int InputReportLength { get; init; } = 64;

        public int Read(byte[] buffer)
        {
            Interlocked.Increment(ref ReadCalls);
            if (FailReads) throw new IOException("Disconnected test hub");
            if (buffer.Length != InputReportLength)
                throw new IOException($"Read buffer is {buffer.Length} bytes; HID descriptor requires {InputReportLength}.");
            if (!Reads.TryTake(out var bytes, 20)) return 0;
            Interlocked.Exchange(ref beforeNextReport, null)?.Invoke();
            bytes.CopyTo(buffer, 0);
            return bytes.Length;
        }

        public void Write(byte[] report)
        {
            if (Disposed || FailReads) throw new IOException("Disconnected test hub");
            Writes.Enqueue((byte[])report.Clone());
        }

        public void Dispose() => Disposed = true;

        internal void Feed(byte[] report, Action? beforeRead = null)
        {
            Interlocked.Exchange(ref beforeNextReport, beforeRead);
            Reads.Add(report);
        }

        internal void FeedAndWait(byte[] report, Action? beforeRead = null)
        {
            var calls = Volatile.Read(ref ReadCalls);
            Feed(report, beforeRead);
            Assert.True(SpinWait.SpinUntil(() => Reads.Count == 0 && Volatile.Read(ref ReadCalls) >= calls + 2, 1000));
        }
    }

    [Theory]
    [InlineData(64, 64)]
    [InlineData(512, 64)]
    [InlineData(512, 512)]
    public void WorkerReadsDescriptorSizedReportsBeforeControllingTheFan(int descriptorLength, int receivedLength)
    {
        var transport = new FakeTransport { InputReportLength = descriptorLength };
        var report = new byte[receivedLength];
        ProtocolTests.Status().CopyTo(report, 0);
        transport.Reads.Add(report);
        var logs = new ConcurrentQueue<string>();
        var worker = new HubWorker("test", ProtocolTests.Model, () => transport, () => TimeSpan.Zero, logs.Enqueue);
        worker.State.Set(4, 70);
        worker.Start();
        try
        {
            Assert.True(SpinWait.SpinUntil(() => transport.Writes.Any(r => r[0] == 0x62 && r[7] == 70), 2000),
                string.Join(Environment.NewLine, logs));
            Assert.Equal(1500, worker.State.Read(4, TimeSpan.Zero)!.Rpm);
            // Streaming telemetry needs no initialization traffic.
            Assert.Equal(0x62, transport.Writes.First()[0]);
            Assert.All(transport.Writes, report => Assert.Equal(64, report.Length));
        }
        finally { worker.RequestStop(); worker.Join(); }
    }

    [Fact]
    public void WorkerPairsSensorsWritesDutyAndLeavesManagedFanAtFullSpeedOnClose()
    {
        var transport = new FakeTransport();
        transport.Reads.Add(ProtocolTests.Status());
        var worker = new HubWorker("test", ProtocolTests.Model, () => transport, () => TimeSpan.Zero, _ => { });
        var rpm = new RpmSensor(worker, 2, () => TimeSpan.Zero);
        var control = new DutySensor(worker, 2, rpm.Id, () => TimeSpan.Zero, _ => { });
        Assert.IsAssignableFrom<IPluginControlSensor2>(control);
        Assert.Equal(rpm.Id, control.PairedFanSensorId);
        worker.Start();
        worker.Start(); // A repeated host Load must not start another USB thread.
        try
        {
            control.Set(45);
            Assert.True(SpinWait.SpinUntil(() => transport.Writes.Any(r => r[0] == 0x62 && r[5] == 45), 2000));
            Assert.Equal(900f, rpm.Value);
            Assert.Equal(50f, control.Value); // Observed duty, not the requested value.
        }
        finally { worker.RequestStop(); worker.Join(); }
        worker.RequestStop();
        worker.Join();
        Assert.True(transport.Disposed);
        var duties = transport.Writes.Where(r => r[0] == 0x62).ToArray();
        Assert.All(duties, r => Assert.Equal(4, r[2]));
        Assert.Equal(100, duties[^1][5]);
    }

    [Fact]
    public void CloseBeforeLoadIsSafeAndIdempotent()
    {
        var worker = new HubWorker("test", ProtocolTests.Model,
            () => throw new InvalidOperationException("Must not open"), () => TimeSpan.Zero, _ => { });
        worker.RequestStop();
        worker.Join();
        worker.RequestStop();
        worker.Join();
        worker.Start();
    }

    [Fact]
    public void ReconnectRechecksTelemetryAndReplaysOnlyTheManagedChannel()
    {
        var first = new FakeTransport();
        var second = new FakeTransport();
        first.Reads.Add(ProtocolTests.Status());
        second.Reads.Add(ProtocolTests.Status());
        var opens = 0;
        var worker = new HubWorker("test", ProtocolTests.Model,
            () => Interlocked.Increment(ref opens) == 1 ? first : second, () => TimeSpan.Zero, _ => { });
        worker.State.Set(4, 65);
        worker.Start();
        try
        {
            Assert.True(SpinWait.SpinUntil(() => first.Writes.Any(r => r[0] == 0x62), 2000));
            first.FailReads = true;
            Assert.True(SpinWait.SpinUntil(() => first.Disposed, 2000));
            Assert.Null(worker.State.Read(4, TimeSpan.Zero));
            Assert.True(SpinWait.SpinUntil(() => second.Writes.Any(r => r[0] == 0x62 && r[7] == 65), 7000));
            Assert.Equal(0x62, second.Writes.First()[0]);
            Assert.All(second.Writes.Where(r => r[0] == 0x62), r => Assert.Equal(16, r[2]));
        }
        finally { worker.RequestStop(); worker.Join(); }
    }

    [Fact]
    public void StableIdsDoNotDependOnEnumerationOrderOrSerialCase()
    {
        Assert.Equal(NzxtHubLitePlugin.DeviceId("ABC", "path1"), NzxtHubLitePlugin.DeviceId("abc", "path2"));
        Assert.NotEqual(NzxtHubLitePlugin.DeviceId("ABC", "path1"), NzxtHubLitePlugin.DeviceId("DEF", "path1"));
        Assert.NotEqual(NzxtHubLitePlugin.DeviceId(null, "path1"), NzxtHubLitePlugin.DeviceId(null, "path2"));
    }

    [Fact]
    public void PublicAssemblySurfaceIsOnlyThePluginEntryPoint()
    {
        Assert.Equal(typeof(NzxtHubLitePlugin), Assert.Single(typeof(NzxtHubLitePlugin).Assembly.GetExportedTypes()));
        Assert.True(typeof(IPlugin2).IsAssignableFrom(typeof(NzxtHubLitePlugin)));
    }

    [Fact]
    public void AlreadyStreamingHubStaysWriteFreeUntilClaimedEvenWithInterleavedRgbTraffic()
    {
        var transport = new FakeTransport();
        var unrelated = ProtocolTests.Status();
        unrelated[0] = 0x21;
        unrelated[1] = 0x03;
        var status = ProtocolTests.Status();
        status[17] = status[19] = 0;
        transport.Reads.Add(unrelated);
        transport.Reads.Add(status);
        transport.Reads.Add(unrelated);
        var worker = new HubWorker("test", ProtocolTests.Model, () => transport, () => TimeSpan.Zero, _ => { });
        worker.Start();
        try
        {
            Assert.True(SpinWait.SpinUntil(() => transport.Reads.Count == 0, 2000));
            Assert.Empty(transport.Writes);
            Assert.Null(worker.State.Read(1, TimeSpan.Zero));
            Assert.Equal(1500, worker.State.Read(4, TimeSpan.Zero)!.Rpm);
            worker.State.Set(1, 60); // Absent
            worker.State.Set(4, 70);
            Assert.True(SpinWait.SpinUntil(() => !transport.Writes.IsEmpty, 2000));
        }
        finally { worker.RequestStop(); worker.Join(); }

        Assert.Equal(new[] { "6201100000000046", "6201100000000064" },
            transport.Writes.Select(r => Convert.ToHexString(r[..8])));
    }

    [Fact]
    public void ColdStartIgnoresUnrelatedRepliesAndEnablesOnlyFanReportsBeforeAnyDutyWrite()
    {
        var transport = new FakeTransport();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var worker = new HubWorker("cold", ProtocolTests.Model, () => transport, () => clock.Elapsed, _ => { });
        var unrelated = ProtocolTests.Status();
        unrelated[1] = 1;
        transport.Reads.Add(unrelated);
        worker.State.Set(1, 75);
        worker.Start();
        try
        {
            Assert.True(SpinWait.SpinUntil(() => transport.Writes.Count >= 2, 2500));
            Assert.Equal(new[] { "600201E80101E801", "6601000000000000" },
                transport.Writes.Select(r => Convert.ToHexString(r[..8])));
            Assert.Null(worker.State.Read(1, clock.Elapsed));
            transport.Reads.Add(ProtocolTests.Status());
            Assert.True(SpinWait.SpinUntil(() => transport.Writes.Count >= 3, 2000));
            Assert.Equal("620102004B000000", Convert.ToHexString(transport.Writes.ElementAt(2)[..8]));
        }
        finally { worker.RequestStop(); worker.Join(); }
    }

    [Fact]
    public void EmptyPeriodicStatusDoesNotPreventFanDetection()
    {
        var transport = new FakeTransport();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var worker = new HubWorker("empty", ProtocolTests.Model, () => transport, () => clock.Elapsed, _ => { });
        var empty = ProtocolTests.Status();
        Array.Clear(empty, 16, 5);
        transport.Reads.Add(empty);
        worker.State.Set(0, 70);
        worker.Start();
        try
        {
            Assert.True(SpinWait.SpinUntil(() => transport.Writes.Count >= 2, 2300));
            Assert.Equal(new byte[] { 0x60, 0x66 }, transport.Writes.Select(r => r[0]));
        }
        finally { worker.RequestStop(); worker.Join(); }
        Assert.DoesNotContain(transport.Writes, r => r[0] == 0x62);
    }

    [Fact]
    public void SustainedEmptyReportsReconnectButTransientEmptyReportsDoNot()
    {
        var first = new FakeTransport();
        var second = new FakeTransport();
        var active = ProtocolTests.Status();
        var empty = ProtocolTests.Status();
        Array.Clear(empty, 16, 5);
        long ticks = 0;
        var opens = 0;
        var logs = new ConcurrentQueue<string>();
        var worker = new HubWorker("empty recovery", ProtocolTests.Model,
            () => Interlocked.Increment(ref opens) == 1 ? first : second,
            () => TimeSpan.FromTicks(Interlocked.Read(ref ticks)), logs.Enqueue);
        first.Reads.Add(active);
        second.Reads.Add(empty);
        worker.State.Set(0, 25);
        worker.Start();
        try
        {
            Assert.True(SpinWait.SpinUntil(() => first.Writes.Any(r => r[0] == 0x62 && r[3] == 25), 1000));
            void Feed(int seconds, byte[] report)
            {
                var now = TimeSpan.FromSeconds(seconds);
                worker.State.Heartbeat(now);
                first.FeedAndWait(report, () => Interlocked.Exchange(ref ticks, now.Ticks));
            }

            Feed(1, empty);
            Feed(2, empty);
            Feed(3, active);
            Assert.False(first.Disposed);
            Assert.Equal(1, Volatile.Read(ref opens));
            Feed(4, empty);
            Feed(5, empty);
            Feed(6, empty);
            Assert.False(first.Disposed);
            var writesBeforeReconnect = first.Writes.Count;
            worker.State.Heartbeat(TimeSpan.FromSeconds(7));
            first.Feed(empty, () => Interlocked.Exchange(ref ticks, TimeSpan.FromSeconds(7).Ticks));
            Assert.True(SpinWait.SpinUntil(() => first.Disposed, 1000));
            Assert.Equal(writesBeforeReconnect, first.Writes.Count);
            Assert.Contains(logs, line => line.Contains("all slots empty for 3 seconds"));
            Assert.Equal(1, Volatile.Read(ref opens));
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref second.ReadCalls) >= 2, 7000));
            Assert.DoesNotContain(logs, line => line.Contains("connection recovered"));
            Assert.Empty(second.Writes);
            second.Reads.Add(active);
            Assert.True(SpinWait.SpinUntil(() => second.Writes.Any(r => r[0] == 0x62 && r[3] == 25), 7000));
            Assert.Equal(2, Volatile.Read(ref opens));
            Assert.Equal(0x62, second.Writes.First()[0]);
            Assert.Single(logs, line => line.Contains("connection recovered"));
        }
        finally { worker.RequestStop(); worker.Join(); }
        Assert.All(first.Writes, r => Assert.Equal(0x62, r[0]));
    }

    [Fact]
    public void StaleTelemetrySendsOneFallbackWriteBeforeClosingTransport()
    {
        var transport = new FakeTransport();
        transport.Reads.Add(ProtocolTests.Status());
        long ticks = 0;
        var worker = new HubWorker("stale", ProtocolTests.Model, () => transport,
            () => TimeSpan.FromTicks(Interlocked.Read(ref ticks)), _ => { });
        worker.State.Set(0, 25);
        worker.Start();
        try
        {
            Assert.True(SpinWait.SpinUntil(() => transport.Writes.Any(r => r[0] == 0x62 && r[3] == 25), 1000));
            Interlocked.Exchange(ref ticks, HubState.StaleAfter.Ticks);
            Assert.True(SpinWait.SpinUntil(() => transport.Disposed, 1000));
        }
        finally { worker.RequestStop(); worker.Join(); }
        Assert.Equal(new byte[] { 25, 100 }, transport.Writes.Select(r => r[3]));
    }

    [Fact]
    public void UnconfirmedResetRetriesThenWarnsAndAttemptsFallbackOnShutdown()
    {
        var transport = new FakeTransport();
        var report = ProtocolTests.Status();
        transport.Reads.Add(report);
        long ticks = 0;
        var logs = new ConcurrentQueue<string>();
        var worker = new HubWorker("reset", ProtocolTests.Model, () => transport,
            () => TimeSpan.FromTicks(Interlocked.Read(ref ticks)), logs.Enqueue);
        worker.State.Set(0, 25);
        worker.Start();
        try
        {
            Assert.True(SpinWait.SpinUntil(() => transport.Writes.Any(r => r[3] == 25), 1000));
            worker.State.Reset(0);
            Assert.True(SpinWait.SpinUntil(() => transport.Writes.Any(r => r[3] == 100), 1000));
            for (var seconds = 1; seconds <= 5; seconds++)
            {
                var now = TimeSpan.FromSeconds(seconds);
                worker.State.Heartbeat(now);
                transport.FeedAndWait(report, () => Interlocked.Exchange(ref ticks, now.Ticks));
            }
            Assert.Equal(new byte[] { 25, 100, 100, 100 }, transport.Writes.Select(r => r[3]));
            Assert.Single(logs, line => line.Contains("100%") && line.Contains("confirm"));
        }
        finally { worker.RequestStop(); worker.Join(); }
        Assert.Equal(new byte[] { 25, 100, 100, 100, 100 }, transport.Writes.Select(r => r[3]));
    }

    [Fact]
    public void HeartbeatRecoveryRequiresAFreshTargetAfterTimeout()
    {
        var transport = new FakeTransport();
        transport.Reads.Add(ProtocolTests.Status());
        long ticks = 0;
        var worker = new HubWorker("heartbeat", ProtocolTests.Model, () => transport,
            () => TimeSpan.FromTicks(Interlocked.Read(ref ticks)), _ => { });
        worker.State.Set(0, 25);
        worker.Start();
        try
        {
            Assert.True(SpinWait.SpinUntil(() => transport.Writes.Any(r => r[3] == 25), 1000));
            var report = ProtocolTests.Status();
            report[40] = 25;
            for (var seconds = 1; seconds <= 5; seconds++)
            {
                transport.FeedAndWait(report, () => Interlocked.Exchange(ref ticks, TimeSpan.FromSeconds(seconds).Ticks));
            }
            Assert.Equal(new byte[] { 25, 100 }, transport.Writes.Select(r => r[3]));
            var full = ProtocolTests.Status();
            full[40] = 100;
            worker.State.Heartbeat(TimeSpan.FromSeconds(5));
            transport.FeedAndWait(full);
            transport.FeedAndWait(full, () => Interlocked.Exchange(ref ticks, TimeSpan.FromSeconds(6).Ticks));
            Assert.Equal(new byte[] { 25, 100 }, transport.Writes.Select(r => r[3]));
            worker.State.Set(0, 25, TimeSpan.FromSeconds(6));
            Assert.True(SpinWait.SpinUntil(() => transport.Writes.Count == 3, 1000));
            Assert.Equal(25, transport.Writes.Last()[3]);
        }
        finally { worker.RequestStop(); worker.Join(); }
    }

    [Theory]
    [InlineData(1, 64, "67 01")]
    [InlineData(2, 50, "67 02")]
    public void UnknownFanReportsProduceOneDiagnosticAndNeverEnableControl(byte subtype, int length, string prefix)
    {
        var transport = new FakeTransport();
        var invalid = ProtocolTests.Status()[..length];
        invalid[1] = subtype;
        transport.Reads.Add(invalid);
        transport.Reads.Add(invalid);
        var logs = new ConcurrentQueue<string>();
        var worker = new HubWorker("invalid", ProtocolTests.Model, () => transport, () => TimeSpan.Zero, logs.Enqueue);
        worker.State.Set(0, 75);
        worker.Start();
        try
        {
            Assert.True(SpinWait.SpinUntil(() => transport.Reads.Count == 0, 1500));
        }
        finally { worker.RequestStop(); worker.Join(); }
        Assert.Empty(transport.Writes);
        Assert.Single(logs, line => line.Contains(prefix) && line.Contains(length + " bytes"));
    }
}
