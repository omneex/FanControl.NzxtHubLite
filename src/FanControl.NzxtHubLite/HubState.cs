using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace FanControl.NzxtHubLite;

internal sealed class DutyCommand
{
    internal int Port { get; }
    internal float Duty { get; }
    internal long Revision { get; }
    internal bool Release { get; }

    internal DutyCommand(int port, float duty, long revision, bool release)
    {
        Port = port;
        Duty = duty;
        Revision = revision;
        Release = release;
    }
}

// Pure state shared by host callbacks and the USB worker. No USB calls hold this
// lock, so a slow/unplugged hub cannot block the host's fan-control update loop.
internal sealed class HubState
{
    internal static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(3);
    internal static readonly TimeSpan HostTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(1);
    private const int ReleaseAttempts = 3;
    private readonly object gate = new object();
    private readonly HubModel model;
    private readonly Channel[] channels;
    private readonly Queue<string> warnings = new Queue<string>();
    private FanReading[]? readings;
    private TimeSpan lastReading;
    private TimeSpan heartbeat;
    private int connectedMask;

    private sealed class Channel
    {
        internal bool Owned;
        internal bool Release;
        internal bool RequiresSet;
        internal TimeSpan? LastSet;
        internal float Target;
        internal long Revision;
        internal float? Sent;
        internal bool SentConfirmed;
        internal TimeSpan LastSent;
        internal int ReleaseWrites;
        internal TimeSpan LastReleaseWrite;
        internal bool ReleaseWarned;
    }

    internal HubState(HubModel model)
    {
        this.model = model;
        channels = new Channel[model.PortCount];
        for (var i = 0; i < channels.Length; i++) channels[i] = new Channel();
    }

    internal void Heartbeat(TimeSpan now)
    {
        lock (gate)
        {
            // Observe the previous gap before replacing the heartbeat time.
            if (now - heartbeat >= HostTimeout)
            {
                foreach (var channel in channels)
                {
                    if (!channel.Owned) continue;
                    channel.RequiresSet = !channel.LastSet.HasValue ||
                        channel.LastSet.Value - heartbeat < HostTimeout ||
                        now - channel.LastSet.Value >= HostTimeout;
                }
            }
            heartbeat = now;
        }
    }

    internal void Set(int port, float duty, TimeSpan? now = null)
    {
        // Validate before changing any state.
        var target = Protocol.NormalizeDuty(model, port, duty);
        lock (gate)
        {
            var channel = channels[port];
            channel.Target = target;
            channel.Owned = true;
            channel.RequiresSet = false;
            channel.LastSet = now;
            channel.Release = false;
            channel.ReleaseWrites = 0;
            channel.ReleaseWarned = false;
            channel.Revision++;
        }
    }

    internal void Reset(int port)
    {
        lock (gate)
        {
            var channel = channels[port];
            // Repeated callbacks cannot restart an exhausted release budget.
            if (!channel.Owned || channel.Release) return;
            channel.Release = true;
            channel.ReleaseWrites = 0;
            channel.ReleaseWarned = false;
            channel.Revision++;
        }
    }

    internal bool Accept(byte[] bytes, int length, TimeSpan now)
    {
        var parsed = Protocol.ParseStatus(model, bytes, length);
        if (parsed == null) return false;
        lock (gate)
        {
            readings = parsed;
            lastReading = now;
            connectedMask = 0;
            for (var i = 0; i < parsed.Length; i++)
            {
                if (!parsed[i].Connected) continue;
                connectedMask |= 1 << i;
                var channel = channels[i];
                if (channel.Sent == parsed[i].Duty)
                    channel.SentConfirmed = true;

                // A successful USB write alone cannot release ownership.
                // A later status must confirm a write for this release revision.
                if (channel.Release && channel.ReleaseWrites > 0 &&
                    now >= channel.LastReleaseWrite && parsed[i].Duty == 100)
                {
                    channel.Owned = false;
                    channel.Release = false;
                    channel.RequiresSet = false;
                    channel.ReleaseWrites = 0;
                }
            }
            if (connectedMask != 0) Monitor.PulseAll(gate);
        }
        return true;
    }

