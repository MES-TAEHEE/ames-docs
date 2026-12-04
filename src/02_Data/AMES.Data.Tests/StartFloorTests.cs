using AMES.Data.Repositories;
using Xunit;

namespace AMES.Data.Tests;

public class StartFloorTests
{
    static readonly DateTime Now = new(2026, 12, 4, 10, 30, 0);
    static readonly DateTime Today = Now.Date;

    [Fact]
    public void No_designation_uses_batch_start()
        => Assert.Equal((Today.AddDays(2), 0), PpRepository.StartFloor(null, Now, Today.AddDays(2), 0));

    [Fact]
    public void Designated_time_wins_over_later_batch_start()
        => Assert.Equal((Today, 13 * 60), PpRepository.StartFloor(Today.AddHours(13), Now, Today.AddDays(2), 0));

    [Fact]
    public void Past_designation_is_pulled_up_to_now()
        => Assert.Equal((Today, 10 * 60 + 30), PpRepository.StartFloor(Today.AddDays(-1).AddHours(13), Now, Today, 630));
}
