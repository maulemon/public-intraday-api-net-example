using NPS.ID.PublicApi.BinaryApiClient.Connection;

namespace NPS.ID.PublicApi.BinaryApiClient.Tests;

/// <summary>P4: startup-command line validation and the "run now?" gate. No sockets.</summary>
public class StartupCommandsTests
{
    private static BinaryApiSettings Valid() => new()
    {
        Username = "fake-user", Password = "pw", Pmd = { Host = "wss://h/{0}" }, Trading = { Enabled = false },
    };

    [Theory]
    [InlineData("csub")]
    [InlineData("lvsub 8 9 10 11")]
    [InlineData("DASUB")]
    [InlineData("tsub")]
    [InlineData("pssub 8")]
    [InlineData("h2hsub 8")]
    [InlineData("atcsub 8")]
    public void Allowed_pmd_lines_pass(string line)
    {
        var s = Valid();
        s.Pmd.StartupCommands = [line];
        Assert.Empty(s.Validate());
    }

    [Theory]
    [InlineData("order side=BUY")]
    [InlineData("lvunsub")]
    [InlineData("conn pmd abort")]
    [InlineData("stomp sub streaming/localview/8")]
    [InlineData("")]
    [InlineData("lvsub")]
    [InlineData("pssub")]
    [InlineData("h2hsub")]
    [InlineData("atcsub")]
    public void Refused_pmd_lines_name_the_line(string line)
    {
        var s = Valid();
        s.Pmd.StartupCommands = ["csub", line];
        var errors = s.Validate();
        var e = Assert.Single(errors);
        Assert.Contains($"'{line}'", e);
        Assert.Contains("Pmd:StartupCommands", e);
    }

    [Fact]
    public void Stomp_lines_must_be_stomp_sub_with_a_topic()
    {
        var s = Valid();
        s.Stomp.StartupCommands = ["stomp sub conflated/contracts streaming/localview/8"];
        Assert.Empty(s.Validate());

        foreach (var bad in new[] { "csub", "stomp unsub sub-1", "stomp subs", "stomp sub", "send pmd text x" })
        {
            s.Stomp.StartupCommands = [bad];
            Assert.Contains($"'{bad}'", Assert.Single(s.Validate()));
        }
    }

    [Fact]
    public void Empty_lists_are_the_default_and_valid()
    {
        var s = Valid();
        Assert.Empty(s.Pmd.StartupCommands);
        Assert.Empty(s.Stomp.StartupCommands);
        Assert.Empty(s.Validate());
    }

    /// <summary>A runner with a scripted executor; <see cref="Current"/> is the connection's session (null = not connected).</summary>
    private sealed class Rig
    {
        public string? Current = "s1";
        public int Calls, Running, MaxRunning;
        public readonly List<(string? Session, int Attempt, bool Done, IReadOnlyList<StartupLineOutcome> Lines)> Records = [];
        public readonly StartupRunner Runner;

        public Rig(string[] lines, bool stomp, Func<string, int, Task<StartupLineResult>>? exec = null)
        {
            exec ??= (_, _) => Task.FromResult(new StartupLineResult(true, null, 1));
            Runner = new StartupRunner(lines, stomp,
                async (line, ct) =>
                {
                    var call = Interlocked.Increment(ref Calls);
                    MaxRunning = Math.Max(MaxRunning, Interlocked.Increment(ref Running));
                    try { return await exec(line, call); }
                    finally { Interlocked.Decrement(ref Running); }
                },
                (ws, attempt, done, outcomes) => Records.Add((ws, attempt, done, outcomes)),
                () => Current);
        }
    }

    [Fact]
    public async Task First_connected_runs_all_lines_and_success_means_never_again()
    {
        var rig = new Rig(["csub", "dasub"], stomp: false);
        await rig.Runner.OnConnectedAsync("s1", default);
        var r = Assert.Single(rig.Records);
        Assert.True(r.Done);
        Assert.Equal(1, r.Attempt);
        Assert.Equal(2, rig.Calls);
        Assert.True(rig.Runner.Done);

        await rig.Runner.OnConnectedAsync("s1", default);
        Assert.Equal(2, rig.Calls);
        Assert.Single(rig.Records);
    }