    // Fan Control accepts the sensor list during Load. Keep the original
    // slot numbers even when one of the middle slots is absent.
    internal int ConnectedMask(TimeSpan wait = default, int expectedCount = 1)
    {
        lock (gate)
        {
            if (wait <= TimeSpan.Zero) return connectedMask;
            var elapsed = Stopwatch.StartNew();
            while (CountConnected() < expectedCount)
            {
                var remaining = wait - elapsed.Elapsed;
                if (remaining <= TimeSpan.Zero) break;
                Monitor.Wait(gate, remaining);
            }
            return connectedMask;
        }
    }

    private int CountConnected()
    {
        var count = 0;
        for (var port = 0; port < channels.Length; port++)
            if ((connectedMask & (1 << port)) != 0) count++;
        return count;
    }

    internal FanReading? Read(int port, TimeSpan now)
    {
        lock (gate)
        {
            if (readings == null || now - lastReading >= StaleAfter || !readings[port].Connected)
                return null;
            return readings[port];
        }
    }

    internal void Disconnected()
    {
        lock (gate)
        {
            readings = null;
            connectedMask = 0;
            foreach (var channel in channels)
            {
                channel.Sent = null;
                channel.SentConfirmed = false;
            }
        }
    }

    internal IReadOnlyList<string> DrainWarnings()
    {
        lock (gate)
        {
            if (warnings.Count == 0) return Array.Empty<string>();
            var result = warnings.ToArray();
            warnings.Clear();
            return result;
        }
    }

    internal IReadOnlyList<DutyCommand> Pending(TimeSpan now, bool stopping = false)
    {
        lock (gate)
        {
            var result = new List<DutyCommand>();
            var hostTimedOut = now - heartbeat >= HostTimeout;
            var stale = readings == null || now - lastReading >= StaleAfter;

            for (var port = 0; port < channels.Length; port++)
            {
                var channel = channels[port];
                if (!channel.Owned) continue;
                if (channel.Release) WarnIfReleaseUnconfirmed(port, channel, now);

                // Require a valid status from this connection before commanding
                // a port. Even emergency writes must target a known connected slot.
                if (readings == null || !readings[port].Connected) continue;
                if (stopping)
                {
                    result.Add(new DutyCommand(port, 100, channel.Revision, channel.Release));
                    continue;
                }

                if (channel.Release)
                {
                    if (channel.ReleaseWrites < ReleaseAttempts &&
                        (channel.ReleaseWrites == 0 || now - channel.LastReleaseWrite >= RetryAfter))
                        result.Add(new DutyCommand(port, 100, channel.Revision, true));
                    continue;
                }

                var duty = stale || hostTimedOut || channel.RequiresSet ? 100 : channel.Target;
                // A matching fresh report can avoid a write, unless an opposing
                // command is still unconfirmed and could change that duty.
                if (!stale && readings[port].Duty == duty &&
                    (channel.Sent == null || channel.SentConfirmed))
                    continue;
                if (channel.Sent == duty && now - channel.LastSent < RetryAfter)
                    continue;

                result.Add(new DutyCommand(port, duty, channel.Revision, false));
            }
            return result;
        }
    }

    private void WarnIfReleaseUnconfirmed(int port, Channel channel, TimeSpan now)
    {
        if (channel.ReleaseWrites < ReleaseAttempts || channel.ReleaseWarned ||
            now - channel.LastReleaseWrite < RetryAfter) return;

        channel.ReleaseWarned = true;
        warnings.Enqueue("Fan " + (port + 1) +
            ": reset to 100% was not confirmed after three writes; retaining shutdown fallback.");
    }

    internal void Sent(DutyCommand command, TimeSpan now)
    {
        lock (gate)
        {
            var channel = channels[command.Port];
            channel.Sent = command.Duty;
            channel.SentConfirmed = false;
            channel.LastSent = now;
            // Only a write for the current release counts towards its budget.
            if (command.Release && channel.Release && command.Revision == channel.Revision)
            {
                channel.ReleaseWrites++;
                channel.LastReleaseWrite = now;
            }
        }
    }
}
