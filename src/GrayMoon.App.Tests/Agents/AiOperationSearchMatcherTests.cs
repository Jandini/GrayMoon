using GrayMoon.App.Services.Ui;

namespace GrayMoon.App.Tests.Agents;

public sealed class AiOperationSearchMatcherTests
{
    private static readonly AiOperationSearchRow Row =
        new("claude", "Prepare Workspace", "GrayMoon / mcp", "succeeded", "add-graymoon-mcp was created from the fetched base.");

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("claude")]
    [InlineData("prepare")]
    [InlineData("graymoon / mcp")]
    [InlineData("SUCCEEDED")]
    [InlineData("fetched base")]
    [InlineData("client:claude op:prepare")]
    [InlineData("where:mcp result:succ")]
    [InlineData("codex or prepare")]
    public void A_term_matches_the_client_operation_place_result_or_summary(string? query)
        => Assert.True(AiOperationSearchMatcher.Matches(Row, query));

    [Theory]
    [InlineData("codex")]
    [InlineData("client:prepare")]
    [InlineData("result:fetched")]
    [InlineData("repo:graymoon")]
    [InlineData("claude failed")]
    public void A_term_that_names_nothing_in_the_row_or_the_wrong_field_does_not_match(string query)
        => Assert.False(AiOperationSearchMatcher.Matches(Row, query));
}
