using GrayMoon.Common.Git;
using GrayMoon.Worker.Services.GitChanges;

namespace GrayMoon.Worker.Tests.Changes;

/// <summary>What the parser does with output that real git gives rarely or never; the framing itself is held by <see cref="GitRevisionReaderTests"/>.</summary>
public sealed class GitHistoryParserTests
{
    private static readonly string Id = new('a', 40);
    private static readonly string Other = new('b', 40);
    private static readonly string Zero = new('0', 40);

    private static string Header(string at = "1", string subject = "s", string author = "n") => $"\0@\0{Id}\0{Other}\0{author}\0{at}\0{at}\0{subject}\0\0";

    [Theory]
    [InlineData("")]
    [InlineData("notadate")]
    [InlineData("99999999999999999999")]
    [InlineData("999999999999999")]
    public void A_date_that_cannot_be_read_is_unknown_and_not_1970(string date)
    {
        var commit = Assert.Single(GitHistoryParser.ParseLog(Header(at: date)));

        Assert.Null(commit.AuthoredAt);
        Assert.Null(commit.CommittedAt);
    }

    [Fact]
    public void The_start_of_1970_is_a_date() =>
        Assert.Equal(DateTimeOffset.UnixEpoch, Assert.Single(GitHistoryParser.ParseLog(Header(at: "0"))).CommittedAt);

    [Fact]
    public void An_empty_author_and_subject_do_not_shift_the_fields()
    {
        var commit = Assert.Single(GitHistoryParser.ParseLog(Header(subject: "", author: "") + $"\n:000000 100644 {Zero} {Id} A\0@\0"));

        Assert.Equal(("", ""), (commit.AuthorName, commit.Subject));
        Assert.Equal("@", Assert.Single(commit.Files).Path);
    }

    [Fact]
    public void A_very_long_subject_is_cut_and_never_inside_a_character()
    {
        var commit = Assert.Single(GitHistoryParser.ParseLog(Header(subject: new string('x', 999) + "\U0001F600" + new string('y', 5000))));

        Assert.Equal(new string('x', 999), commit.Subject);
    }

    [Theory]
    [InlineData("X")]
    [InlineData("")]
    public void An_unknown_status_is_an_error(string status) =>
        Assert.Throws<GitHistoryFormatException>(() => GitHistoryParser.ParseRaw($":100644 100644 {Id} {Other} {status}\0a.txt\0"));

    [Fact]
    public void Output_that_ends_in_the_middle_is_an_error_and_not_a_shorter_history()
    {
        Assert.Throws<GitHistoryFormatException>(() => GitHistoryParser.ParseLog($"\0@\0{Id}\0{Other}"));
        Assert.Throws<GitHistoryFormatException>(() => GitHistoryParser.ParseLog(Header() + "surprise\0"));
        Assert.Throws<GitHistoryFormatException>(() => GitHistoryParser.ParseRaw($":100644 100644 {Id} {Other} R100\0a.txt\0"));
        Assert.Throws<GitHistoryFormatException>(() => GitHistoryParser.ParseRaw($":100644 100644 {Id} {Other} M"));
        Assert.Throws<GitHistoryFormatException>(() => GitHistoryParser.ParseRaw("M\0a.txt\0"));
    }
}