    [Fact]
    public async Task A_failed_run_is_retried_in_full_on_the_very_next_connected()
    {
        var fail = true;
        var rig = new Rig(["csub", "dasub"], stomp: false,
            (line, _) => Task.FromResult(new StartupLineResult(!(fail && line == "csub"), "boom", 1)));
        await rig.Runner.OnConnectedAsync("s1", default);
        Assert.False(rig.Records[0].Done);
        Assert.False(rig.Runner.Done);
        Assert.Equal(2, rig.Calls); // the later line still ran

        fail = false;
        rig.Current = "s2";
        await rig.Runner.OnConnectedAsync("s2", default);
        Assert.Equal(4, rig.Calls); // ALL lines again
        Assert.True(rig.Records[1].Done);
        Assert.Equal(2, rig.Records[1].Attempt);
    }

    [Fact]
    public async Task A_partial_multi_topic_stomp_line_fails_the_run()
    {
        // CommandProcessor turns "one of several topics not subscribed" into ok:false; the runner must not accept it.
        var rig = new Rig(["stomp sub a b"], stomp: true, (_, _) => Task.FromResult(new StartupLineResult(false, "stomp sub: not subscribed: b", 1)));
        await rig.Runner.OnConnectedAsync("s1", default);
        Assert.False(rig.Records[0].Done);
        Assert.Equal("stomp sub: not subscribed: b", rig.Records[0].Lines[0].Error);
    }

    [Fact]
    public async Task Stomp_already_active_sends_nothing_and_counts_ok_but_pmd_nothing_sent_fails()
    {
        var none = (string _, int _) => Task.FromResult(new StartupLineResult(true, null, 0));
        var stomp = new Rig(["stomp sub a"], stomp: true, none);
        await stomp.Runner.OnConnectedAsync("s1", default);
        Assert.True(stomp.Records[0].Done);

        var pmd = new Rig(["csub"], stomp: false, none);
        await pmd.Runner.OnConnectedAsync("s1", default);
        Assert.False(pmd.Records[0].Done);
        Assert.Equal("nothing was sent", pmd.Records[0].Lines[0].Error);
    }

    [Fact]
    public async Task A_run_whose_session_changed_counts_as_failed()
    {
        Rig? rig = null;
        rig = new Rig(["csub"], stomp: false, (_, _) =>
        {
            rig!.Current = "s2"; // the socket was replaced while the line ran
            return Task.FromResult(new StartupLineResult(true, null, 1));
        });
        await rig.Runner.OnConnectedAsync("s1", default);
        Assert.False(rig.Records[0].Done);
        Assert.False(rig.Runner.Done);

        rig.Current = null; // not connected at the end also fails
        await rig.Runner.OnConnectedAsync("s3", default);
        Assert.False(rig.Records[1].Done);
    }

    [Fact]
    public async Task A_connected_during_a_run_never_runs_twice_at_once_and_reruns_for_the_new_session()
    {
        var release = new TaskCompletionSource();
        Rig? rig = null;
        rig = new Rig(["csub"], stomp: false, async (_, call) =>
        {
            if (call == 1) await release.Task; // the first run is still going when `connected` arrives again
            return new StartupLineResult(true, null, 1);
        });

        var first = rig.Runner.OnConnectedAsync("s1", default);
        await rig.Runner.OnConnectedAsync("s2", default); // returns at once: a run is in progress
        Assert.Equal(1, rig.Calls);

        rig.Current = "s2"; // the first socket is gone; the first run's result belongs to a dead session
        release.SetResult();
        await first;

        Assert.Equal(1, rig.MaxRunning);
        Assert.Equal(2, rig.Records.Count);
        Assert.False(rig.Records[0].Done);
        Assert.Equal(("s2", 2, true), (rig.Records[1].Session, rig.Records[1].Attempt, rig.Records[1].Done));
        Assert.True(rig.Runner.Done);
    }

    [Fact]
    public void Gate_a_refused_login_never_calls_it_so_the_first_connected_still_runs()
    {
        var g = new StartupGate();
        Assert.True(g.TryBegin("s7", out var attempt)); // however many sockets were refused before
        Assert.Equal(1, attempt);
        Assert.False(g.TryBegin("s8", out _)); // in progress
        Assert.False(g.End(done: true, "s7", out _, out _));
        Assert.True(g.Done);
        Assert.False(g.TryBegin("s9", out _));
    }
}
