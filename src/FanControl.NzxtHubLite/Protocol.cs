using System;

namespace FanControl.NzxtHubLite;

internal sealed class HubModel
{
    internal const int VendorId = 0x1e71;
    internal const int LiteProductId = 0x2029;
    internal const string Name = "NZXT Control Hub Lite";
    internal int PortCount { get; }

    private HubModel()
    {
        // The Lite has three physical ports. The tested liquidctl patch
        // uses five wire slots. Do not renumber sparse slots or their masks.
        PortCount = 5;
    }

    internal static HubModel? Find(int productId) =>
        productId == LiteProductId ? new HubModel() : null;
}

internal sealed class FanReading
{
    internal byte Mode { get; }
    internal int Rpm { get; }
    internal byte Duty { get; }
    internal bool Connected => Mode == 1 || Mode == 2;

    internal FanReading(byte mode, int rpm, byte duty)
    {
        Mode = mode;
        Rpm = rpm;
        Duty = duty;
    }
}

internal static class Protocol
{
    internal const int ReportLength = 64;

    // These are maximum HID report capacities, not the fan payload's length.
    // Windows reports 512-byte input and output capacities on the regular Control Hub.
    // Validate the actual fan payload separately in ParseStatus.
    internal static bool CanUseReports(int inputLength, int outputLength) =>
        inputLength >= ReportLength && outputLength >= ReportLength;

    // These buffers begin with the report ID. Do not prepend another zero when
    // passing them to HidSharp; the NZXT reports use numbered report IDs.
    internal static byte[][] Initialize() => new[]
    {
        Report(0x60, 0x02, 0x01, 0xe8, 0x01, 0x01, 0xe8, 0x01),
        Report(0x66, 0x01)
    };

    internal static byte[] SetDuty(HubModel model, int port, float percent)
    {
        var duty = NormalizeDuty(model, port, percent);
        var report = Report(0x62, 0x01, (byte)(1 << port));
        report[3 + port] = duty;
        return report;
    }

    internal static byte NormalizeDuty(HubModel model, int port, float percent)
    {
        if (port < 0 || port >= model.PortCount)
            throw new ArgumentOutOfRangeException(nameof(port));
        if (float.IsNaN(percent) || float.IsInfinity(percent) || percent < 0 || percent > 100)
            throw new ArgumentOutOfRangeException(nameof(percent));
        return (byte)Math.Round(percent, MidpointRounding.AwayFromZero);
    }

    internal static FanReading[]? ParseStatus(HubModel model, byte[] report, int length)
    {
        if (length < ReportLength || length > report.Length || report[0] != 0x67 || report[1] != 0x02)
            return null;
        var fans = new FanReading[model.PortCount];
        for (var port = 0; port < fans.Length; port++)
        {
            var mode = report[16 + port];
            var duty = report[40 + port];
            if (mode > 2 || duty > 100) return null;
            fans[port] = new FanReading(mode, report[24 + 2 * port] | (report[25 + 2 * port] << 8), duty);
        }
        return fans;
    }

    private static byte[] Report(params byte[] prefix)
    {
        var result = new byte[ReportLength];
        Array.Copy(prefix, result, prefix.Length);
        return result;
    }
}
