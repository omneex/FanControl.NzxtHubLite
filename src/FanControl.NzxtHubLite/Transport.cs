using System;
using System.IO;
using HidSharp;

namespace FanControl.NzxtHubLite;

internal interface IHubTransport : IDisposable
{
    int InputReportLength { get; }
    int Read(byte[] buffer);
    void Write(byte[] report);
}

internal sealed class HidTransport : IHubTransport
{
    private readonly HidStream stream;
    public int InputReportLength { get; }

    internal HidTransport(HidDevice device)
    {
        InputReportLength = device.GetMaxInputReportLength();
        var configuration = new OpenConfiguration();
        // Leave HidSharp's cooperative device lock free for lighting software.
        // Another process can still deny shared access at the Windows level.
        configuration.SetOption(OpenOption.Exclusive, false);
        if (!device.TryOpen(configuration, out stream))
            throw new IOException("Cannot open the NZXT Control Hub Lite for shared access. Exit CAM. Test with SignalRGB closed to check for a USB conflict.");
        stream.ReadTimeout = 150;
        stream.WriteTimeout = 500;
    }

    public int Read(byte[] buffer)
    {
        try { return stream.Read(buffer, 0, buffer.Length); }
        catch (TimeoutException) { return 0; }
    }

    public void Write(byte[] report) => stream.Write(report);
    public void Dispose() => stream.Dispose();
}
