using Cute.Lib.Contentful.BulkActions.Actions;
using FluentAssertions;

namespace Cute.Unit.Tests;

public class GenerateBulkActionContentFilterTests
{
    [Theory]
    [InlineData("litellm.BadRequestError: litellm.ContentPolicyViolationError: The response was filtered", true)]
    [InlineData("The response was filtered due to the prompt triggering Azure OpenAI's content management policy.", true)]
    [InlineData("{\"error\":{\"code\":\"content_filter\"}}", true)]
    [InlineData("HTTP 429 (rate_limit_exceeded)", false)]
    [InlineData("HTTP 500 Internal Server Error", false)]
    public void IsContentFilterError_OnlyMatchesContentFilterRejections(string message, bool expected)
    {
        GenerateBulkAction.IsContentFilterError(new InvalidOperationException(message)).Should().Be(expected);
    }
}
