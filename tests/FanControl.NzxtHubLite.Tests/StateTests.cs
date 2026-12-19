namespace FanControl.NzxtHubLite.Tests;

public sealed class StateTests
{
    private static TimeSpan At(double seconds) => TimeSpan.FromSeconds(seconds);
    private static HubState Ready()
    {
        var state = new HubState(ProtocolTests.Model);
        state.Accept(ProtocolTests.Status(), 64, At(0));
        state.Heartbeat(At(0));
        return state;
    }

    [Fact]
    public void OpeningAndReadingDoesNotChangeAnyFan()
    {
        var state = Ready();
        Assert.Empty(state.Pending(At(0)));
        Assert.Empty(state.Pending(At(10), stopping: true));
        Assert.Equal(1500, state.Read(4, At(1))!.Rpm);
    }

    [Fact]
    public void RequiresAValidReportOnEveryConnectionBeforeWriting()
    {
        var state = new HubState(ProtocolTests.Model);
        state.Set(2, 45);
        Assert.Empty(state.Pending(At(0)));
        state.Accept(ProtocolTests.Status(), 64, At(0));
        Assert.Equal(45, Assert.Single(state.Pending(At(0))).Duty);
        state.Disconnected();
        Assert.Null(state.Read(0, At(0)));
        Assert.Empty(state.Pending(At(0)));
        state.Accept(ProtocolTests.Status(), 64, At(0));
        Assert.Equal(45, Assert.Single(state.Pending(At(0))).Duty);
    }

    [Fact]
    public void DoesNotTreatAnEmptyPortAsAStoppedConnectedFan()
    {
        var state = Ready();
        var bytes = ProtocolTests.Status();
        bytes[18] = 0;
        state.Accept(bytes, 64, At(0));
        state.Set(2, 30);
        Assert.Null(state.Read(2, At(0)));
        Assert.Empty(state.Pending(At(0)));
    }

    [Fact]
    public void StaleTelemetryBecomesUnknownAndForcesManagedFansHigh()
    {
        var state = Ready();
        state.Set(4, 20);
        state.Heartbeat(At(3));
        Assert.Null(state.Read(4, At(3)));
        var command = Assert.Single(state.Pending(At(3)));
        Assert.Equal(4, command.Port);
        Assert.Equal(100, command.Duty);
    }

    [Fact]
    public void HostStallForcesFullSpeedEvenWithFreshUsbData()
    {
        var state = Ready();
        state.Set(0, 25);
        state.Accept(ProtocolTests.Status(), 64, At(5));
        Assert.Equal(100, Assert.Single(state.Pending(At(5))).Duty);
        state.Heartbeat(At(5));
        Assert.Equal(100, Assert.Single(state.Pending(At(5))).Duty);
        state.Set(0, 25, At(5));
        Assert.Equal(25, Assert.Single(state.Pending(At(5))).Duty);
    }

    [Fact]
    public void ResetDoesNothingToAnUnmanagedChannel()
    {
        var state = Ready();
        state.Reset(0);
        Assert.Empty(state.Pending(At(0)));
    }

    [Fact]
    public void ResetUsesFullSpeedUntilFreshTelemetryConfirmsThenRelinquishesOwnership()
    {
        var state = Ready();
        state.Set(1, 30);
        state.Reset(1);
        var command = Assert.Single(state.Pending(At(0)));
        Assert.Equal(100, command.Duty);
        Assert.True(command.Release);
        Assert.Single(state.Pending(At(0))); // Failed write: keep the reset pending.
        state.Sent(command, At(0));
        Assert.Empty(state.Pending(At(0)));
        Assert.Single(state.Pending(At(1)));
        var full = ProtocolTests.Status();
        full[41] = 100;
        state.Accept(full, 64, At(1));
        Assert.Empty(state.Pending(At(1)));
        Assert.Empty(state.Pending(At(1), stopping: true));
    }

    [Fact]
    public void AConcurrentSetIsNotLostWhenAnOlderResetCompletes()
    {
        var state = Ready();
        state.Set(1, 30);
        state.Reset(1);
        var oldReset = Assert.Single(state.Pending(At(0)));
        state.Set(1, 60);
        state.Sent(oldReset, At(0));
        Assert.Equal(60, Assert.Single(state.Pending(At(0))).Duty);
    }

    [Fact]
    public void ShutdownTouchesOnlyClaimedPorts()
    {
        var state = Ready();
        state.Set(0, 0);
        state.Set(4, 60);
        var commands = state.Pending(At(0), stopping: true);
        Assert.Equal(new[] { 0, 4 }, commands.Select(c => c.Port));
        Assert.All(commands, c => Assert.Equal(100, c.Duty));
    }

    [Fact]
    public void UnconfirmedDutiesRetryAfterOneSecondButChangesAreImmediate()
    {
        var state = Ready();
        state.Set(0, 41);
        state.Sent(Assert.Single(state.Pending(At(0))), At(0));
        Assert.Empty(state.Pending(At(.5)));
        state.Set(0, 50);
        Assert.Equal(50, Assert.Single(state.Pending(At(.5))).Duty);
        state.Set(0, 41);
        Assert.Single(state.Pending(At(1)));
    }

