using System.Collections.Concurrent;
using FanControl.Plugins;
using HidSharp;

namespace FanControl.NzxtHubLite.Tests;

public sealed class LiteTests
{
    [Fact]
    public void OnlyTheH6LiteUsbIdIsEligibleForOpen()
    {
        Assert.Equal(0x1e71, HubModel.VendorId);
        Assert.NotNull(HubModel.Find(0x2029));
        Assert.Null(HubModel.Find(0x2022));
    }

    [Fact]
    public void LiteControlsCannotInheritARegularHubProfile()
    {
        var id = NzxtHubLitePlugin.DeviceId("serial", "port");
        Assert.StartsWith("nzxt/2029/", id);
        Assert.DoesNotContain("serial", id);
        var worker = new HubWorker(id, ProtocolTests.Model, () => throw new InvalidOperationException(), () => TimeSpan.Zero, _ => { });
        try
        {
            var rpm = new RpmSensor(worker, 0, () => TimeSpan.Zero);
            var control = new DutySensor(worker, 0, rpm.Id, () => TimeSpan.Zero, _ => { });
            Assert.Contains("Lite", rpm.Name);
            Assert.Contains("Lite", control.Name);
            Assert.Equal("FanControl.NzxtHubLite", typeof(NzxtHubLitePlugin).Assembly.GetName().Name);
        }
        finally { worker.Join(); }
    }

    // Stop at the managed HidSharp boundary, before it tries to access Windows.
    private sealed class ProbeDevice : HidDevice
    {
        public OpenConfiguration? Request { get; private set; }
        public int Pid { get; init; } = 0x2029;
        public HidStream? Stream { get; set; }
        public override int ProductID => Pid;
        public override int VendorID => 0x1e71;
        public override int ReleaseNumberBcd => 0;
        public override string DevicePath => "test";
        public override string GetFileSystemName() => DevicePath;
        public override int GetMaxInputReportLength() => 512;
        public override int GetMaxOutputReportLength() => 512;
        public override int GetMaxFeatureReportLength() => 0;

        protected override DeviceStream OpenDeviceAndRestrictAccess(OpenConfiguration options)
        {
            Request = options;
            return Stream ?? throw new IOException("Test open denied");
        }

        protected override DeviceStream OpenDeviceDirectly(OpenConfiguration options)
            => throw new InvalidOperationException();
    }

    [Fact]
    public void NeverRequestsExclusiveAccessEvenWhenTheDeviceIsBusy()
    {
        var device = new ProbeDevice();
        Assert.Throws<IOException>(() => new HidTransport(device));
        Assert.NotNull(device.Request);
        Assert.False((bool)device.Request.GetOption(OpenOption.Exclusive));
    }

    private sealed class TestHost : IPluginSensorsContainer, IPluginLogger
    {
        public List<IPluginControlSensor> ControlSensors { get; } = new();
        public List<IPluginSensor> FanSensors { get; } = new();
        public List<IPluginSensor> TempSensors { get; } = new();
        public ConcurrentQueue<string> Messages { get; } = new();
        public void Log(string text) => Messages.Enqueue(text);
    }

    // The real HidTransport runs against this synthetic Windows HID stream.
    private sealed class TestStream(HidDevice device) : HidStream(device)
    {
        internal readonly ConcurrentQueue<byte[]> Writes = new();
        internal readonly BlockingCollection<byte[]> Replies = new();
        private int readCalls;
        internal int ReadCalls => Volatile.Read(ref readCalls);
        public override int ReadTimeout { get; set; }
        public override int WriteTimeout { get; set; }
        public override void GetFeature(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void SetFeature(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count)
        {
            Interlocked.Increment(ref readCalls);
            if (!Replies.TryTake(out var reply, 20)) throw new TimeoutException();
            Array.Copy(reply, 0, buffer, offset, reply.Length);
            return reply.Length;
        }
        public override void Write(byte[] buffer, int offset, int count) =>
            Writes.Enqueue(buffer[offset..(offset + count)]);
    }

