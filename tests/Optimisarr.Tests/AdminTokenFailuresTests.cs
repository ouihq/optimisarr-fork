using Optimisarr.Api.Security;

namespace Optimisarr.Tests;

public sealed class AdminTokenFailuresTests
{
    private readonly StepClock _clock = new();

    private sealed class StepClock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void Wrong_tokens_block_only_their_own_client_for_one_window()
    {
        var failures = new AdminTokenFailures(_clock);
        for (var attempt = 0; attempt < AdminTokenFailures.Limit; attempt++)
        {
            Assert.False(failures.IsBlocked("a"));
            failures.Record("a", $"guess-{attempt}");
        }

        Assert.True(failures.IsBlocked("a"));
        Assert.False(failures.IsBlocked("b"));
        _clock.Now += AdminTokenFailures.Window;
        Assert.False(failures.IsBlocked("a"));
    }

    [Fact]
    public void A_client_repeating_one_stale_token_never_blocks_its_address()
    {
        var failures = new AdminTokenFailures(_clock);
        for (var attempt = 0; attempt < AdminTokenFailures.Limit * 3; attempt++) failures.Record("a", "old-token");

        Assert.False(failures.IsBlocked("a"));
    }
}
