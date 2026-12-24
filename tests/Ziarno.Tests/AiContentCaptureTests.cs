using Ziarno.Audit;
using Ziarno.Tools;

namespace Ziarno.Tests;

public sealed class AiContentCaptureTests
{
    [Fact]
    public async Task Closing_requires_finished_tasks_and_blocks_a_late_append()
    {
        var ct = TestContext.Current.CancellationToken;
        var origin = new AiAuditContext("qa-spolka", "qa-osoba", "qa-sprawa") { ObjectId = "qa-dokument" };
        using var identity = origin.Use();
        using var operation = AiOperationScope.Begin("odczyt");
        using var map = new AiPseudonymizationSession();
        var frame = new AiContentCapture.Frame(origin, AiOperationScope.Current!.Id, map);
        Assert.Throws<InvalidDataException>(() => frame.RequireProof(null));
        using var content = new ByteArrayContent("{}"u8.ToArray());

        using (var pending = await frame.PrepareAsync(content, ct))
        {
            Assert.Throws<InvalidDataException>(() => frame.GetCompleted());
            pending.Confirm();
            Assert.Throws<InvalidDataException>(() => frame.GetCompleted());
        }

        Assert.Equal("{}"u8.ToArray(), Assert.Single(frame.GetCompleted()).ToArray());
        await Assert.ThrowsAsync<InvalidDataException>(() => frame.PrepareAsync(content, ct));
    }
}
