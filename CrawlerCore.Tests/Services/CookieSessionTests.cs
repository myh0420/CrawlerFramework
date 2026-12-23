using System.Net;
using System.Text.Json;
using CrawlerFramework.CrawlerCore.AntiBot;
using CrawlerFramework.CrawlerEntity.Configuration;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests.Services;

/// <summary>
/// 会话 Cookie：初始注入、跨运行持久化、只读快照的边界.
/// </summary>
public class CookieSessionTests : IDisposable
{
    private readonly string tempDir;

    public CookieSessionTests()
    {
        this.tempDir = Path.Combine(Path.GetTempPath(), "crawler-cookie-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(this.tempDir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(this.tempDir, recursive: true);
        }
        catch (IOException)
        {
            // 临时目录清不掉不该让测试红
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task InitializeAsync_SeedsCookiesFromConfig()
    {
        var service = this.CreateService(persist: false, seed: new Dictionary<string, string>
        {
            ["example.com"] = "sid=abc123; theme=dark",
        });

        await service.InitializeAsync();

        var request = new HttpRequestMessage(HttpMethod.Get, "https://example.com/page");
        service.ConfigureRequest(request, "https://example.com/page");

        var cookie = string.Join("; ", request.Headers.GetValues("Cookie"));
        Assert.Contains("sid=abc123", cookie);
        Assert.Contains("theme=dark", cookie);

        var snapshot = await service.GetCookieSnapshotAsync();
        Assert.Equal(2, snapshot.CookieCount);
        Assert.Equal(2, snapshot.SeededCount);
    }

    [Fact]
    public async Task SetCookie_ThenSave_ThenNewInstanceLoadsIt()
    {
        var file = Path.Combine(this.tempDir, "cookies.json");
        var first = this.CreateService(persist: true, file: file);
        await first.InitializeAsync();

        var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Headers.TryAddWithoutValidation("Set-Cookie", "sid=runtime-42; Path=/");
        first.ProcessResponseCookies(response, "http://127.0.0.1:5399/page");

        await first.SaveCookiesAsync();

        Assert.True(File.Exists(file), "开启持久化后必须写出 Cookie 文件");
        var json = await File.ReadAllTextAsync(file);
        Assert.Contains("runtime-42", json);

        // 新实例（等价于进程重启）应该把这条 Cookie 捡回来
        var second = this.CreateService(persist: true, file: file);
        await second.InitializeAsync();

        var request = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1:5399/next");
        second.ConfigureRequest(request, "http://127.0.0.1:5399/next");

        Assert.Contains("sid=runtime-42", string.Join("; ", request.Headers.GetValues("Cookie")));
        var snapshot = await second.GetCookieSnapshotAsync();
        Assert.Equal(1, snapshot.CookieCount);
        Assert.NotNull(snapshot.LastLoadedAtUtc);
    }

    [Fact]
    public async Task ConfigureRequest_WithoutExplicitInit_StillLoadsFile()
    {
        var file = Path.Combine(this.tempDir, "cookies.json");
        await File.WriteAllTextAsync(file, """
        {
          "savedAtUtc": "2026-12-23T00:00:00Z",
          "cookies": [
            { "host": "example.com", "name": "sid", "value": "from-file", "path": "/", "expiresAtUtc": null, "secure": false, "httpOnly": false }
          ]
        }
        """);

        // 刻意不调 InitializeAsync：这个服务是直接注入下载器的，引擎不会替它初始化。
        // 实测过"文件在、重启后一条都没恢复"，所以加载必须挂在首次真正用 Cookie 的位置。
        var service = this.CreateService(persist: true, file: file);
        var request = new HttpRequestMessage(HttpMethod.Get, "https://example.com/");
        service.ConfigureRequest(request, "https://example.com/");

        Assert.Contains("sid=from-file", string.Join("; ", request.Headers.GetValues("Cookie")));
        Assert.NotNull((await service.GetCookieSnapshotAsync()).LastLoadedAtUtc);
    }

    [Fact]
    public async Task LoadCookiesFromFile_SkipsExpired()
    {
        var file = Path.Combine(this.tempDir, "cookies.json");
        var expired = DateTime.UtcNow.AddHours(-1).ToString("O");
        await File.WriteAllTextAsync(file, $$"""
        {
          "savedAtUtc": "{{DateTime.UtcNow.AddDays(-2):O}}",
          "cookies": [
            { "host": "example.com", "name": "old", "value": "stale", "path": "/", "expiresAtUtc": "{{expired}}", "secure": false, "httpOnly": false },
            { "host": "example.com", "name": "fresh", "value": "good", "path": "/", "expiresAtUtc": null, "secure": false, "httpOnly": false }
          ]
        }
        """);

        var service = this.CreateService(persist: true, file: file);
        await service.InitializeAsync();

        var request = new HttpRequestMessage(HttpMethod.Get, "http://example.com/");
        service.ConfigureRequest(request, "http://example.com/");
        var cookie = string.Join("; ", request.Headers.GetValues("Cookie"));

        // 过期凭据复活会让站点把请求当"已登出"甚至"会话被劫持"，必须丢掉
        Assert.DoesNotContain("stale", cookie);
        Assert.Contains("good", cookie);
    }

    [Fact]
    public async Task Snapshot_ExposesNamesAndLengthsButNeverValues()
    {
        var service = this.CreateService(persist: false, seed: new Dictionary<string, string>
        {
            ["example.com"] = "sid=top-secret-value",
        });
        await service.InitializeAsync();

        var snapshot = await service.GetCookieSnapshotAsync();
        var json = JsonSerializer.Serialize(snapshot);

        var entry = Assert.Single(Assert.Single(snapshot.Hosts).Cookies);
        Assert.Equal("sid", entry.Name);
        Assert.Equal("top-secret-value".Length, entry.ValueLength);
        Assert.DoesNotContain("top-secret-value", json);
    }

    [Fact]
    public async Task PersistDisabled_WritesNoFile()
    {
        var file = Path.Combine(this.tempDir, "cookies.json");
        var service = this.CreateService(persist: false, file: file);
        await service.InitializeAsync();

        var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Headers.TryAddWithoutValidation("Set-Cookie", "sid=abc; Path=/");
        service.ProcessResponseCookies(response, "http://example.com/");
        await service.SaveCookiesAsync();

        Assert.False(File.Exists(file), "默认不持久化：没人要求时不该把凭据写到磁盘");
        Assert.Null((await service.GetCookieSnapshotAsync()).CookieFile);
    }

    [Fact]
    public async Task ClearCookies_HostOnly_RemovesJustThatHost()
    {
        var service = this.CreateService(persist: false, seed: new Dictionary<string, string>
        {
            ["a.example.com"] = "sid=a",
            ["b.example.com"] = "sid=b",
        });
        await service.InitializeAsync();

        var remaining = await service.ClearCookiesAsync("a.example.com");

        Assert.Equal(1, remaining);
        var snapshot = await service.GetCookieSnapshotAsync();
        Assert.Equal("b.example.com", Assert.Single(snapshot.Hosts).Host);
    }

    [Fact]
    public async Task ClearCookies_All_AlsoEmptiesFile()
    {
        var file = Path.Combine(this.tempDir, "cookies.json");
        var service = this.CreateService(persist: true, file: file, seed: new Dictionary<string, string>
        {
            ["example.com"] = "sid=a",
        });
        await service.InitializeAsync();
        await service.SaveCookiesAsync();

        await service.ClearCookiesAsync(null);

        var json = await File.ReadAllTextAsync(file);
        Assert.DoesNotContain("sid", json);
        Assert.Equal(0, (await service.GetCookieSnapshotAsync()).CookieCount);
    }

    [Fact]
    public async Task Load_CorruptFile_DoesNotThrow()
    {
        var file = Path.Combine(this.tempDir, "cookies.json");
        await File.WriteAllTextAsync(file, "this is not json");

        var service = this.CreateService(persist: true, file: file);
        await service.InitializeAsync();

        var snapshot = await service.GetCookieSnapshotAsync();
        Assert.Equal(0, snapshot.CookieCount);
    }

    [Fact]
    public async Task Save_IsAtomic_LeavesNoTempFile()
    {
        var file = Path.Combine(this.tempDir, "nested", "cookies.json");
        var service = this.CreateService(persist: true, file: file, seed: new Dictionary<string, string>
        {
            ["example.com"] = "sid=a",
        });
        await service.InitializeAsync();

        await service.SaveCookiesAsync();

        Assert.True(File.Exists(file));
        Assert.False(File.Exists(file + ".tmp"), "临时文件必须被改名搬走，不能留在磁盘上");
        Assert.NotNull((await service.GetCookieSnapshotAsync()).LastSavedAtUtc);
    }

    private AntiBotEvasionService CreateService(
        bool persist,
        string? file = null,
        Dictionary<string, string>? seed = null)
    {
        var config = new SessionConfig
        {
            PersistCookies = persist,
            CookieFile = file,
            SeedCookies = seed ?? new Dictionary<string, string>(),
        };

        return new AntiBotEvasionService(null, config);
    }
}
