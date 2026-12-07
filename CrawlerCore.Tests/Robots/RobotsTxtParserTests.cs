using System.Net;
using System.Text;
using CrawlerFramework.CrawlerCore.Robots;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests.Robots;

/// <summary>
/// robots.txt 的请求地址必须保留端口，否则非 80/443 的站点每次都要等满超时。
/// </summary>
public sealed class RobotsTxtParserTests
{
    [Fact]
    public async Task IsAllowed_NonDefaultPort_FetchesRobotsFromSamePort()
    {
        var handler = new RecordingHandler("User-agent: *\r\nDisallow: /private\r\n");
        using var httpClient = new HttpClient(handler);
        var parser = new RobotsTxtParser(null, httpClient);

        var disallowed = await parser.IsAllowedAsync("http://127.0.0.1:8141/private/page.html");
        var allowed = await parser.IsAllowedAsync("http://127.0.0.1:8141/public/page.html");

        Assert.False(disallowed);
        Assert.True(allowed);
        Assert.Equal("http://127.0.0.1:8141/robots.txt", handler.RequestedUris.Single());
    }

    [Fact]
    public async Task IsAllowed_DefaultPort_UsesAuthorityAsIs()
    {
        var handler = new RecordingHandler(string.Empty);
        using var httpClient = new HttpClient(handler);
        var parser = new RobotsTxtParser(null, httpClient);

        await parser.IsAllowedAsync("http://example.com/a");

        Assert.Equal("http://example.com/robots.txt", handler.RequestedUris.Single());
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly string body;

        public RecordingHandler(string body)
        {
            this.body = body;
        }

        public List<string> RequestedUris { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            this.RequestedUris.Add(request.RequestUri!.ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(this.body, Encoding.UTF8, "text/plain"),
            });
        }
    }
}