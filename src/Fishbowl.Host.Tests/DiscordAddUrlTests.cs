using Fishbowl.Api.Endpoints;
using Xunit;

namespace Fishbowl.Host.Tests;

// The profile's "Add the bot" link comes from the bot token's first segment
// (the application's id, base64) — and from nothing else.
public class DiscordAddUrlTests
{
    // Not a token: the base64 of an application id and made-up rest, put
    // together at run time so no scanner takes the source for a leaked one.
    private static readonly string FakeToken = string.Join(".",
        Convert.ToBase64String("123456789012345678"u8), "GabcDe", "abcdefghijklmnopqrstuvwxyz0123456789ABCD");

    [Fact]
    public void AddUrl_ReadsTheApplicationId_FromTheToken()
    {
        Assert.Equal("https://discord.com/oauth2/authorize?client_id=123456789012345678&integration_type=1&scope=applications.commands",
            NotificationsApi.AddUrl(FakeToken));
    }

    [Theory]
    [InlineData("not-a-token")]
    [InlineData("aGVsbG8gd29ybGQ.x.y")]          // base64, but not an id ("hello world")
    [InlineData(".x.y")]
    [InlineData("@@@@.x.y")]
    public void AddUrl_IsNull_WhenTheTokenDoesntReadThatWay(string token) =>
        Assert.Null(NotificationsApi.AddUrl(token));
}
