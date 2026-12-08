using Microsoft.Extensions.Configuration;
using NPS.ID.PublicApi.BinaryApiClient.Recording;
using NPS.Intraday.Edge.Trading.V2;

namespace NPS.ID.PublicApi.BinaryApiClient.Tests;

/// <summary>P3: STOMP's own user (selection, validation) and the redactor that knows both names. Fake names only.</summary>
public class StompUserTests
{
    private static BinaryApiSettings Bind(string stompUser, string stompPassword)
    {
        var json = """
            {"BinaryApi":{"Username":"fake-user","Password":"pw-main","Pmd":{"Host":"wss://h/{0}"},"Trading":{"Host":"wss://t/{0}"},
             "Stomp":{"Username":"@U","Password":"@P"}}}
            """.Replace("@U", stompUser).Replace("@P", stompPassword);
        var config = new ConfigurationBuilder().AddJsonStream(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json))).Build();
        return config.GetSection("BinaryApi").Get<BinaryApiSettings>()!;
    }

    [Fact]
    public void Both_set_stomp_uses_its_own_credentials_and_bpmd_the_main_ones()
    {
        var s = Bind("fake-stomp-user", "pw-stomp");
        Assert.Equal("fake-stomp-user", s.StompUsername);
        Assert.Equal("pw-stomp", s.StompPassword);
        Assert.Equal("fake-user", s.Username);
        Assert.Equal("pw-main", s.Password);
        Assert.True(s.StompSeparateUser);
        Assert.Empty(s.Validate());
    }

    [Fact]
    public void Stomp_empty_means_the_main_user_everywhere()
    {
        var s = Bind("", "");
        Assert.Equal("fake-user", s.StompUsername);
        Assert.Equal("pw-main", s.StompPassword);
        Assert.False(s.StompSeparateUser);
        Assert.Empty(s.Validate());
    }

    [Fact]
    public void Stomp_user_equal_to_main_is_not_separate()
    {
        Assert.False(Bind("FAKE-USER", "pw-main").StompSeparateUser);
    }

    [Theory]
    [InlineData("fake-stomp-user", "")]
    [InlineData("", "pw-stomp")]
    public void Partly_set_stomp_user_is_a_startup_error(string user, string password)
    {
        Assert.Contains(Bind(user, password).Validate(), e => e.Contains("Stomp:Username"));
    }

    [Fact]
    public void Both_names_are_redacted_in_a_destination_an_error_text_and_an_execution_report()
    {
        var r = new Redactor(true, "fake-user", "fake-stomp-user");
        Assert.Equal("/user/<username>/v1/streaming/localview/8", r.Scrub("/user/fake-stomp-user/v1/streaming/localview/8"));
        Assert.Equal("API User <username> can login only once", r.Scrub("API User FAKE-USER can login only once"));

        var frame = new ServerFrame { OrderExecutionReport = new OrderExecutionReportPayload() };
        frame.OrderExecutionReport.OrderExecutionReports.Add(new OrderExecutionReport { UserId = "fake-stomp-user", Text = "x" });
        frame.OrderExecutionReport.OrderExecutionReports.Add(new OrderExecutionReport { UserId = "fake-user", Text = "x" });
        frame.OrderExecutionReport.OrderExecutionReports.Add(new OrderExecutionReport { UserId = "colleague", Text = "x" });
        var copy = r.ConfigurationFrame(frame)!.OrderExecutionReport.OrderExecutionReports;
        Assert.Equal("fake-stomp-user", copy[0].UserId); // ours: kept, text kept
        Assert.Equal("fake-user", copy[1].UserId);
        Assert.Equal(Redactor.CompanyUserPlaceholder, copy[2].UserId);
        Assert.Equal("<redacted>", copy[2].Text);
        Assert.Equal("x", copy[0].Text);
    }

    [Fact]
    public void A_name_containing_the_other_is_replaced_whole()
    {
        var text = "fake-user and fake-user-stomp";
        const string expected = "<username> and <username>";
        Assert.Equal(expected, new Redactor(true, "fake-user", "fake-user-stomp").Scrub(text));
        Assert.Equal(expected, new Redactor(true, "fake-user-stomp", "fake-user").Scrub(text));
    }

    [Fact]
    public void Disabled_or_no_names_changes_nothing()
    {
        Assert.Equal("fake-user", new Redactor(false, "fake-user").Scrub("fake-user"));
        Assert.Equal("fake-user", new Redactor(true, "", null).Scrub("fake-user"));
        Assert.Equal("fake-user", new Redactor(true, null!).Scrub("fake-user")); // lone null = null params array
    }

    [Fact]
    public void A_name_inside_the_placeholder_does_not_corrupt_it()
    {
        // Sequential replacing turned "<username>" into "<<username>name>" once "user" was replaced after "fake".
        Assert.Equal("<username> <username> <username>", new Redactor(true, "fake", "user").Scrub("fake user FAKE"));
    }
}