    [Fact]
    public void InvalidRequestsDoNotClaimTheChannel()
    {
        var state = Ready();
        Assert.Throws<ArgumentOutOfRangeException>(() => state.Set(0, float.NaN));
        Assert.Empty(state.Pending(At(0)));
    }

    [Fact]
    public void EmptySlotsAreNotSentResetOrEmergencyCommands()
    {
        var state = Ready();
        var status = ProtocolTests.Status();
        status[17] = status[19] = 0;
        state.Accept(status, 64, At(0));
        state.Set(1, 35);
        state.Set(3, 35);
        state.Reset(1);
        Assert.Empty(state.Pending(At(1)));
        Assert.Empty(state.Pending(At(4)));
        Assert.Empty(state.Pending(At(0), stopping: true));
    }

    [Fact]
    public void ConfirmedDutiesStayQuietWhileOtherSoftwareUsesTheHub()
    {
        var state = Ready();
        state.Set(0, 39.9f);
        Assert.Empty(state.Pending(At(0)));
        state.Accept(ProtocolTests.Status(), 64, At(1)); // Slot 1 reports 40%.
        state.Set(0, 40.1f);
        Assert.Empty(state.Pending(At(1)));
        var changed = ProtocolTests.Status();
        changed[40] = 70;
        state.Accept(changed, 64, At(2));
        Assert.Equal(40f, Assert.Single(state.Pending(At(2))).Duty);
    }

    [Fact]
    public void StaleInputsStillForceHighAfterConfirmedDuty()
    {
        var state = Ready();
        state.Set(0, 40);
        Assert.Empty(state.Pending(At(0)));
        state.Accept(ProtocolTests.Status(), 64, At(1));
        Assert.Equal(100f, Assert.Single(state.Pending(At(4))).Duty);
    }

    [Fact]
    public void ResetRetriesThreeTimesAndKeepsShutdownFallbackUntilLateConfirmation()
    {
        var state = Ready();
        state.Set(0, 25);
        state.Reset(0);
        for (int second = 0; second < 3; second++)
        {
            state.Heartbeat(At(second));
            state.Accept(ProtocolTests.Status(), 64, At(second));
            var reset = Assert.Single(state.Pending(At(second)));
            Assert.True(reset.Release);
            Assert.Equal(100, reset.Duty);
            state.Sent(reset, At(second));
            state.Reset(0);
            Assert.Empty(state.Pending(At(second + .5)));
            Assert.Empty(state.DrainWarnings());
        }
        state.Accept(ProtocolTests.Status(), 64, At(3));
        Assert.Empty(state.Pending(At(3)));
        Assert.Contains("reset to 100% was not confirmed", Assert.Single(state.DrainWarnings()));
        state.Reset(0);
        Assert.Empty(state.Pending(At(4)));
        Assert.Empty(state.DrainWarnings());
        Assert.Equal(100, Assert.Single(state.Pending(At(4), stopping: true)).Duty);

        var full = ProtocolTests.Status();
        full[40] = 100;
        state.Accept(full, 64, At(4));
        Assert.Empty(state.Pending(At(4), stopping: true));
    }

    [Fact]
    public void ResetNeedsItsOwnWriteEvenIfEarlierTelemetryAlreadyShowsFullSpeed()
    {
        var state = Ready();
        var full = ProtocolTests.Status();
        full[40] = 100;
        state.Accept(full, 64, At(0));
        state.Set(0, 100);
        Assert.Empty(state.Pending(At(0)));
        state.Reset(0);
        var release = Assert.Single(state.Pending(At(0)));
        state.Sent(release, At(0));
        Assert.Equal(100, Assert.Single(state.Pending(At(.5), stopping: true)).Duty);
        state.Accept(full, 64, At(.5));
        Assert.Empty(state.Pending(At(.5), stopping: true));
    }

    [Fact]
    public void ResetReconnectDoesNotRefillSuccessfulWriteBudget()
    {
        var state = Ready();
        state.Set(0, 30);
        state.Reset(0);
        state.Sent(Assert.Single(state.Pending(At(0))), At(0));
        state.Disconnected();
        Assert.Empty(state.Pending(At(1)));
        state.Accept(ProtocolTests.Status(), 64, At(1));
        state.Sent(Assert.Single(state.Pending(At(1))), At(1));
        state.Accept(ProtocolTests.Status(), 64, At(2));
        state.Sent(Assert.Single(state.Pending(At(2))), At(2));
        state.Disconnected();
        state.Accept(ProtocolTests.Status(), 64, At(3));
        Assert.Empty(state.Pending(At(3)));
        Assert.Single(state.DrainWarnings());
        Assert.Single(state.Pending(At(3), stopping: true));
    }

