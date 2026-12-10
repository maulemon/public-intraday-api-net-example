using NPS.ID.PublicApi.BinaryApiClient.Connection;
using NPS.ID.PublicApi.BinaryApiClient.Control;

namespace NPS.ID.PublicApi.BinaryApiClient.Tests;

public sealed class StatusWarningsTests
{
    private static readonly DateTime T = new(2026, 12, 10, 8, 0, 0, DateTimeKind.Utc);
    private const string Test = "wss://x.test.example/api";

    [Fact]
    public void Nothing_wrong_gives_empty_list() =>
        Assert.Empty(StatusWarnings.Build([("PMD", null), ("TRD", null)], true, true, Test));

    [Fact]
    public void Login_refusal_names_connection_and_time() =>
        Assert.Equal(["TRD refused: can login only once at 2026-12-10T08:00:00.000Z (same user active elsewhere?)"],
            StatusWarnings.Build([("PMD", null), ("TRD", T)], true, true, Test));

    [Fact]
    public void Trading_warnings_when_guard_off_and_host_not_test() =>
        Assert.Equal(["trading guard off", "not a test host"], StatusWarnings.Build([], true, false, "wss://prod/api"));

    [Fact]
    public void Trading_disabled_has_no_trading_warnings() =>
        Assert.Empty(StatusWarnings.Build([], false, false, ""));

    [Fact]
    public void Not_a_test_host_alone() =>
        Assert.Equal(["not a test host"], StatusWarnings.Build([], true, true, "wss://prod/api"));

    [Fact]
    public void Trading_on_guard_on_test_host_is_empty() =>
        Assert.Empty(StatusWarnings.Build([], true, true, Test));

    [Fact]
    public void Refusal_is_set_by_login_once_text_only_and_cleared_on_accept()
    {
        var r = new LoginRefusal();
        r.Refused("some other error", T);
        Assert.Null(r.RefusedAt);
        r.Refused("API User x can login only once. Disconnecting", T);
        Assert.Equal(T, r.RefusedAt);
        r.Accepted();
        Assert.Null(r.RefusedAt);
    }
}
