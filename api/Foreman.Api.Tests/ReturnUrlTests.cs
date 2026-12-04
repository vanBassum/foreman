using Foreman.Api.Auth;

namespace Foreman.Api.Tests;

public class ReturnUrlTests
{
    [Theory]
    [InlineData("/", "/")]
    [InlineData("/vault/123", "/vault/123")]
    [InlineData("/zoek?q=brief#top", "/zoek?q=brief#top")]
    [InlineData(null, "/")]
    [InlineData("", "/")]
    [InlineData("vault", "/")]
    [InlineData("//evil.example", "/")]
    [InlineData("//evil.example/path", "/")]
    [InlineData("/\\evil.example", "/")]
    [InlineData("/ok\\..\\x", "/")]
    [InlineData("https://evil.example", "/")]
    [InlineData("javascript:alert(1)", "/")]
    [InlineData("/\tevil", "/")]
    [InlineData("/x\r\nSet-Cookie: a=b", "/")]
    [InlineData("/api", "/")]
    [InlineData("/api/auth/logout", "/")]
    [InlineData("/API/users", "/")]
    [InlineData("/api?x", "/")]
    [InlineData("/apiary", "/apiary")]
    public void Sanitize_allows_only_local_app_paths(string? input, string expected) =>
        Assert.Equal(expected, ReturnUrl.Sanitize(input));

    [Fact]
    public void Sanitize_rejects_overlong_paths() =>
        Assert.Equal("/", ReturnUrl.Sanitize("/" + new string('a', 2048)));
}
