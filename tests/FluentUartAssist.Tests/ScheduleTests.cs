using FluentUartAssist.Core;
using Xunit;

namespace FluentUartAssist.Tests;

public sealed class ScheduleTests
{
    [Fact]
    public void GapAppliesAcrossGroupsAndManualReadDoesNotResumeAPausedGroup()
    {
        var s = PollSchedule.Create([new() { Gap = 30 }, new()]);
        Assert.Equal((0, 0), s.Take(0));
        s.Complete(0, 12, null);
        Assert.Equal((1, 30), s.Next(12));
        s.Pause(0, true);
        s.Request(0);
        Assert.Equal((0, 30), s.Next(12));
        s.Begin(0, 42);
        s.Complete(0, 65, null);
        Assert.True(s.Paused(0));
        Assert.Equal((1, 30), s.Next(65));
        s.Pause(1, true);
        Assert.Equal(-1, s.Next(500).Index);
        s.Pause(0, false);
        Assert.Equal((0,0), s.Next(500));
    }

    [Fact]
    public void RetryYieldsToOverduePeersAndRecoveryClearsBackoff()
    {
        var s = PollSchedule.Create([new() { Retries = 1, FailureLimit = 1, ProbePeriod = 5000 }, new()]);
        s.Begin(0, 0);
        s.Complete(0, 800, new TimeoutException());
        Assert.Equal(1, s.Retry(0));
        Assert.Equal(1, s.Take(800).Index);
        s.Complete(1, 820, null);
        Assert.Equal(0, s.Take(820).Index);
        s.Complete(0, 1620, new TimeoutException());
        Assert.True(s.Offline(0));
        s.Pause(1,true);
        Assert.Equal((0,5000),s.Next(1620));
        s.Begin(0,6620);
        s.Complete(0,7000, new TimeoutException());
        Assert.Equal(0, s.Retry(0));
        s.Request(0);
        s.Begin(0,7200);
        s.Complete(0,7220,null);
        Assert.False(s.Offline(0));
        Assert.Equal((0,980),s.Next(7220));
    }

    [Fact]
    public void DeviceIllegalAddressIsNotRetriedOrTreatedAsTransportFailure()
    {
        var s = PollSchedule.Create([new(){ Retries=2,FailureLimit=1 }]);
        s.Begin(0,0);
        s.Complete(0,10,new DeviceException(2));
        Assert.False(s.Offline(0));
        Assert.Equal(0,s.Retry(0));
        Assert.Equal((0,990),s.Next(10));
    }

    [Fact]
    public void PriorityHasBoundedEffectAndValidationRejectsInvalidSchedules()
    {
        var s = PollSchedule.Create([new(){Priority=0}, new(){Priority=2,Period=50}]);
        Assert.Equal(1,s.Take(0).Index);
        Assert.Equal(0,s.Take(100).Index);
        Assert.Throws<ArgumentException>(()=>PollSchedule.Create([new(){Enabled=false}]));
        foreach (var g in new PollGroup[] {new(){Retries=6},new(){ProbePeriod=0},new(){FailureLimit=-1},new(){Gap=-1},new(){Priority=4}})
            Assert.Throws<ArgumentException>(()=>g.Validate());
    }
}
