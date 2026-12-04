using AMES.Data.Services;
using Xunit;
using static AMES.Data.Services.SlotProgressRules;

namespace AMES.Data.Tests;

public class SlotProgressRulesTests
{
    [Fact]
    public void Fills_earlier_slots_first()
    {
        var r = Allocate([100m, 100m, 100m], 150m, finished: false);
        Assert.Equal([new(100m, State.Done), new(50m, State.Partial), new(0m, State.None)], r);
    }

    [Fact]
    public void A_finished_step_marks_short_slots_as_ended()
    {
        var r = Allocate([100m, 100m, 100m], 150m, finished: true);
        Assert.Equal([new(100m, State.Done), new(50m, State.Ended), new(0m, State.Ended)], r);
    }

    [Fact]
    public void A_slot_without_planned_quantity_is_not_done_until_the_step_ends()
    {
        Assert.Equal(State.None, Allocate([0m], 10m, finished: false)[0].State);
        Assert.Equal(State.Ended, Allocate([0m], 10m, finished: true)[0].State);
    }
}
