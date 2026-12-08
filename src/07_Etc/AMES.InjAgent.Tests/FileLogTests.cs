using AMES.InjAgent.Core;
using Xunit;

namespace AMES.InjAgent.Tests;

public class FileLogTests
{
    [Fact]
    public void Appends_to_a_file_per_day()
    {
        var dir = Path.Combine(Path.GetTempPath(), "injlog_" + Guid.NewGuid().ToString("N"));
        try
        {
            var log = new FileLog(dir);
            log.Write("[M1] 첫 줄", new DateTime(2026, 12, 5, 23, 59, 59));
            log.Write("[M1] 둘째 줄", new DateTime(2026, 12, 6, 0, 0, 1));

            Assert.Contains("첫 줄", File.ReadAllText(Path.Combine(dir, "injagent_20261205.log")));
            Assert.Contains("둘째 줄", File.ReadAllText(Path.Combine(dir, "injagent_20261206.log")));
        }
        finally { Directory.Delete(dir, true); }
    }
}