    [Fact]
    public void SupersededReleaseCannotConfirmNewResetOrUnclaimNewSet()
    {
        var state = Ready();
        state.Set(0, 25);
        state.Reset(0);
        var firstRelease = Assert.Single(state.Pending(At(0)));
        state.Set(0, 40);
        state.Reset(0);
        state.Sent(firstRelease, At(0));
        var full = ProtocolTests.Status();
        full[40] = 100;
        state.Accept(full, 64, At(.5));
        var secondRelease = Assert.Single(state.Pending(At(.5)));
        Assert.True(secondRelease.Release);
        Assert.NotEqual(firstRelease.Revision, secondRelease.Revision);
        state.Set(0, 40);
        state.Sent(secondRelease, At(.5));
        state.Accept(full, 64, At(1));
        Assert.Equal(40, Assert.Single(state.Pending(At(1))).Duty);
    }

    [Fact]
    public void HeartbeatFirstAfterGapRequiresFreshSetForEachManagedChannel()
    {
        var state = Ready();
        state.Set(0, 20);
        state.Set(2, 35);
        state.Disconnected();
        state.Heartbeat(At(5));
        state.Accept(ProtocolTests.Status(), 64, At(5));
        Assert.All(state.Pending(At(5)), command => Assert.Equal(100, command.Duty));
        state.Set(0, 20, At(5));
        var commands = state.Pending(At(5));
        Assert.Equal(new[] { 20f, 100f }, commands.Select(command => command.Duty));
    }

    [Fact]
    public void FreshSetBeforeHeartbeatRecoveryOnlyReleasesItsOwnChannel()
    {
        var state = Ready();
        state.Set(0, 20);
        state.Set(2, 35);
        state.Accept(ProtocolTests.Status(), 64, At(5));
        state.Set(0, 20, At(5));
        Assert.All(state.Pending(At(5)), command => Assert.Equal(100, command.Duty));
        state.Heartbeat(At(5));
        Assert.Equal(new[] { 20f, 100f }, state.Pending(At(5)).Select(command => command.Duty));
    }

    [Fact]
    public void ConfirmedFailsafeDutyDoesNotRepeatAndStaleTelemetryCannotSuppressFallback()
    {
        var state = Ready();
        state.Set(0, 25);
        state.Accept(ProtocolTests.Status(), 64, At(5));
        state.Sent(Assert.Single(state.Pending(At(5))), At(5));
        var full = ProtocolTests.Status();
        full[40] = 100;
        state.Accept(full, 64, At(6));
        Assert.Empty(state.Pending(At(6)));
        state.Accept(full, 64, At(7));
        state.Heartbeat(At(7));
        Assert.Empty(state.Pending(At(7)));
        Assert.Equal(100, Assert.Single(state.Pending(At(10))).Duty);
    }

    [Fact]
    public void AlreadyMatchingDutySkipsWriteUnlessConflictingCommandOutstanding()
    {
        var state = Ready();
        state.Set(0, 40);
        Assert.Empty(state.Pending(At(0)));
        state.Set(0, 25);
        state.Sent(Assert.Single(state.Pending(At(0))), At(0));
        state.Set(0, 40);
        var reverse = Assert.Single(state.Pending(At(.1)));
        Assert.Equal(40, reverse.Duty);
        state.Sent(reverse, At(.1));
        // The original matching report cannot confirm either command.
        Assert.Equal(40, Assert.Single(state.Pending(At(1.1))).Duty);
        state.Accept(ProtocolTests.Status(), 64, At(1.1));
        Assert.Empty(state.Pending(At(1.1)));
    }

    [Fact]
    public void HostStallReversesPreviouslyUnconfirmedLowDutyDespiteEarlierFullSpeedReport()
    {
        var state = Ready();
        var full = ProtocolTests.Status();
        full[40] = 100;
        state.Accept(full, 64, At(4));
        state.Set(0, 25, At(4));
        state.Sent(Assert.Single(state.Pending(At(4))), At(4));
        // This full-speed reading precedes the outstanding low-duty write.
        var failsafe = Assert.Single(state.Pending(At(5)));
        Assert.Equal(100, failsafe.Duty);
        state.Sent(failsafe, At(5));
        Assert.Single(state.Pending(At(6)));
        state.Accept(full, 64, At(6));
        Assert.Empty(state.Pending(At(6)));
    }

    [Fact]
    public void InitiallyMatchingTargetStillOwnsShutdownFallback()
    {
        var state = Ready();
        state.Set(0, 40);
        Assert.Empty(state.Pending(At(0)));
        Assert.Equal(100, Assert.Single(state.Pending(At(0), stopping: true)).Duty);
    }

    [Fact]
    public void SetDuringGapExpiresBeforeAProlongedHeartbeatRecovery()
    {
        var state = Ready();
        state.Set(0, 25);
        state.Set(2, 35);
        state.Accept(ProtocolTests.Status(), 64, At(5));
        Assert.All(state.Pending(At(5)), command => Assert.Equal(100, command.Duty));
        state.Set(0, 25, At(5));
        state.Set(2, 35, At(15.1));
        state.Heartbeat(At(20));
        state.Accept(ProtocolTests.Status(), 64, At(20));
        Assert.Equal(new[] { 100f, 35f }, state.Pending(At(20)).Select(command => command.Duty));

        state.Set(0, 25, At(20));
        Assert.Equal(new[] { 25f, 35f }, state.Pending(At(20)).Select(command => command.Duty));
    }
}
