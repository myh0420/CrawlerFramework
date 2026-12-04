using System.Net;
using System.Net.Sockets;
using System.Text;
using CrawlerFramework.CrawlerDownloader.Headless;
using CrawlerFramework.CrawlerEntity.Models;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests;

/// <summary>
/// 真实浏览器渲染冒烟测试。
/// </summary>
/// <remarks>
/// 需要本机已执行 <c>playwright install chromium</c>，并设置环境变量
/// <c>CRAWLER_HEADLESS_TEST=1</c> 才会真正运行，避免 CI 环境因缺少浏览器而失败。
/// </remarks>
public class HeadlessBrowserSmokeTests
{
    private static bool BrowserTestEnabled =>
        Environment.GetEnvironmentVariable("CRAWLER_HEADLESS_TEST") == "1";

    [Fact]
    public async Task DownloadAsync_RendersJavaScriptInjectedContent()
    {
        if (!BrowserTestEnabled)
        {
            return;
        }

        const string pageHtml = "<html><body><div id=\"app\">shell</div>"
            + "<script>document.getElementById('app').textContent='rendered by chromium';</script>"
            + "</body></html>";

        using var server = new LoopbackHttpServer(pageHtml);
        var downloader = new HeadlessDownloader();
        await downloader.InitializeAsync();

        try
        {
            var result = await downloader.DownloadAsync(new CrawlRequest
            {
                Url = server.Url,
                Depth = 0,
            });

            Assert.True(result.IsSuccess, result.ErrorMessage);
            Assert.Contains("rendered by chromium", result.Content);
            Assert.NotEmpty(result.RawData);
            Assert.Equal(200, result.StatusCode);
        }
        finally
        {
            await downloader.ShutdownAsync();
        }
    }

    /// <summary>
    /// 极简回环 HTTP 服务，避免测试依赖外网或管理员 URL ACL。
    /// </summary>
    private sealed class LoopbackHttpServer : IDisposable
    {
        private readonly TcpListener listener;
        private readonly CancellationTokenSource cts = new();
        private readonly Task acceptLoop;

        public LoopbackHttpServer(string html)
        {
            this.listener = new TcpListener(IPAddress.Loopback, 0);
            this.listener.Start();
            var port = ((IPEndPoint)this.listener.LocalEndpoint).Port;
            this.Url = $"http://127.0.0.1:{port}/";
            var body = Encoding.UTF8.GetBytes(html);
            this.acceptLoop = Task.Run(() => this.ServeAsync(body, this.cts.Token));
        }

        public string Url { get; }

        public void Dispose()
        {
            this.cts.Cancel();
            this.listener.Stop();

            try
            {
                this.acceptLoop.Wait(TimeSpan.FromSeconds(2));
            }
            catch (AggregateException)
            {
                // 关闭时的连接中断可忽略
            }

            this.cts.Dispose();
        }

        private async Task ServeAsync(byte[] body, CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TcpClient client;

                try
                {
                    client = await this.listener.AcceptTcpClientAsync(cancellationToken);
                }
                catch (Exception)
                {
                    return;
                }

                _ = Task.Run(
                    async () =>
                    {
                        using (client)
                        {
                            try
                            {
                                var stream = client.GetStream();
                                var buffer = new byte[4096];
                                var received = new StringBuilder();

                                while (!received.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                                {
                                    var read = await stream.ReadAsync(buffer, cancellationToken);
                                    if (read == 0)
                                    {
                                        return;
                                    }

                                    received.Append(Encoding.ASCII.GetString(buffer, 0, read));
                                }

                                var header = $"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                                await stream.WriteAsync(Encoding.ASCII.GetBytes(header), cancellationToken);
                                await stream.WriteAsync(body, cancellationToken);
                                await stream.FlushAsync(cancellationToken);
                            }
                            catch (Exception)
                            {
                                // 浏览器提前断连可忽略
                            }
                        }
                    },
                    cancellationToken);
            }
        }
    }
}