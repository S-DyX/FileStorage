using Xunit;

namespace FileStorage.Tests;

public partial class ResourceTests
{
    [Fact]
    [Trait("Category", "RecoveryStress")]
    public async Task RepeatedHttpRecovery()
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("FS38_REPEAT"), out int count)) count = 1;
        Assert.InRange(count, 1, 10000);
        var errors = new List<string>();
        for (int i = 0; i < count; i++)
        {
            foreach (Func<Task> run in new Func<Task>[] {HttpSmallReceiptsSurviveRestartAndDoNotRepublish,
                HttpPendingIntentIsDiscardedBeforePartRemoval, FailedGroupedPublishCanResumeAfterRestart})
                try { await run(); }
                catch (Exception e) { errors.Add($"{i} {run.Method.Name} {e.Message}"); }
        }
        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors));
    }
}