    [Fact]
    public void HostReceivesOnlyConnectedPairsWithOriginalSlotNumbersAndMasks()
    {
        var host = new TestHost();
        var plugin = new NzxtHubLitePlugin(host);
        var other = new ProbeDevice { Pid = 0x2022 };
        var device = new ProbeDevice();
        using var stream = new TestStream(device);
        device.Stream = stream;
        var status = ProtocolTests.Status();
        status[17] = status[19] = 0;
        stream.Replies.Add(status);
        plugin.Discover(new[] { other, device, device });
        try
        {
            plugin.Load(host);
            plugin.Load(host);
            plugin.Update();
            Assert.Equal(3, host.ControlSensors.Count);
            Assert.Equal(new float?[] { 1200, 900, 1500 }, host.FanSensors.Select(s => s.Value));
            Assert.Empty(host.TempSensors);
            Assert.False((bool)device.Request!.GetOption(OpenOption.Exclusive));
            Assert.Null(other.Request);
            for (int i = 0; i < 3; i++)
            {
                var control = Assert.IsAssignableFrom<IPluginControlSensor2>(host.ControlSensors[i]);
                Assert.Equal(host.FanSensors[i].Id, control.PairedFanSensorId);
            }
            Assert.EndsWith("/fan5/RPM", host.FanSensors[2].Id);
            Assert.Empty(stream.Writes);
            host.ControlSensors[2].Set(80);
            Assert.True(SpinWait.SpinUntil(() => !stream.Writes.IsEmpty, 1000));
            Assert.Equal(90f, host.ControlSensors[2].Value);
            status[44] = 80;
            stream.Replies.Add(status);
            Assert.True(SpinWait.SpinUntil(() => host.ControlSensors[2].Value == 80, 1000));
        }
        finally { plugin.Close(); }
        Assert.Equal(new[] { "6201100000000050", "6201100000000064" },
            stream.Writes.Select(r => Convert.ToHexString(r[..8])));
    }

    [Fact]
    public void HostCanRecoverFromAnInitiallySilentHubWithoutGuessingSlotNumbers()
    {
        var host = new TestHost();
        var plugin = new NzxtHubLitePlugin(host);
        var device = new ProbeDevice();
        using var stream = new TestStream(device);
        device.Stream = stream;
        plugin.Discover(new[] { device });
        try
        {
            plugin.Load(host);
            Assert.Equal(5, host.FanSensors.Count);
            Assert.All(host.FanSensors, fan => Assert.Null(fan.Value));
            Assert.Equal(new byte[] { 0x60, 0x66 }, stream.Writes.Select(r => r[0]));
            stream.Replies.Add(ProtocolTests.Status());
            Assert.True(SpinWait.SpinUntil(() => host.FanSensors[4].Value == 1500, 1000));
        }
        finally { plugin.Close(); }
        Assert.DoesNotContain(stream.Writes, r => r[0] == 0x62);
    }

    [Fact]
    public async Task HostWaitsForLateFanGroupsWithinDiscoveryBudget()
    {
        var host = new TestHost();
        var plugin = new NzxtHubLitePlugin(host);
        var device = new ProbeDevice();
        using var stream = new TestStream(device);
        device.Stream = stream;
        var partial = ProtocolTests.Status();
        Array.Clear(partial, 17, 4);
        stream.Replies.Add(partial);
        plugin.Discover(new[] { device });
        var load = Task.Run(() => plugin.Load(host));
        try
        {
            Assert.True(SpinWait.SpinUntil(() => stream.ReadCalls >= 2, 1000));
            Assert.NotSame(load, await Task.WhenAny(load, Task.Delay(100)));
            var full = ProtocolTests.Status();
            full[17] = full[19] = 0;
            stream.Replies.Add(full);
            await load.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(new float?[] { 1200, 900, 1500 }, host.FanSensors.Select(s => s.Value));
            Assert.Equal(3, host.ControlSensors.Count);
            Assert.EndsWith("/fan5/RPM", host.FanSensors[2].Id);
            Assert.Empty(stream.Writes);
        }
        finally
        {
            await load;
            plugin.Close();
        }
    }

    [Fact]
    public void HostKeepsPartialSparseMaskAtDiscoveryDeadline()
    {
        var host = new TestHost();
        var plugin = new NzxtHubLitePlugin(host);
        var device = new ProbeDevice();
        using var stream = new TestStream(device);
        device.Stream = stream;
        var partial = ProtocolTests.Status();
        Array.Clear(partial, 17, 3);
        stream.Replies.Add(partial);
        plugin.Discover(new[] { device });
        try
        {
            plugin.Load(host);
            Assert.Equal(2, host.ControlSensors.Count);
            Assert.Equal(new float?[] { 1200, 1500 }, host.FanSensors.Select(s => s.Value));
            Assert.EndsWith("/fan1/RPM", host.FanSensors[0].Id);
            Assert.EndsWith("/fan5/RPM", host.FanSensors[1].Id);
            Assert.Empty(stream.Writes);
        }
        finally { plugin.Close(); }
    }
}
