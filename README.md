CrawlerFramework/
├── CrawlerCore/                      // 核心爬虫引擎
├── CrawlerScheduler/                 // 任务调度器
├── CrawlerDownloader/                // 下载组件
├── CrawlerParser/                    // 内容解析器
├── CrawlerStorage/                   // 存储模块
├── CrawlerMonitor/                   // 监控界面
├── CrawlerConsole/                   // 控制台应用
├── CrawlerInterFaces/                // 接口定义
├── CrawlerEntity/                    // 实体模型
└── CrawlerServiceDependencyInjection/ // 依赖注入服务

# 网络爬虫框架使用说明和功能示例

## 1. 框架概述


本爬虫框架是一个功能完整、可扩展的企业级网络爬虫解决方案，集成了多种爬虫工具的优点，提供了高性能、可靠性和易用性。

### 主要特性
- 🚀 **高性能**：异步并发处理，连接复用，内存优化，编译时正则表达式
- 🛡️ **可靠性**：完善的错误处理、重试机制、遵守robots.txt
- 🔧 **可配置**：灵活的配置系统、可插拔组件
- 📊 **监控**：Web 界面可看实时状态、错误统计与错误分布、最近 URL 与失败记录，支持启停/加种子/导出；数据全部来自当前存储后端
- 🔌 **可扩展**：模块化设计，易于扩展新功能
- 📝 **内容解析**：支持HTML、纯文本、JSON等多种内容类型，安全的HTML文档处理
- ⏱️ **域名请求节流**：基于域名的动态延迟调整，支持请求类型感知节流
- 📡 **多线程并发调度**：单进程内多 worker 并发抓取，任务 ID 全局唯一（跨节点去重尚未实现）
- 🎯 **优先级队列优化**：基于深度、内容类型、域重要性和等待时间的智能优先级计算
- 🔄 **URL归一化**：scheme 与 host 小写、查询参数排序去重、去除锚点，path 与参数值保持原样
- 📈 **动态延迟调整**：根据服务器响应自动调整延迟，防止服务器压力过大

## 2. 快速开始

### 2.1 基本爬虫使用

```csharp
// Program.cs
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using CrawlerCore;
using CrawlerServiceDependencyInjection.DependencyInjection;

class Program
{
    static async Task Main(string[] args)
    {
        // 配置依赖注入
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.AddConsole().SetMinimumLevel(LogLevel.Information));
        
        // 添加爬虫服务
        services.AddCrawlerCore()
                .AddFileSystemStorage("crawler_data")
                .AddCrawlerDownloader()
                .AddCrawlerParser()
                .AddCrawlerScheduler();

        var serviceProvider = services.BuildServiceProvider();
        var crawler = serviceProvider.GetRequiredService<CrawlerEngine>();

        // 配置爬虫
        var config = new CrawlConfiguration
        {
            MaxConcurrentTasks = 5,
            MaxDepth = 2,
            MaxPages = 100,
            RequestDelay = TimeSpan.FromMilliseconds(1000),
            AllowedDomains = new[] { "example.com" }
        };

        // 注册事件
        crawler.OnCrawlCompleted += (s, e) => 
        {
            Console.WriteLine($"Completed: {e.Result.Request.Url}");
        };

        // 启动爬虫
        await crawler.StartAsync(config);
        
        // 添加种子URL
        await crawler.AddSeedUrlsAsync(new[] 
        {
            "https://example.com",
            "https://example.com/news"
        });

        Console.WriteLine("Press any key to stop...");
        Console.ReadKey();

        await crawler.StopAsync();
    }
}
```

### 2.2 项目文件配置

```xml
<!-- CrawlerConsole.csproj -->
<Project Sdk="Microsoft.NET.Sdk">

  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net9.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>

  <ItemGroup>
    <PackageReference Include="Microsoft.Extensions.DependencyInjection" Version="9.0.0" />
    <PackageReference Include="Microsoft.Extensions.Logging.Console" Version="9.0.0" />
  </ItemGroup>

  <ItemGroup>
    <ProjectReference Include="..\CrawlerCore\CrawlerCore.csproj" />
    <ProjectReference Include="..\CrawlerDownloader\CrawlerDownloader.csproj" />
    <ProjectReference Include="..\CrawlerParser\CrawlerParser.csproj" />
    <ProjectReference Include="..\CrawlerScheduler\CrawlerScheduler.csproj" />
    <ProjectReference Include="..\CrawlerStorage\CrawlerStorage.csproj" />
  </ItemGroup>

</Project>
```

## 3. 核心配置详解

本框架提供了强大的配置系统，支持多种配置方式和动态更新：

### 配置系统特性
- **JSON配置文件**：所有配置都存储在 appsettings.json 中
- **Web配置界面**：`/Config` 可查看当前配置、校验、保存、重置与重新加载（写操作仅限本机）
- **配置验证**：实时验证配置的有效性
- **配置热重载**：支持配置文件变化自动重载
- **默认值管理**：提供合理的默认配置
- **类型安全**：强类型配置模型

### 配置使用方式
- **启动应用**：应用会自动加载 appsettings.json 配置文件
- **访问配置界面**：`http://<host>:<port>/Config`
- **修改配置**：界面上改并保存，或直接编辑 appsettings.json
- **保存配置**：界面保存会写回文件；文件被外部修改时由配置监听触发重载
- **验证配置**：`POST /api/config/validate`，或界面上点校验。请求体带 `{"draft": <配置全文>}` 校验的是**草稿**（表单项改了还没保存也能验，响应 `source: "draft"`）；不带 `draft` 时校验当前生效的配置（`source: "current"`），老调用方行为不变

### 配置文件位置
- **控制台应用**：CrawlerConsole/appsettings.json
- **Web监控应用**：CrawlerMonitor/appsettings.json

### 配置系统优势
- **无硬编码**：所有配置都来自外部文件
- **可视化配置**：用户友好的Web界面
- **即时生效**：大部分配置修改无需重启应用
- **配置验证**：避免错误的配置导致运行时错误
- **版本控制友好**：配置文件可以纳入版本控制

### 3.1 基本配置

```csharp
var config = new CrawlConfiguration
{
    // 并发控制
    MaxConcurrentTasks = 10,          // 最大并发任务数
    MaxDepth = 3,                     // 最大爬取深度
    MaxPages = 1000,                  // 最大页面数
    
    // 请求控制
    RequestDelay = TimeSpan.FromMilliseconds(500), // 请求间隔
    TimeoutSeconds = 30,              // 超时时间
    
    // 域名限制
    AllowedDomains = new[] { "example.com", "test.com" },
    BlockedPatterns = new[] { "/admin", "/login" },
    
    // 行为控制
    RespectRobotsTxt = true,          // 遵守robots.txt
    FollowRedirects = true            // 跟随重定向
};
```

### 3.2 高级配置

```csharp
var advancedConfig = new AdvancedCrawlConfiguration
{
    // 基础配置
    MaxConcurrentTasks = 10,
    MaxDepth = 3,
    MaxPages = 5000,
    
    // 性能优化
    MemoryLimitMB = 500,
    MaxQueueSize = 10000,
    EnableCompression = true,
    
    // 反爬虫功能
    EnableAntiBotDetection = true,
    RespectRobotsTxt = true,
    
    // 重试策略
    RetryPolicy = new RetryPolicy
    {
        MaxRetries = 3,
        InitialDelay = TimeSpan.FromSeconds(1),
        BackoffMultiplier = 2.0,
        MaxDelay = TimeSpan.FromMinutes(5)
    },
    
    // 代理设置
    ProxySettings = new ProxySettings
    {
        Enabled = true,
        ProxyUrls = new[] 
        { 
            "http://proxy1.example.com:8080",
            "http://proxy2.example.com:8080" 
        },
        RotationStrategy = ProxyRotationStrategy.RoundRobin
    },
    
    // 监控设置
    MonitoringSettings = new MonitoringSettings
    {
        EnableMetrics = true,
        EnableTracing = false,
        MetricsIntervalSeconds = 30
    },
    
    // 数据清洗
    DataCleaningSettings = new DataCleaningSettings
    {
        RemoveDuplicateContent = true,   // 单轮内同指纹的第二份只留元数据（minDuplicateChars 默认 256）
        RemoveScriptsAndStyles = true,
        NormalizeText = true,
        MinContentLength = 100
    },
    
    // 插件配置
    PluginsDirectory = "D:\\CustomPluginsDirectory" // 自定义插件目录（可选，默认使用应用程序目录下的Plugins文件夹）
};
```

## 4. 高级功能示例

### 4.1 使用高级配置和反爬虫功能

```csharp
// 高级爬虫示例
var services = new ServiceCollection();
services.AddLogging(builder => builder.AddConsole());

// 添加高级爬虫服务
services.AddAdvancedCrawler(config =>
{
    config.EnableAntiBotDetection = true;
    config.RespectRobotsTxt = true;
    config.RetryPolicy.MaxRetries = 5;
    config.PluginsDirectory = "D:\\CustomPluginsDirectory"; // 自定义插件目录
})
.AddCrawlerHttpClient()
.AddFileSystemStorage("advanced_crawler_data")
.AddCrawlerDownloader(useProxies: false)
.AddCrawlerParser()
.AddCrawlerScheduler();

var serviceProvider = services.BuildServiceProvider();
var crawler = serviceProvider.GetRequiredService<CrawlerEngine>();

// 使用高级配置启动
await crawler.StartAsync(advancedConfig);
```

### 4.2 域名请求节流和动态延迟调整

```csharp
// 配置域名请求节流
var services = new ServiceCollection();
services.AddLogging(builder => builder.AddConsole());

// 添加带有域名节流功能的爬虫服务
services.AddCrawlerCore()
    .AddFileSystemStorage("throttled_crawler_data")
    .AddCrawlerDownloader()
    .AddCrawlerParser()
    .AddCrawlerScheduler();

var serviceProvider = services.BuildServiceProvider();
var crawler = serviceProvider.GetRequiredService<CrawlerEngine>();
var delayManager = serviceProvider.GetRequiredService<IDomainDelayManager>();

// 域名延迟由 IDomainDelayManager（默认实现 SimpleDomainDelayManager）统一管理，
// 可通过 SetDelay / IncreaseDelay / DecreaseDelay 在运行时调整：

// 手动调整特定域名的延迟
delayManager.SetDelay("example.com", TimeSpan.FromSeconds(3));
delayManager.SetDelay("example.com", "pdf", TimeSpan.FromSeconds(5));

// 启动爬虫
await crawler.StartAsync(config);
```

限速发生在**出队后、发请求前**，不是只在入队时判断一次：

- `Basic.requestDelay`（默认 500ms）＝ 同一域名两次请求的最小间隔；
- `Basic.perDomainMaxConcurrency`（默认 2）＝ 同一域名同时在飞的请求数上限；
- 被挡下的 URL 不会丢，按剩余冷却时间投回延后队列，冷却结束自动再试；
- `Basic.maxConcurrentTasks` 只是全局工作线程数，不再等价于同域并发。

```json
"Basic": {
  "maxConcurrentTasks": 10,
  "perDomainMaxConcurrency": 2,
  "requestDelay": "00:00:00.5000000",
  "conditionalRequests": true
}
```

`Basic.conditionalRequests`（默认 `true`）＝ 重抓时先问服务端"变了吗"，304 就跳过整条链路，见 7.11。

两个值都支持配置热更新：`crawlerConfig` 文件变更后，下一次出队即按新值执行。

```csharp
// 配置URL归一化和优先级队列
var services = new ServiceCollection();
services.AddLogging(builder => builder.AddConsole());

// 添加带优化功能的爬虫服务
services.AddAdvancedCrawler(config =>
{
    config.RespectRobotsTxt = true;
})
.AddCrawlerHttpClient()
.AddFileSystemStorage("optimized_crawler_data")
.AddCrawlerDownloader()
.AddCrawlerParser()
.AddCrawlerScheduler();

// URL 归一化与优先级由 PriorityScheduler 内置实现，无需额外开关：
// - 归一化：scheme/host 小写、查询参数排序去重、去锚点、去默认端口
// - 优先级：基础优先级 − 深度惩罚 + URL 模式加成 + 域名性能修正 + 等待时间补偿
// 优先级调整参数当前为内置策略常量，如需按站点定制可继承 PriorityScheduler 覆盖 CalculatePriority

var serviceProvider = services.BuildServiceProvider();
var crawler = serviceProvider.GetRequiredService<CrawlerEngine>();

// 启动爬虫
await crawler.StartAsync(config);
```

### 4.4 多 worker 并发与任务 ID

```csharp
// 单进程内多 worker 并发抓取
var services = new ServiceCollection();
services.AddLogging(builder => builder.AddConsole());

services.AddAdvancedCrawler(config =>
{
    config.MaxConcurrentTasks = 10; // worker 数量
})
.AddCrawlerHttpClient()
.AddFileSystemStorage("concurrent_crawler_data")
.AddCrawlerDownloader()
.AddCrawlerParser()
.AddCrawlerScheduler();

var serviceProvider = services.BuildServiceProvider();
var crawler = serviceProvider.GetRequiredService<CrawlerEngine>();

// 启动爬虫
await crawler.StartAsync(config);
```

> 说明：当前版本为**单进程多 worker** 调度，任务 ID 由 `task_{机器名}_` 前缀 + 域名 + 时间戳 + 计数器组成，可保证单机内唯一。
> 跨节点去重（分布式共享队列 / 全局去重表）尚未实现，多节点同时抓同一批 URL 仍会重复处理。

### 4.5 代理和User-Agent轮换

```csharp
// 配置代理和User-Agent轮换
var proxyConfig = new AdvancedCrawlConfiguration
{
    MaxConcurrentTasks = 5,
    ProxySettings = new ProxySettings
    {
        Enabled = true,
        ProxyUrls = new[] 
        {
            "proxy.example.com:8080",
            "proxy2.example.com:8080:user:pass" // 带认证的代理
        }
    }
};

// 自定义User-Agent
var downloader = new AdvancedDownloader(
    logger: logger,
    config: proxyConfig,
    proxyManager: new ProxyManager()
);

// 添加自定义User-Agent
var userAgentService = new RotatingUserAgentService();
userAgentService.AddUserAgent("MyCustomBot/1.0 (+http://mybot.com)");
```

### 4.6 数据导出功能

**注**：数据导出已可用，支持 JSON / CSV / Excel，按扩展名选 `JsonExporter` / `CsvExporter` / `ExcelExporter`；监控站通过 `POST /api/Export/urls` 下载，也可以直接调服务：

```csharp
// 直接调导出服务
var service = new DataExportService();
var results = await storage.GetByDomainAsync("example.com", 1000);
await service.ExportAsync(results, "out/example.xlsx");   // .json / .csv / .xlsx 由扩展名决定

// 走 HTTP（domain 留空则导出最近记录）
// POST /api/Export/urls?format=csv&limit=1000
```

### 4.7 监控和健康检查

```csharp
// 监控示例
crawler.OnStatusChanged += (s, e) =>
{
    Console.WriteLine($"[{DateTime.Now}] Status: {e.PreviousStatus} -> {e.CurrentStatus}");
    Console.WriteLine($"Message: {e.Message}");
};

crawler.OnUrlDiscovered += (s, e) =>
{
    Console.WriteLine($"Discovered: {e.DiscoveredUrl} (Depth: {e.Depth})");
};

crawler.OnCrawlCompleted += (s, e) =>
{
    var result = e.Result;
    Console.WriteLine($"Completed: {result.Request.Url} " +
                     $"(Status: {result.DownloadResult.StatusCode}, " +
                     $"Time: {result.DownloadResult.DownloadTimeMs}ms)");
};

crawler.OnCrawlError += (s, e) =>
{
    Console.WriteLine($"Error: {e.Request.Url}");
    Console.WriteLine($"Exception: {e.Exception.Message}");
};

// 获取统计信息
var statistics = await crawler.GetStatisticsAsync();
Console.WriteLine($"Total URLs: {statistics.TotalUrlsProcessed}");
Console.WriteLine($"Success Rate: {(double)statistics.SuccessCount / statistics.TotalUrlsProcessed:P2}");
```

### 4.8 断点续爬（URL 状态快照）

调度器默认只在内存里记录 URL 状态，进程重启后已抓过的页面会重新入队。给 `StateFilePath` 一个路径即可落盘：

```csharp
services.AddCrawlerScheduler("crawler-state.json");
```

或手工构造：

```csharp
var scheduler = new PriorityScheduler(urlFilter, delayManager, logger)
{
    StateFilePath = "crawler-state.json",
};
await scheduler.InitializeAsync();   // 启动时回填已完成/已失败记录
```

行为说明：

- 只保存 `Done` 与 `Failed` 两种终态，排队中和执行中的 URL 不保留，重启后由种子地址或链接发现重新入队；
- 每完成 200 个 URL 落一次快照，`ShutdownAsync` 再补一次全量，避免逐条写盘；
- 写入用临时文件加 `File.Move` 替换，进程被杀不会留下半个 JSON；
- 快照损坏或版本不符时按"没有历史"处理，只打日志，不影响启动。

## 5. API参考文档

### 5.1 CrawlerEngine - 核心爬虫引擎

CrawlerEngine是整个爬虫框架的核心组件，负责协调和管理爬取任务的执行流程。

#### 构造函数
```csharp
public CrawlerEngine(
    IScheduler scheduler,
    IDownloader downloader,
    IParser parser,
    IStorageProvider storage,
    ILogger<CrawlerEngine> logger,
    IMetadataStore? metadataStore = null,
    AntiBotDetectionService? antiBotService = null,
    AdaptiveRetryStrategy? retryStrategy = null,
    RobotsTxtParser? robotsTxtParser = null,
    CrawlerMetrics? metrics = null,
    IPluginLoader? pluginLoader = null,
    bool enableAutoStop = true,
    TimeSpan? autoStopTimeout = null)
```

**参数说明：**
- `scheduler`: 任务调度器，负责管理爬取请求队列和优先级
- `downloader`: 下载器，负责从网络获取网页内容
- `parser`: 解析器，负责解析下载的内容并提取信息
- `storage`: 存储提供器，负责存储爬取结果和元数据
- `logger`: 日志记录器，用于记录运行时信息和错误
- `metadataStore`: 元数据存储，用于存储爬取任务的元数据（可选）
- `antiBotService`: 反机器人服务，用于检测和应对反爬机制（可选）
- `retryStrategy`: 重试策略，用于处理下载失败的情况（可选）
- `robotsTxtParser`: Robots.txt解析器，用于遵守网站的爬取规则（可选）
- `metrics`: 指标服务，用于收集和报告爬取性能数据（可选）
- `pluginLoader`: 插件加载器，用于加载和管理爬虫插件（可选）
- `enableAutoStop`: 是否启用自动停止功能（默认：true）
- `autoStopTimeout`: 空闲多久自动停止（默认：30秒）。**空闲 = 队列为空且没有在途页面**：还在下载/渲染的那一页不算空闲，否则最后一个页面会被自己的停机逻辑取消

#### 核心方法

**启动爬虫**
```csharp
// 使用并发任务数启动
public Task StartAsync(int workerCount = 5, string? jobId = null)

// 使用高级配置启动
public Task StartAsync(AdvancedCrawlConfiguration config, string? jobId = null)
```

**停止爬虫**
```csharp
public Task StopAsync(bool saveState = true)
```

**暂停和恢复爬虫**
```csharp
public Task PauseAsync()
public Task ResumeAsync()
```

**添加种子URL**
```csharp
public Task AddSeedUrlsAsync(IEnumerable<string> urls)
```

**获取统计信息**
```csharp
public Task<Dictionary<string, object>> GetStatisticsAsync()
public Task<CrawlState> GetCurrentCrawlStateAsync()
```

#### 事件
- `OnCrawlCompleted`: 爬取完成事件
- `OnCrawlError`: 爬取错误事件
- `OnUrlDiscovered`: URL发现事件
- `OnStatusChanged`: 爬虫状态改变事件

### 5.2 PriorityScheduler - 优先级调度器

PriorityScheduler负责管理爬取请求的队列和优先级，并支持域名请求节流功能。

#### 构造函数
```csharp
public PriorityScheduler(
    IUrlFilter urlFilter,
    IDomainDelayManager delayManager,
    ILogger<PriorityScheduler> logger)
```

**参数说明：**
- `urlFilter`: URL过滤器，用于判断是否允许处理特定URL
- `delayManager`: 域名延迟管理器，用于控制对同一域名的请求频率
- `logger`: 日志记录器，用于记录运行时信息和错误

#### 核心方法

**添加URL到队列**
```csharp
public Task<bool> AddUrlAsync(CrawlRequest request)
public Task<int> AddUrlsAsync(IEnumerable<CrawlRequest> requests)
```

**获取下一个待处理URL**
```csharp
public async Task<CrawlRequest?> GetNextAsync()
```

**记录域名性能数据**
```csharp
public void RecordDomainPerformance(string domain, long downloadTimeMs, bool isSuccess)
```

#### 优先级计算逻辑

PriorityScheduler使用多维度因素计算URL优先级：
1. **基础优先级**：由请求本身提供的优先级值
2. **深度调整**：深度越大，优先级越低（每增加1层深度降低10优先级）
3. **URL模式**：特定内容类型（如文章、PDF）获得更高优先级
4. **域名重要性**：高优先级域名获得额外15优先级
5. **域名性能**：
   - 下载速度越快，优先级越高
   - 错误率越高，优先级越低
   - 连续错误的域名进一步降低优先级
6. **队列等待时间**：避免饥饿，长时间等待的请求优先级会逐渐提高

## 6. 存储和数据处理

### 6.1 文件系统存储

```csharp
// 文件系统存储配置
var fileStorage = new FileSystemStorage("crawler_data", logger);
await fileStorage.InitializeAsync();

// 基本操作
await fileStorage.SaveAsync(crawlResult);
var results = await fileStorage.GetByDomainAsync("example.com");
var specificResult = await fileStorage.GetByUrlAsync("https://example.com/page1");

// 统计和备份
var stats = await fileStorage.GetStatisticsAsync();   // 以磁盘记录为准重算，条数/成功失败/域名分布都是真实值
await fileStorage.BackupAsync("backup.zip");

// 清理数据
await fileStorage.ClearAllAsync();
```

**写入语义：恢复不会读到半截记录。** 内容记录、URL 状态、爬取状态、统计四处都走"同目录临时文件 + 改名覆盖"：正式文件名下的内容永远是某一版的完整结果，进程被杀最多留下一个 `.tmp`，`InitializeAsync` 启动时扫一遍 `content/`、`metadata/` 并删掉（跳过目录联接）。实测同一段写入循环被强杀：直写留下 8388610 字节却解析失败的 JSON，原子写留下的正式文件 27.9MB 完整可解析、残留一个同尺寸 `.tmp`。

代价是单条写入变慢（本机 20KB 记录 200 次：直写 14.96ms/条，原子写 23.67ms/条；批量保存 4 路并发，折算每页约 2ms）。**没有做 fsync**：加上它单条要 87.45ms，而它只多挡住"整机断电"，断电留下的 0 字节文件会被引用集闸判成读失败并拒绝回收 blob。没有"关闭原子写"的配置项。

`metadata/statistics.json` 与 `GetStatisticsAsync()` 不是一回事：前者是引擎运行期写的**本轮快照**（`TotalUrlsProcessed` = 本轮处理条数），后者按磁盘记录重算。历史版本让 `GetStatisticsAsync()` 优先返回快照，库里 2 条记录而本轮只跑 1 条时会返回 1；现在只认磁盘。需要"这一轮跑了多少"就读快照文件或爬取状态，需要"库里一共多少"就调 `GetStatisticsAsync()` / `GetTotalCountAsync()`。

### 6.2 SQLite存储

```csharp
// SQLite存储配置
var sqliteStorage = new SQLiteStorage("crawler.db", logger);
await sqliteStorage.InitializeAsync();

// 高级查询
var recentResults = await sqliteStorage.GetByDomainAsync("example.com", 50);
var urlState = await sqliteStorage.GetUrlStateAsync("https://example.com");

// 数据库维护
await sqliteStorage.BackupAsync("crawler_backup.db");
var dbStats = await sqliteStorage.GetStatisticsAsync();
```

## 7. 自定义扩展

### 7.1 自定义内容提取器

```csharp
// 自定义提取器示例
public class ProductExtractor : IContentExtractor
{
    public string Name => "ProductExtractor";

    public Task<ExtractionResult> ExtractAsync(HtmlDocument htmlDocument, DownloadResult downloadResult)
    {
        var result = new ExtractionResult();
        
        // 提取产品信息
        var productNodes = htmlDocument.DocumentNode.SelectNodes("//div[@class='product']");
        if (productNodes != null)
        {
            var products = new List<object>();
            foreach (var node in productNodes)
            {
                var product = new
                {
                    Name = node.SelectSingleNode(".//h3")?.InnerText.Trim(),
                    Price = node.SelectSingleNode(".//span[@class='price']")?.InnerText.Trim(),
                    Description = node.SelectSingleNode(".//p[@class='description']")?.InnerText.Trim()
                };
                products.Add(product);
            }
            result.Data["Products"] = products;
        }

        // 提取分页链接
        var paginationNodes = htmlDocument.DocumentNode.SelectNodes("//a[@class='page-link']");
        if (paginationNodes != null)
        {
            foreach (var node in paginationNodes)
            {
                var href = node.GetAttributeValue("href", "");
                if (!string.IsNullOrEmpty(href))
                {
                    var absoluteUrl = new Uri(new Uri(downloadResult.Url), href).ToString();
                    result.Links.Add(absoluteUrl);
                }
            }
        }

        return Task.FromResult(result);
    }
}

// 注册自定义提取器
services.AddSingleton<IContentExtractor, ProductExtractor>();
```

### 7.2 高级解析器特性

AdvancedParser支持多种内容类型的解析处理：

#### 支持的内容类型
- **HTML**: 完整的HTML文档解析和内容提取
- **纯文本**: 直接提取文本内容，无需HTML解析
- **JSON**: 专门处理JSON数据格式
- **其他类型**: 作为原始数据保存

#### 性能优化
- **编译时正则表达式**: 使用`GeneratedRegexAttribute`在编译时生成正则表达式，提高性能
- **安全的文档处理**: 创建HTML文档副本进行操作，避免修改原始文档状态
- **智能文本清理**: 自动移除多余空白字符，提供整洁的文本内容

#### 使用示例
```csharp
// 解析器会自动根据Content-Type处理不同内容
var parseResult = await parser.ParseAsync(downloadResult);

// 对于HTML内容
string htmlTitle = parseResult.Title; // 页面标题
string htmlContent = parseResult.TextContent; // 清理后的文本内容

// 对于纯文本内容
string plainText = parseResult.TextContent; // 直接提取的文本

// 对于JSON内容
string jsonData = parseResult.ExtractedData["json"] as string; // JSON数据
```

**注**：AI辅助解析功能目前处于计划阶段，尚未实现。

### 运行时数据目录

文件系统存储、SQLite 数据库的默认位置不再是当前工作目录下的 `crawler_data`，而是：

- Windows：`%LOCALAPPDATA%\CrawlerFramework\`
- Linux / macOS：`~/.local/share/CrawlerFramework/`（由 `Environment.SpecialFolder.LocalApplicationData` 决定）

原因是相对路径的默认值会让"在仓库目录里跑一次"直接产生一堆运行时状态文件，历史上这些文件曾被 git 跟踪。需要固定到别处时用环境变量覆盖，无需改代码：

```bash
setx CRAWLER_DATA_DIR "D:\crawler-data"
```

`CrawlerDefaults.DataDirectory` / `SqliteDatabasePath` / `FileSystemDirectory` 可直接在代码里引用；显式传入路径的调用（如 `AddFileSystemStorage("my_dir")`）不受影响。

目录里可能出现形如 `ok.json.12345.c993a21c….tmp` 的文件：这是原子写的中转件（进程号 + GUID + `.tmp`），写完就改名为正式文件。进程被强杀时它会留下，下次 `InitializeAsync` 自动清掉，不用手工处理。

### 正文内容的落盘规则（blobs）

大文件和二进制内容不再整包进数据库，而是落到数据目录下的 `blobs/`，库里只保存相对路径。

文本页的前两行只在 `crawlerConfig:Downloads:includeRawData=true` 时成立。**默认是 false**：只保留解码后的 `Content`，不写 `RawData`，也不额外写一份 blobs（同一段文本没必要存两份）。需要按原始字节重新解码或留抓取证据时再打开。

| 情况 | 处理 |
|---|---|
| 文本类，`includeRawData=false`（默认） | 只留 `Content`，`RawData` 为空、`ContentFile` 为空，不写 blobs |
| 文本类，≤ `MaxInlineBytes`（默认 1MB） | 留在内存，`DownloadResult.RawData` 有值 |
| 文本类，1MB ～ `MaxContentBytes`（默认 8MB） | 字节落盘，`Content` 照常交给解析器，`ContentFile` 指向文件 |
| 文本类 > `MaxContentBytes` | 读到上限即停，`IsTruncated = true` |
| 二进制（图片/PDF/压缩包等） | 流式落盘，不占内存；支持 `Range` 断点续传 |
| 任意类型 > `MaxFileBytes`（默认 64MB） | 二进制直接按 413 失败并丢弃分片；文本类退化为按上限截断 |

`MaxFileBytes` 挡的是"内容合法但大到没意义"的响应（视频、镜像、超大压缩包）。它不重试：同样的 URL 再下一次还是那么大。服务端给了 `Content-Length` 就连接收都不接，直接判 413；没有长度的流式响应边写边数，越界立刻删分片——否则下次续传会从同一个超限位置继续，永远失败。

文件按内容 SHA-256 命名（`blobs/ab/abcdef….bin`），相同内容只写一次；未下完的分片在 `blobs/.partial/`，下次请求自动带 `Range` + `If-Range` 续传。读取时用 `ContentBlobStore.ReadAllBytesAsync(relativePath)`，这个类同时校验路径不会越出 `blobs/` 根目录。

MySQL / SQLite 新增了 `ContentFile`、`ContentSha256`、`ContentLength`、`IsTruncated` 四列，初始化时会自动给旧库补列，不需要手工迁移。文件后端的结果 JSON 里也补了 `isSuccess` 与 `errorMessage`——此前不落盘，读回来成功记录会被当成失败统计。

`ContentSha256` 与"存不存原始字节"无关：文本页抓完就对读到的字节算一次 SHA-256（无头兜底对渲染后的 HTML 按 UTF-8 算），所以关掉 `includeRawData` 也照样有指纹。`IsTruncated=true` 时它只覆盖前 `maxContentBytes`，是记录级指纹而非远端资源指纹；同一页面走直连和走渲染兜底得到的值不同，不要跨路径比对。导出 Markdown 时每条记录会带一行 `内容 SHA256`。

去重（`crawlerConfig:DataProcessing:RemoveDuplicateContent`，默认 true）在解析完成、落库之前完成：同一轮抓取里第二次出现的 `ContentSha256` 不再重复保存正文，`Content`/`RawData`/`ContentFile`/`TextContent` 清空，`ExtractedData["duplicateOf"]` 写首份 URL，记录本身（URL、状态码、标题、长度、指纹）全部保留。两条门槛防止误杀：没有 `ContentSha256` 的不参与，`Content` 少于该站点生效的 `minDuplicateChars`（默认 256）字符的不参与——错误页和跳转页天然同构，不加下限会互相抵消把正文全清掉。只有 `Content` 被复制进 JSON 的记录才去重，正文只存在于 blobs 的二进制不动。指纹表在每次 `/start` 时清空，**不跨运行去重**。

默认所有站点共用一张指纹表（`dedupScope: "global"`）。同步转载、多语言镜像、共用模板的站点之间会互相"吃掉"正文，这种情况改成按站点分表，或用 `dedupHostRules` 单独给某站换参数：

```json
"DataProcessing": {
  "removeDuplicateContent": true,
  "minDuplicateChars": 256,
  "dedupScope": "host",
  "dedupHostRules": [
    { "host": "news.example.com", "minDuplicateChars": 2000 },
    { "host": "*.example.com", "scope": "global" },
    { "host": "skip.test", "enabled": false }
  ]
}
```

规则按列表顺序匹配，第一条命中生效；未填的字段继承全局值。`host` 写 `example.com` 或 `*.example.com` 都同时匹配根域与子域，没法只要根域。`scope` / 枚举值写错不会拦启动，而是在启动时打一条警告并按 `global` 处理——别指望拼错还能生效，也别担心它把整轮抓取搞挂。

有个反直觉的地方：`enabled: false` 的站点**既不参与判定、也不进指纹表**，所以它不会让后面的站点被判重复。想"某站内容不参与、但也不要影响别人"，这就是当前行为，无需额外配置。

运行态可以直接看哪个站点吃掉了多少条：`GET /api/Monitor/status` 返回 `dedup: { total, fingerprints, byGroup }`。`byGroup` 的键在 `global` 范围下固定是 `*`，`host` 范围下是主机名；这些计数随 `/start` 归零，不属于存储统计，不要在 `/statistics` 里找。

判重命中且有站点规则参与时，记录里额外写 `ExtractedData["duplicateRule"]`（命中的 `host`），用于回溯"是哪条规则把它清掉的"。

**注意**：删记录不会删 blob 文件（内容寻址下同一个文件可能被多条记录引用）。需要清理时用 `blob-gc` 按"库里已无引用的路径"离线删除，不要按单条记录删。

两种回收：`blobs/.partial/` 里超过 24 小时没动的分片会在 `InitializeAsync` 时自动删除（`PartialRetention` 可调）；正式 blob 由下面的 `blob-gc` 按引用回收。

```bash
# 先看会删多少，不落刀
CrawlerConsole blob-gc --dry-run

# 确认无误后执行（存储后端沿用 CRAWLER_STORAGE 等环境变量）
CrawlerConsole blob-gc
```

`blob-gc` 会向当前存储后端要一份"被记录引用过的 `ContentFile` 集合"（MySQL/SQLite 走 `SELECT DISTINCT`，Mongo 只投影 `downloadResult.contentFile`，文件后端读每条结果 JSON），和磁盘上的 blob 做差集，只删差集里的文件，并顺手清掉空的分片目录。

安全阀，判据是"引用集可不可信"，两种不可信都会拦：

1. **一条引用都没读到**（连错了库、选错了后端、`fileSystemPath` 写错）。这种情况很好识别，也最容易想到。
2. **有记录读不出来**。文件后端逐条读结果 JSON，坏文件（权限、半写、编码坏了）会被跳过；如果拿这份残缺集合做差集，被跳过那条记录引用的 blob 就会被当成孤儿删掉——记录坏了不代表文件没用，恰恰相反，它可能是唯一还在引用那个文件的人。

命中任一条，命令中止并返回退出码 2，不会动任何文件；输出里会写明"引用集扫描 N 条（读失败 M）"并点名坏文件。确认要在这种状态下继续，才加 `--force`。`--storage <name>` 和 `--blob-dir <path>` 可临时覆盖后端与目录。GC 只应在本进程没有爬取任务时执行。

SQL 后端（SQLite/MySQL/Mongo）不存在"读到一半"：一条查询失败会整体抛错，因此也不报告扫描条数（结果里是"后端不报告"而不是 0）。

Monitor 里也有同一个动作的 HTTP 入口，而且和 RawData 清理合成了一条命令，适合维护窗口里一把做完：

```bash
# 先看两边各会动多少（默认 dryRun=true）
curl -X POST "http://127.0.0.1:5219/api/Monitor/maintenance/cleanup?target=all&days=30&max=5000"

# 确认后真删；rawData 段清 RawData，blobs 段删孤儿内容块
curl -X POST "http://127.0.0.1:5219/api/Monitor/maintenance/cleanup?target=all&days=30&max=5000&dryRun=false"
```

`target` 可取 `all` / `rawdata` / `blobs`，返回体按 `rawData`、`blobs` 分节，某一段失败不影响另一段。运行中这个端点和其他清理端点一样返回 `409`。

`rawData` 段除了数量（`scanned` / `eligible` / `selected` / `cleared` / `estimatedBytesFreed`）还会回显 `affectedUrls`——**本次（或 dry-run 预计）动到的地址，最多 20 条**，按清理顺序排列。清空 RawData 不可逆，光有"清了 5000 条"没法核对，需要能看见具体对象：

```json
{ "dryRun": false, "scanned": 3, "eligible": 2, "cleared": 2, "remaining": 0,
  "affectedUrls": ["https://example.com/old-a", "https://example.com/old-b"],
  "affectedUrlsTruncated": false }
```

- `affectedUrlsTruncated=true` 表示明细被截断（`Cleared`/`Selected` 大于 20 条），总数仍看 `cleared`。
- 明细为空是正常结果——要么没有符合条件的记录，要么刚刚清过；不需要额外参数就能自证。
- 文件后端与 SQLite/MySQL 都实现；MongoDB 不支持 `IRawDataMaintenance`，该段返回 `supported:false`。
- 清空后读回记录时 `DownloadResult.RawData` 是**空数组而非 `null`**（序列化跳过 null 字段，反序列化把缺失的 `byte[]` 补成空数组），判"已清空"请用 `is null or { Length: 0 }`。

**积压也看得见：`remaining`。** 单轮受 `max` 截断是一轮清不完的唯一原因（默认 5000 条/轮），但旧日志只写"清理 5000 条（符合条件 100000，选中 5000）"，要人自己相减才知道欠 95000 条、按 24h 一轮要 19 天——也就是说"保留 30 天"在这种场景下其实从未生效，而代码一声不响。现在结果直接带 `remaining`：

```json
{ "dryRun": true, "scanned": 13, "eligible": 7, "selected": 5, "cleared": 0, "remaining": 7 }
```

- `remaining = max(0, eligible - cleared)`，不再多查一次库：两者同条件同批，差值精确；清理期间爬虫忙碌直接 `409`，不会有新写入把这个差值搅乱。
- `dryRun=true` 时 `cleared=0`，因此 `remaining` 等于 `eligible`（"这些全都还在"），这不是特例而是同一个公式。
- `remaining > 0` 时 `RawDataCleanupHostedService` 打警告并分两支：设了上限 → "落后 N 条，本轮被上限 M 截断，按当前间隔约需再跑 R 轮（约 D 天）"，并提示把 `crawlerConfig:Storage:RawDataCleanup:MaxRecords` 调大（`<= 0` 表示不限）或缩短 `IntervalHours`；没设上限 → 剩余多半是**失败条目**（坏文件、锁冲突），不会把人往"调大上限"上引。
- **不做"多轮追赶循环"**：每轮都要全量重扫，成本随轮数线性翻倍。2000 条记录实测：`max=0` 一次跑完 35.8s；`max=5` 跑 40 轮（只清 200 条）55.0s，外推 400 轮约 550s、扫描量 400 倍。想快就调大上限，别指望循环。

**两个 SQL 后端用真库验过（不是只有单测）。** 同一份夹具（13 条：10 条 30 天前的带 `RawData`、1 条老但无 `RawData`、2 条新的；索引 12 条）在 SQLite 与 MySQL 8.0 上跑出完全一致的读数：

| 调用 | `scanned` | `eligible` | `selected` | `cleared` | `remaining` | `estimatedBytesFreed` | `affectedUrls` |
|---|---|---|---|---|---|---|---|
| `days=30&max=3&dryRun=false` | 13 | 10 | 3 | 3 | 7 | 600 | 3 条，正好是最旧的 old01/02/03 |
| 紧接着 `days=30&max=3&dryRun=true` | 13 | 7 | 3 | 0 | 7 | 1500 | 3 条（old04/05/06） |

再灌 25 条（MySQL 合计 38 条 / `eligible=32`；SQLite 因前一轮已清 5 条，`eligible=30`）验证截断与兜底：

| 调用 | `selected` | `cleared` | `remaining` | `affectedUrls` | `affectedUrlsTruncated` |
|---|---|---|---|---|---|
| MySQL `max=30&dryRun=true` | 30 | 0 | 32 | 20 条（bulk01…bulk20） | `true` |
| MySQL `max=0&dryRun=false` | 32 | 32 | 0 | 20 条 | `true` |
| SQLite `max=30&dryRun=true` | 30 | 0 | 30 | 20 条（bulk01…bulk20） | `true` |
| SQLite `max=0&dryRun=false` | 30 | 30 | 0 | 20 条 | `true` |

`max=0` 收尾后两个库里都只剩那 2 条新记录的 `RawData`（38 条记录 / 2 条非空），`remaining=0` 与"真的清完了"对得上；明细恒定不超过 20 条，`Truncated` 如实为 `true`。

`blobs` 段自带"引用集不可信"保护：**为空**（换过后端、记录已清空）或**残缺**（有记录读不出来）都会返回错误和提示，默认不删任何文件。响应里带 `reason`（`Empty` / `PartialRead`）、`recordsScanned`、`recordsUnreadable`，残缺时还有 `unreadableErrors` 点名坏文件；`dryRun=true` 不拦，只把这些数字回显出来（`referenceSetComplete=false`）。

**`recordsScanned = -1` 表示"后端不报告"，不是"扫了 0 条"。** SQL 后端（SQLite / MySQL）用一条 `SELECT DISTINCT ContentFile …` 直接取全集，拿不到"逐条读了多少条记录"这个数字，于是统一写 `-1`。它紧挨着 `referenceSetComplete`（后者决定要不要拒绝删孤儿块），把它读成"一条都没扫到"，正好会得出"库是空的、可以删干净"的相反结论，所以两个出口各自带上解释：

```json
{ "dryRun": true, "recordsScanned": -1, "recordsScannedReported": false,
  "recordsScannedNote": "recordsScanned=-1 表示该后端不报告扫描条数（SQL 后端用一条查询取全集），不是“扫了 0 条”；引用集是否可信用 referenceSetComplete / recordsUnreadable 判断，不要用这个数字。",
  "recordsUnreadable": 0, "referenceSetComplete": true }
```

文件后端会给出真实条数（空库时就是 `0`，此时 `recordsScannedReported=true`、`recordsScannedNote=null`）；完整性永远看 `referenceSetComplete` / `recordsUnreadable`。

要越过这层保护（换过后端、记录已清空后想彻底清盘，或明知有坏记录仍要删）时需要走**两步确认**，`allowEmptyReferenceSet=true` 单独带上是删不掉的：

```bash
# 第一步：不带 confirmToken 调用，返回 428 + 一次性令牌（5 分钟有效），不会删任何东西
curl -X POST "http://127.0.0.1:5219/api/Monitor/maintenance/cleanup?target=blobs&dryRun=false&allowEmptyReferenceSet=true"
# {"confirmationRequired":true,"confirmToken":"55c0e670…","expiresInSeconds":300,
#  "scope":"maintenance:cleanup:blobs:days=30:max=5000:allowEmpty=true",...}

# 第二步：同样的参数，带上令牌，才真正执行
curl -X POST "http://127.0.0.1:5219/api/Monitor/maintenance/cleanup?target=blobs&dryRun=false&allowEmptyReferenceSet=true&confirmToken=55c0e670…"
```

**这条规则覆盖三个破坏性入口，不只 `allowEmptyReferenceSet`**：只要 `dryRun=false`，`raw-data/cleanup`、`api-responses/prune`、`maintenance/cleanup` 都要先换令牌。以前只有最危险的那个开关要令牌，同一个脚本里相邻两个调用一个两步、一个一步，反而让人以为后者也受保护。

| 入口 | 令牌 scope 形如 |
|---|---|
| `POST /api/Monitor/raw-data/cleanup?days=30&max=5000&dryRun=false` | `raw-data:cleanup:days=30:max=5000` |
| `POST /api/Monitor/api-responses/prune?days=30&max=5000&dryRun=false` | `api-index:prune:days=30:max=5000` |
| `POST /api/Monitor/maintenance/cleanup?target=all&days=30&max=5000&dryRun=false` | `maintenance:cleanup:all:days=30:max=5000:allowEmpty=false` |

令牌四个约束：**一次性**（用过即废，重放返回 400）、**绑对象与规模**（换 target、改 `days`、改 `max` 都返回 400，且该令牌同时作废——不然一张 30 天/5000 条的令牌就能授权 10 年/不限量）、**5 分钟过期**、**只存在进程内存**（重启全失效）。`days<1` 统一按 30、`max<=0` 统一按"不限"归一，同一件事不会因写法不同而要两遍令牌。`dryRun=true` 一律免令牌——它不改数据。旧的 `POST /api/Monitor/raw-data/cleanup` 与 `blob-gc` 命令都还在，但前者现在同样受这条规则约束。

正文读取带**空闲超时**（`Timeout`，默认 30 秒无新字节即失败并保留分片）。`ResponseHeadersRead` 模式下 `HttpClient.Timeout` 只约束到响应头，卡住的正文靠这个机制兜底，否则连接会一直占着并发名额。

示例程序 `CrawlerConsole` 还读取以下环境变量：

| 变量 | 作用 |
| --- | --- |
| `CRAWLER_STORAGE` | 存储后端：`FileSystem`（默认）/ `SQLite` / `MySQL` / `MongoDB` |
| `CRAWLER_MYSQL_CONN` | MySQL 连接串；`CRAWLER_STORAGE=MySQL` 时必填，缺省会打印警告并回退到文件存储 |
| `CRAWLER_SQLITE_PATH` | SQLite 文件路径，默认数据目录下的 `crawler_data.db` |
| `CRAWLER_MONGO_URL` | MongoDB 连接串，默认 `mongodb://localhost:27017` |
| `CRAWLER_FS_PATH` | 文件存储根目录，默认数据目录下的 `crawler_data` |

### 敏感配置加密

配置文件中的代理地址等敏感字段由 `AesSecurityService` 加密保存。自本版本起**不再内置默认密钥**，启用加密前必须提供密钥，否则首次加解密会抛出 `InvalidOperationException`：

```bash
# 通过环境变量提供（推荐）
setx CRAWLER_AES_KEY "your-strong-key-at-least-16-chars"
```

或在代码中显式传入：

```csharp
var security = new AesSecurityService(logger, encryptionKey: "your-strong-key");
```

密钥经 PBKDF2（SHA256，10 万次迭代）派生为 256 位 Key 与 128 位 IV；更换密钥后旧密文将无法解密，需重新保存配置。

### 7.3 自定义下载器

```csharp
// 自定义下载器示例
public class CustomDownloader : IDownloader
{
    private readonly ILogger<CustomDownloader> _logger;
    private readonly HttpClient _httpClient;

    public int ConcurrentRequests { get; set; } = 5;
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    public CustomDownloader(ILogger<CustomDownloader> logger, HttpClient httpClient)
    {
        _logger = logger;
        _httpClient = httpClient;
    }

    public async Task<DownloadResult> DownloadAsync(CrawlRequest request)
    {
        try
        {
            // 自定义请求逻辑
            var httpRequest = new HttpRequestMessage(HttpMethod.Get, request.Url);
            httpRequest.Headers.Add("Custom-Header", "CustomValue");
            
            var response = await _httpClient.SendAsync(httpRequest);
            var content = await response.Content.ReadAsStringAsync();

            return new DownloadResult
            {
                Url = request.Url,
                Content = content,
                StatusCode = (int)response.StatusCode,
                IsSuccess = response.IsSuccessStatusCode
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Download failed for {Url}", request.Url);
            return new DownloadResult
            {
                Url = request.Url,
                IsSuccess = false,
                ErrorMessage = ex.Message
            };
        }
    }

    public Task InitializeAsync() => Task.CompletedTask;
    public Task ShutdownAsync() => Task.CompletedTask;
}
```

#### 响应体编码：只解 gzip / deflate / br，解不了就显式报错

内置 `AdvancedDownloader` 会声明 `Accept-Encoding: gzip, deflate, br`，并按响应的 `Content-Encoding` 反向解压（`Content-Encoding: gzip, br` 表示先 gzip 后 br，解码要倒着来）。三条规则值得记住：

- **协商不等于现实**。真实站点/中间层会无视你声明的编码直接回 `Content-Encoding: br`：实测 `example.com` 经当前网络链路回来就是 br，直连 PowerShell 测三种声明都是 `ce=[]`、577 字节未压缩，而列表里的下载器拿到的是 br 压缩流；
- **解不了就不要入库**。原来 `GetContentStream` 只认 `gzip`/`deflate`，其它编码被原样当正文读，结果是 `content` 变成二进制乱码（334 字节 / 312 字符）、`ContentSha256` 却是"乱码的指纹"，下游抽取全废。现在未知编码直接抛 `DownloadException`，错误信息里带编码名——**报错比乱码可诊断**；
- **zstd 暂不支持**：.NET 9 内置解压没有 zstd，遇到会走上面那条"显式失败"。要支持需引第三方包；自己实现 `IDownloader` 时同理，最简单是给 `SocketsHttpHandler` 设 `AutomaticDecompression`，别再手写一半的编码判断。

### 7.4 动态页面渲染（无头浏览器兜底）

有些站点首屏 HTML 只有一个空壳（`<div id="app"></div>`），正文由 JS 渲染后再请求接口填充，直连抓取只能拿到几百字节的空页面。`CrawlerDownloader.Headless` 用 Playwright 补上这一段：**直连优先，内容判定为壳页面时才启动浏览器**。

安装浏览器（只需一次，约 90MB）：

```powershell
dotnet build
pwsh .\CrawlerCore.Tests\bin\Debug\net9.0\playwright.ps1 install chromium
```

接入方式是装饰器，而不是把它注册成插件。容器里一行搞定：

```csharp
services.AddCrawlerDownloader();          // 先注册原有直连下载器
services.AddHeadlessFallback(options =>
{
    options.MaxConcurrentPages = 2;       // Chromium 单页约 150-300MB，别开太大
    options.NetworkIdleTimeout = TimeSpan.FromSeconds(5);
});
```

`AddHeadlessFallback` 会替换容器里已有的 `IDownloader` 注册（引擎只取一个下载器实例），必须放在 `AddCrawlerDownloader()` 之后，否则直接抛 `InvalidOperationException`。手工构造的等价写法：

```csharp
var httpDownloader = serviceProvider.GetRequiredService<IDownloader>();

var headless = new HeadlessDownloader(
    loggerFactory.CreateLogger<HeadlessDownloader>(),
    new HeadlessOptions
    {
        MaxConcurrentPages = 2,
        NetworkIdleTimeout = TimeSpan.FromSeconds(5),
        BlockHeavyResources = true,                      // 阻断图片/字体/媒体
    });

var downloader = new HeadlessFallbackDownloader(httpDownloader, headless);

var engine = new CrawlerEngine(scheduler, downloader, parser, storage, logger);
```

渲染判定规则（`HeadlessRenderPolicy.ShouldRender`）：

- 404 / 410 / 400 / 405 / 422 → **不渲染**，资源本身不存在，重放只会白烧一次浏览器；
- 403 / 429 / 5xx、请求异常 → 渲染，这类失败多是反爬拦截或限流，真实浏览器常能过；
- `Content` 为空 → 渲染；
- 页面出现 "enable JavaScript" 之类提示 → 渲染；
- 存在空挂载节点（`#app`、`#root`、`#__next` 等，允许带其它属性）且没有 `__NEXT_DATA__`、`__NUXT__` 等服务端注入数据 → 渲染；
- **可见文字**（脚本/样式/注释/标签都不算）少于 `minVisibleTextLength`（默认 60）→ 渲染；
- 服务端已输出正文的页面 → 直接返回直连结果，不启动浏览器（**不再按 HTML 长度判定**，见下）。

实现细节与代价：

- 浏览器实例在 `InitializeAsync` 启动一次并全局复用，每次请求只新建 `Context`/`Page`，避免每次几百毫秒的启动开销；
- `MaxConcurrentPages` 用信号量限制并行页面数，超出的请求排队；
- 渲染失败时返回直连的原始结果，由引擎的失败重投与死信逻辑接管，不会因为浏览器崩溃而丢 URL；
- 注意引擎的插件链优先于构造注入的下载器：若把 `HeadlessDownloader` 纯当插件注册（优先级 5），它会先于默认下载器执行，反而变成"浏览器优先"，所以推荐上面的装饰器写法。

#### 兜底必须带墙钟上限：`FallbackTimeout` 与超时隔离

`Playwright.CreateAsync()` / `Chromium.LaunchAsync()` 在首次启动时要拉起浏览器进程并解压运行时，**实测可耗几十秒，而且取消令牌对它无效**。原实现直接 `await` 这条初始化链，没有任何时间上限，后果是 worker 被永久占住：页面既不入库也不记错误，界面表现为"跑完了但 0 条"。

现在的兜底调用有明确截止时间：

```csharp
options.FallbackTimeout = TimeSpan.FromSeconds(45);            // 单次兜底（含浏览器初始化）的墙钟上限
options.FallbackQuarantineThreshold = 2;                       // 连续超时多少次后隔离
options.FallbackQuarantineDuration = TimeSpan.FromMinutes(5);  // 隔离时长
```

- 超时后**不再等**：返回原本直连的 HTTP 结果并标 `ContentQuality = ShellOnly`，页面照常入库（宁可留壳页，也不丢 URL）；
- 超时任务里的浏览器调用由链接 CTS 取消，但那个 CTS **刻意不 `using`**——超时瞬间渲染任务可能仍在跑，`Dispose` 会把它炸掉；只在渲染真正结束时释放，否则 `Cancel()` 之后交给 GC；
- 连续超时达阈值后进入隔离期，期内直接跳过浏览器，避免每个页面都去撞一次"起不来的浏览器"；
- **上限要真的从发起那一刻开始算**：兜底调用必须先进线程池（`Task.Run(...)`）再 `WaitAsync(timeout)`。直接在调用线程上 `await fallback.DownloadAsync(...)` 时，初始化那段**同步阻塞**根本不经过计时器——实测配 `fallbackTimeoutSeconds: 2` 会真跑 `16275ms`，日志里 `HeadlessDownloader initialized` 甚至打在超时之后。改 `Task.Run` 后同配置为 `2007ms`，单页 `PAGE_TIMING total` 从 `18952ms` 降到 `5649ms`。

对应配置文件（`crawlerConfig:Headless` 段）：

```json
{
  "Headless": {
    "enabled": true,
    "fallbackTimeoutSeconds": 45,
    "fallbackQuarantineThreshold": 2,
    "fallbackQuarantineSeconds": 300,
    "minVisibleTextLength": 60
  }
}
```

> **和自动停止的关系**：兜底一跑就是十几秒到几十秒，而引擎的自动停止只按"队列空 30s"计时。单页爬取在出队那一刻队列就空了，渲染稍慢就会被自己的停机逻辑取消（实测 `total=36874ms` 的页面被截成壳页）。所以自动停止的判定已改为**队列空且无在途页面**（`InFlight` 计数，同时暴露在 `statistics` 里）。两者必须一起看：只加超时上限，页面仍可能被停机掐掉。

#### 判"是不是壳页"看可见文字，不看 HTML 长度

`minVisibleTextLength`（默认 60）是唯一影响"要不要起浏览器"的阈值，判据是**可见文字长度**——脚本、样式、注释、标签都不计入（`HeadlessRenderPolicy.VisibleTextLength`）。命中下面任意一条才渲染：

1. 页面自己声明要开 JS（`please enable javascript` / `请启用 JavaScript` 等）；
2. 有空的挂载节点（`#app` / `#root` / `#__next` / `#___gatsby` / `#nuxt` / `#svelte`，允许带其它属性）**且**没有 `__NEXT_DATA__`、`__NUXT__` 这类服务端注入数据；
3. 可见文字少于 `minVisibleTextLength`。

**为什么不能按 HTML 长度判**：`example.com` 是 577 字节的完整页面（可见文字约 160 字），旧规则 `content.Length < 2048` 把它整站判成壳页，于是每抓一次就白起一次 Chromium——实测单页 `PAGE_TIMING total=27069ms`。改成文字口径后同一页面 `total=5762ms`、`shellOnlyPages=0`、`contentQuality=Normal`，日志里连 `falling back to headless` 都不再出现。反过来，SPA 壳页的 HTML 可能很长（内联 bundle、样式），长度同样说明不了问题。

调参口径：**调大 = 更多页面走浏览器**（更全但更慢），**调小 = 更省时间**（更快但可能漏掉"有点导航文字、正文仍靠 JS"的薄页面）。拿不准就先看 `/api/monitor/errors/statistics` 的 `shellOnlyPages` 与日志里的 `visible text N chars`，再决定要不要往上调。

**要调哪个站、往哪调，看按域名的诊断**：`shellOnlyPages` 只是一个总数，分不清"真 SPA"（该保持/调小）和"薄页面"（该调大）。`GET /api/Monitor/diagnostics/shell?top=20` 给出**每域名**的壳页数与最近一次的样本：

```json
{"enabled":true,"total":1,"hostCount":1,"droppedHosts":0,
 "hosts":[{"host":"example.com","count":1,"lastUrl":"https://example.com/",
           "lastVisibleTextChars":171,"lastHtmlChars":577,"lastSeenAtUtc":"2026-12-23T01:15:38.88Z"}]}
```

判读：`lastVisibleTextChars` **远低于** `minVisibleTextLength` → 是真壳，保持阈值让浏览器接；**接近阈值**（比如 45 vs 60）→ 是"导航文字够、正文靠 JS"的薄页面，按站点把阈值往上调。这份统计**在进程内、重启归零、不落盘**，只记录"判了该渲染、最终没拿到渲染结果"的页面（抓到 XHR 的不算壳，也不计）。域名数上限 200，超限后不再收录新域名，`droppedHosts` 会显示丢了多少次。`POST /api/Monitor/diagnostics/shell/reset`（仅回环）改完阈值后清零重测。

可选的真实浏览器冒烟测试（默认跳过，避免 CI 缺浏览器失败）：

```powershell
$env:CRAWLER_HEADLESS_TEST='1'
dotnet test --filter FullyQualifiedName~HeadlessBrowserSmokeTests
```

### 7.5 会话 Cookie：初始注入与跨运行持久化

HTTP 直连通路本来就有按域名的 Cookie 容器（收到 `Set-Cookie` 会记住，后续同主机请求自动带上），但它**只活在进程里**：重启即清，也没法手工贴一个登录态进来。`crawlerConfig:Session` 补上"进出两个口"：

```json
{
  "Session": {
    "persistCookies": false,
    "cookieFile": "metadata/cookies.json",
    "seedCookies": {}
  }
}
```

| 配置 | 默认 | 说明 |
|---|---|---|
| `persistCookies` | `false` | 把服务端续期后的 Cookie 存到 `cookieFile`，下次启动接着用。**默认关闭**：Cookie 往往就是凭据本身，不该在没人要求时写盘 |
| `cookieFile` | `metadata/cookies.json` | 相对进程工作目录（与 `fileSystemPath` 同一套约定） |
| `seedCookies` | `{}` | `主机名 → Cookie 请求头`，例如 `{ "example.com": "sid=xxx; theme=dark" }`。**不开持久化也生效**，用来贴一段从 DevTools 复制的登录态 |

行为约定：

- 启动后**第一次真正用 Cookie 时**才加载（`ConfigureRequest` / `ProcessResponseCookies` / 查快照），不依赖 `InitializeAsync`；先贴 `seedCookies`，再用 `cookieFile` 覆盖（文件里是上一轮续期后的结果，更新）；
- 只在**真的收到 `Set-Cookie`** 时后台落盘（`path.tmp` → `File.Move` 原子替换），不是每个响应都写磁盘；
- 恢复时**跳过已过期**条目；被反爬策略要求重置 Cookie 时也落盘；
- 正常退出（`ShutdownAsync`）会先 flush 再清内存；进程被强杀时最后一次改动可能丢；
- **只覆盖 HTTP 直连通路**：Playwright 兜底有自己的 cookie 上下文，既不读也不写这份文件——SPA 站点的登录态目前仍不通。

查看与清理（值一律不回显，只回名字/过期/长度）：

```powershell
# 按主机看元信息
Invoke-RestMethod http://127.0.0.1:5391/api/Monitor/session/cookies
# 立刻落盘 / 清空（可只清一个主机）
Invoke-RestMethod -Method Post http://127.0.0.1:5391/api/Monitor/session/cookies/save
Invoke-RestMethod -Method Delete 'http://127.0.0.1:5391/api/Monitor/session/cookies?host=example.com'
```

> **安全提示**：`cookieFile` 是**明文凭据**，它的安全边界就是所在目录的磁盘权限。别提交进版本库、别放共享目录；只在确实需要跨重启复用时打开 `persistCookies`。

### 7.6 代理：配置怎么才算生效（以及代理挂了会怎样）

先说一个曾经的坑：`AddCrawlerDownloader(useProxies: false)` 把开关写死在代码里，`crawlerConfig:Proxy` 整节只被校验器和配置页认，**实际一个请求都不会走代理**——文件里改了、接口回 200、日志里也没人说"没生效"。现在这节配置由 `ProxyOptionsBinder` 下发，`/api/Monitor/proxies` 可以当场核对：

```json
"Proxy": {
  "enabled": true,
  "proxyUrls": [ "http://127.0.0.1:8080", "http://user:pass@10.0.0.9:3128" ],
  "rotationStrategy": "roundRobin",
  "allowDirectFallback": false,
  "testUrl": "http://127.0.0.1:5399/ping",
  "testTimeoutSeconds": 8
}
```

| 配置 | 默认 | 说明 |
|---|---|---|
| `enabled` | `false` | 唯一开关；`proxyUrls` 为空也会被视为"启用但没有代理" |
| `proxyUrls` | `[]` | `http://host:port` 或 `host:port`，支持 `user:pass@` |
| `rotationStrategy` | `roundRobin` | 四个值都是真实现：`roundRobin` / `random` / `byLatency`（没样本的先试，再挑实测最快的）/ `sticky`（钉住一个直到它失败或被禁用） |
| `allowDirectFallback` | **`false`** | 代理全挂时**是否允许直连**。默认拒绝：宁可让这批 URL 失败重试，也别让人以为在走代理、实际把真实出口 IP 交出去 |
| `testUrl` | `""` | 探测用 URL，空表示不探测。**刻意不给默认值**：默认写 google 在国内永远失败，会把好代理判成坏代理 |
| `testTimeoutSeconds` | `8` | 单项探测超时 |
| `testIntervalMinutes` | `30` | 健康巡检间隔（分钟），`<=0` 关闭；巡检规则见 7.7。`0` 是合法写法：手改文件与 `POST /api/config` 都能关掉巡检 |
| `reviveAfterSuccesses` | `2` | 复活所需的**连续**探测成功轮数（1~5），见 7.7 的迟滞规则 |
| `supplierUrl` | `""` | 外部供应商列表地址，空表示不用；只允许绝对 http/https，见 7.8 |
| `supplierApiKeyVariable` | `CRAWLER_PROXY_SUPPLIER_KEY` | **变量名**，不是密钥本身；Key 只从环境变量读、只进 header |
| `supplierRefreshMinutes` | `0` | 供应商列表刷新间隔（分钟），`0` 关闭；上限 1440 |
| `supplierTimeoutSeconds` | `15` | 拉取供应商列表的超时（1~120 秒） |
| `supplierAllowedHosts` | `[]` | 允许拉取的主机白名单（`supplier.test` / `supplier.test:8443` / `*.supplier.test`）；不带端口 = 任意端口；精确项不限地址，**通配项只允许公网解析**；空 = 只校验协议，见 7.8 |

行为约定：

- **代理不可用时 fail-closed**：`enabled=true` 且没有可用代理（列表为空，或连续失败 `FailCount>=5 && 成功率<0.2` 被自动禁用）→ 该 URL 直接失败，错误信息写明 `代理已启用但没有可用代理（共 N 个，全部被禁用或列表为空）；已拒绝直连`，调度器按可重试处理；只在第一次打一条 Error，不刷屏。
- **打开 `allowDirectFallback=true`** 才直连，并且**打一条 Warning** 说明"本次运行的真实出口 IP 不再被代理隐藏"。
- **robots.txt 也走代理**：`RobotsTxtParser` 以前自带一个裸 `HttpClient`，页面走代理、robots 走直连——域名和真实 IP 就这么漏了。现在它按需从代理池租客户端；代理不可用且不允许直连时**宁可不取 robots**（按"无 robots.txt"处理），也不偷偷直连。
- **`respectRobotsTxt` 两层同步**：`POST /api/Monitor/control/start` 的请求体与下载器 DI 里的配置是两对象，以前请求体写 `false` 只关掉了引擎那层，下载器照样去抓 `/robots.txt`。现在启动时通过 `IRobotsPolicySink` 把开关同步给下载器（含浏览器兜底这层壳的透传）。

核对与探测：

```powershell
# 代理池现状：地址、成败计数、平均延迟、是否被禁用
Invoke-RestMethod http://127.0.0.1:5391/api/Monitor/proxies
# 逐个探测（不传 testUrl 就用 crawlerConfig:Proxy:testUrl）
Invoke-RestMethod -Method Post 'http://127.0.0.1:5391/api/Monitor/proxies/test?testUrl=http://127.0.0.1:5399/ping'
```

判读：`enabled=true / count=0` 或 `available=0` 就是"配了但用不上"，这时抓取会全线失败而不是悄悄直连；`averageLatencyMs` 与 `latencySamples` 是 `byLatency` 的依据。`/proxies/test` 只对回环开放——它会让服务端向任意 URL 发请求（可当探针用），不该开放给远端。

> **边界（别指望它做到的事）**：① Playwright 兜底有独立的网络栈，这份代理配置对它无效（SPA 站点的出口 IP 取决于浏览器，见 7.4）；② 只支持 HTTP/HTTPS 代理，`socks5://` 只是被解析成地址、`WebProxy` 会失败；③ 认证信息只支持 `user:pass@host:port`，且**不会**回显在 `/proxies` 里；④ 供应商列表**不解析到期时间字段**（各家字段名不统一，猜错比不做更危险），改用定期重拉 + 差集续期，见 7.8。

### 7.7 代理健康巡检：它自己会动吗

`testIntervalMinutes` 曾经也只是个字段：代理被自动禁用（`FailCount>=5 && 成功率<0.2`）以后，除非重启进程或手工调 `/proxies/test`，它永远不会回来。现在有一个后台巡检按这个间隔探测代理池，**探测成功的已禁用代理会被就地复活**。

规则：

- **启动后立刻跑一轮**（不等第一个间隔）——默认 30 分钟间隔意味着不主动跑就要等半小时才知道代理池什么样。
- **每轮重读 `crawlerConfig:Proxy`**：改 `testIntervalMinutes` / `testUrl` / `proxyUrls` 不用重启；地址列表没变时不重建池子（重建会清成败计数与延迟样本，坏代理就永远禁不掉）。
- **三道"不跑"的理由都写进响应**（`/status` 与 `/proxies` 的 `health.skipReason`）：代理未启用、`testIntervalMinutes<=0`、`testUrl` 为空。**"巡检没开"和"巡检开了但每次跳过"必须能分开**，否则日志里两者长得一样。
- **探测不进流量计数**：探测只写 `lastProbeAt` / `lastProbeSuccess` / `probeFailCount` / `lastProbeError`（外加延迟样本），`successCount` / `failCount` / `successRate` 只由真实抓取写。以前探测成功会 `RecordSuccess`，等于用自己的体检抬高成功率，自动禁用判据跟着失真。
- **复活要清失败窗口**：`isEnabled=true` 的同时 `failCount=0`，否则复活后第一次失败就再次满足禁用条件，复活等于装饰。`reviveCount` 记着复活过几次，历史没被抹掉。
- **复活有迟滞（`reviveAfterSuccesses`，默认 2 轮）**：探测成功一次**不**回池，只把 `probeSuccessStreak` 加一；连续成功达到门槛才复活。中间任何一次失败、以及**被流量打到禁用的那一刻**，连胜都清零——迟滞的语义是"禁用之后连续成功几轮"，不是"历史上总共成功过几轮"（后者早就攒满，等于没迟滞）。
- **越复活越难复活**：门槛 = `reviveAfterSuccesses + reviveCount`，封顶 5。一个每次只能撑两分钟的代理，第 1 次回池要 2 轮、第 3 次要 4 轮、第 4 次起要 5 轮，期间再失败就重新计数；它不会被永久拉黑，但会自己沉底，不再周期性占据"可用"位置。
- 一轮最多 8 个并发探测（`MaxProbeParallelism`）；探测用与抓取同族的 UA，避免"探测能过、抓取被拦"。

核对：

```powershell
# 巡检状态：enabled / intervalMinutes / testUrl / runCount / lastRunAt / nextRunAt / skipReason / lastReport / reviveAfterSuccesses
(Invoke-RestMethod http://127.0.0.1:5391/api/Monitor/status).proxy.health
# 每个代理的迟滞进度：probeSuccessStreak（连续成功几轮）/ reviveRequiredSuccesses（这一刻要几轮）
(Invoke-RestMethod http://127.0.0.1:5391/api/Monitor/proxies).proxies | Select address,isEnabled,probeSuccessStreak,reviveRequiredSuccesses,reviveCount
# 手动跑一轮（同样会推进连胜、也会触发复活，且不会让 successCount 涨）
Invoke-RestMethod -Method Post http://127.0.0.1:5391/api/Monitor/proxies/test
```

日志里应该看到（`enabled=true` 且 `testUrl` 有值时才出现）：

```text
Added proxy: http://127.0.0.1:5401
代理配置：启用=True，地址=1 个，策略=RoundRobin，代理不可用时=拒绝直连，探测 URL=http://127.0.0.1:5399/ping，健康巡检=每 1 分钟，复活门槛=2 轮连续成功
代理健康巡检：1/1 可用，复活 0 个，仍不可用 0 个，耗时 409ms
Disabled proxy due to poor performance: http://127.0.0.1:5401
代理健康巡检：0/1 可用，复活 0 个，仍不可用 0 个，耗时 2045ms
# 代理修好之后：第 1 轮只进观察期，第 2 轮才回池
代理探测成功但仍在观察期：http://127.0.0.1:5401，连续成功 1/2 轮
代理健康巡检：1/1 可用，复活 0 个，仍不可用 1 个，耗时 281ms
代理健康探测连续 2 轮成功，重新启用：http://127.0.0.1:5401
代理健康巡检：1/1 可用，复活 1 个，仍不可用 0 个，耗时 17ms
```

> **边界**：① 迟滞只抑制抖动，不解决"代理本来就烂"：门槛封顶 5，能连续成功 5 轮的坏代理仍会回池；② `reviveCount` 只存内存，重启后门槛回到 `reviveAfterSuccesses`；③ 探测本身就是一次真实出站请求，`testUrl` 别指向有配额或计费的接口；④ 巡检与抓取并发，探测流量也算该代理的出口流量；⑤ 默认配置（`enabled=false` 或 `testUrl=""`）下巡检**不跑**，这不是 bug，`skipReason` 会说明原因；⑥ 迟滞让"坏掉→回池"的最短时间是 `testIntervalMinutes × reviveAfterSuccesses`（间隔 30 分钟时要 1 小时）。

<!-- 7.7 之后，若改了 `ProxyRotationStrategy` 的 JSON 形态，注意 `LenientEnumJsonConverter`：这个枚举必须同时接受字符串名与数字，否则整份 appsettings 反序列化失败、`GET /api/config` 会退回默认值（看起来像代理没配）。 -->

### 7.8 代理供应商续期：池子从哪来、什么时候变

`proxyUrls` 是静态数组，但真实代理是租的：供应商给一个列表地址，代理会过期、会轮换。手工粘贴两百条，等于每天做一次人工运维。

开法：

```json
"Proxy": {
  "enabled": true,
  "proxyUrls": [ "http://static-fallback:7200" ],
  "supplierUrl": "https://provider.example.com/api/proxies?plan=pro",
  "supplierApiKeyVariable": "CRAWLER_PROXY_SUPPLIER_KEY",
  "supplierRefreshMinutes": 30,
  "supplierTimeoutSeconds": 15
}
```

```powershell
# Key 只从环境变量读，不进配置文件
$env:CRAWLER_PROXY_SUPPLIER_KEY = 'your-key'
```

**三条硬边界**（这三条比"能拉取"重要得多）：

1. **拉取失败绝不动池子**——异常、超时、非 2xx、解析失败，全部只写 `lastError`；
2. **返回 0 条视为失败**——配额耗尽、鉴权失败、格式改了都可能返回空列表，清池等于自毁；
3. **不覆盖静态 `proxyUrls`**——供应商只维护"供应商那部分"，静态项是兜底。

**续期不是重置**：供应商每次返回整份列表，若直接 `ReplaceProxies`，`failCount`/`successCount`/禁用状态会被整体清空，上一轮刚被判坏的代理立刻满血复活（7.7 的巡检与复活迟滞全部白做）。实现上是差集：保留仍在列表里的实例（状态一并保留）→ 移除消失的 → 补上新出现的。

**安全**：`supplierUrl` 是外部 URL 注入点，只允许绝对 http/https；拉取请求**强制直连**（`UseProxy=false`），否则会被池子里的坏代理劫持；Key 同时发 `Authorization: Bearer` 与 `X-Api-Key`，**绝不进 URL**（URL 会进日志、进报文、被 `Referer` 带走）。

**主机白名单**（`supplierAllowedHosts`）：只校验协议挡不住"指到内网"，所以还有一个可选的 host 白名单。条目写 `host` 或 `host:port`，可写 `*.example.com` 表示其任意层级子域（**不**含 `example.com` 本身，也不匹配 `notexample.com`）；写协议、路径或裸 `*` 会**校验失败**（这种写法会让白名单看着配了、实际一条都匹配不上）。白名单拒绝发生在**建立连接之前**——被拒的主机收不到任何请求。

**端口一起判**：条目不带端口 = 该主机的**任意端口**（兼容旧配置）；写了 `host:8443` 就只放行 8443。默认端口按实际值比：`https://a.com` 的端口是 443，`a.com:8443` 不匹配它。为什么必须判端口：白名单管的是"允许访问哪个服务"，同一台机器上 `:443` 和 `:9200`（Elasticsearch）、`:2375`（Docker API）是完全不同的东西，只比主机名等于只要有一个域名指过来，这台机器上所有暴露的 HTTP 服务都进了白名单。端口不符的报错与"主机不在白名单"分开写——否则人会去改主机名，而真正该改的是端口。**通配条目不带端口就是该域名下所有子域的所有端口**（条目之间是 OR），想让某个子域收窄到固定端口，就别用通配兜它，逐条写 `host:port`。

**通配只允许公网**：精确点名的条目（`127.0.0.1`、`supplier.test`）不做地址限制，写死就是"就它"；被 `*.suffix` 通配覆盖的主机，解析结果必须是公网地址，落到私网/环回/链路本地/CGNAT/组播/文档段一律拒绝（错误里写明那个 IP）。这条规则对应的是"通配只表达域名归属，不该顺带把内网也授权"：`*.example.com` 放行了 `evil.example.com`，攻击者让这个子域解析到 `127.0.0.1` 就是一次 SSRF。**混合解析（一个公网 + 一个私网）整体拒绝**，不做"挑公网那个连"——那正是 rebinding 想要的余地。内网供应商请把主机名**精确**写进白名单。

**解析与连接是同一次**：用 `SocketsHttpHandler.ConnectCallback` 自己解析、自己连，校验过的 IP 就是实际连的 IP。若先 `Dns.GetHostAddresses` 校验、再交给 handler 自行解析连接，两次解析之间的窗口足以把地址换掉（TOCTOU）。IP 字面量不查 DNS（`127.0.0.1` 不会走解析器）。`/proxies` 的 `lastAddresses` 回显"实际连到了哪个 IP"。

**Key 只在同源跳上带**：鉴权头**不**放在 `HttpClient.DefaultRequestHeaders` 里——那会让每一跳都带，白名单里 A 主机 302 到 B 主机就等于把自己的 Key 送出去。现在逐跳构造请求，只在 `scheme+host+port` 与初始地址一致时才加 `Authorization`/`X-Api-Key`：同主机换路径（`/list → /api/list`）照常带，跨主机、跨端口都丢。代价是供应商若跳到另一个需要鉴权的 CDN 域名，第二跳会 401——宁可 401，不可泄露。

**重定向自己跟**：`SocketsHttpHandler.AllowAutoRedirect` 被关掉，改为手动跟随（最多 3 跳），**每一跳都重新校验协议、白名单与解析地址**。原因很直接：handler 层的自动跟随发生在这套校验之外，一个 `302 Location: http://10.0.0.5/` 就能全绕过。跨主机重定向被拒时，错误只报主机名（URL 可能带 token），`lastRedirects` 记的是已跟成功的跳数（第二跳被地址校验拦下时是 1，不是 0）。

**支持的列表格式**（这是假设，不是标准）：JSON 数组、JSON 信封（`proxies`/`data`/`list`/`items`/`result`，最多钻 3 层）、或纯文本行（跳过空行与 `#`，取第一个空格/制表/逗号/分号/竖线/`#` 之前的内容）；字段名认 `proxy`/`address`/`server`/`url`/`host`/`ip`，`host`/`ip` 会自动拼 `port`。单次最多 500 条、响应体最多 256 KiB。

核对：

```powershell
# proxy.supplier 段：enabled/url（query 已掩掉）/runCount/successCount/failureCount
#                  lastFetchedCount/lastError/skipReason/applied{added,removed,kept,total}
(Invoke-RestMethod http://127.0.0.1:5391/api/Monitor/proxies).supplier
```

`applied.kept > 0` 说明老代理被复用而不是重建；`apiKeyVariableEmpty=true` 说明环境变量没读到（部分供应商列表公开，此时仍能拉，但鉴权类的会失败）；`allowlistEnforced=false` 说明**没配白名单，内网地址目前挡不住**；`lastRedirects > 0` 说明供应商换了路径/域名（或有人正把请求往别处引——被拒的那次不会计入，错误信息里会写主机名）；`lastAddresses` 是这一轮**实际连过的 IP**，通配白名单的地址判定就是拿它比对的，排查"域名指向内网"第一眼看这个。刷新由独立的后台服务驱动（不与 7.7 的巡检共用循环，否则会被 30 分钟的巡检间隔拖死），**启动即拉一次**，未启用时 1 分钟兜底轮询配置。

> **边界**：① 不解析"到期时间"字段——各家字段名不统一，猜错比不做更危险，用定期重拉 + 差集续期达到同样效果；② 带表头的 CSV 或需要分页游标的供应商要改 `ParseEntries`；③ 供应商移除的代理若正被粘性会话使用，粘性游标会被清掉；④ 拉取与抓取共用网络，`supplierTimeoutSeconds` 别设太大；⑤ DNS rebinding 只收口了"通配命中"这一半（精确点名的域名解析到内网是放行的，因为你已经写死了它），**不校验证书/SNI 与白名单是否一致**；⑥ 空白名单 = 只校验协议，是兼容默认值而非安全默认值；⑦ 通配项 + 内网地址是**行为变化**：升级前能拉的 `<内网域名>` 通配部署，升级后会被拒，需要把那几条主机名精确写上；⑧ 端口限制是"条目写了才有"，只写 `host` 仍是任意端口；IPv6 字面量（`[::1]:8080`）不支持，会校验失败。

### 7.9 选择器命中率：它到底有没有解析对

`SelectorExtraction` 有三层定位（`exact` → `lastGood` 复用上次路径 → `adaptive` 指纹重定位），但结论以前只写在单条明细的 `price__match` 字段和 Debug 日志里。于是一个**已经半年没精确命中、全靠指纹续命**的站点，看起来"抓得好好的"。

开统计不需要额外开关：只要 `Parsing:SelectorExtraction:enabled=true` 且有 `rules`，每次解析都会按 `(域名, 规则)` 记一次。

```powershell
Invoke-RestMethod 'http://127.0.0.1:5391/api/Monitor/diagnostics/selectors?top=20'
```

```json
{
  "enabled": true, "attempts": 3, "exact": 1, "lastGood": 0, "adaptive": 1,
  "misses": 1, "errors": 0,
  "hitRate": 0.6667, "exactRate": 0.3333, "adaptiveRescueRate": 0.3333,
  "ruleCount": 1, "ruleHostCount": 1, "droppedEntries": 0,
  "rules": [{ "host": "127.0.0.1", "rule": "price", "attempts": 3, "exact": 1,
              "lastGood": 0, "adaptive": 1, "misses": 1, "errors": 0,
              "hitRate": 0.6667, "adaptiveRescueRate": 0.3333,
              "lastUrl": "http://127.0.0.1:5411/gone.html" }],
  "hint": "自适应救回率偏高：站点结构已经变了，靠指纹在续命，建议按 rules 明细去改 XPath"
}
```

判读：

| 指标 | 含义 | 该做什么 |
| --- | --- | --- |
| `exactRate` 高 | XPath 仍然准确 | 不用动 |
| `adaptiveRescueRate >= 0.3` | 三成以上靠自愈 | 按 `rules` 明细去改 XPath（`hint` 会自己切到这句） |
| `misses` 增长 | 已经取不到 | 改版了，且指纹也没救回来 |
| `errors` 增长 | 抛异常 | 看日志里的 `字段 {Rule} 抽取失败`，是代码/数据问题 |

口径是"规则 × 文档尝试次数"，不是页面数（一页 3 条规则就是 3 次）；`lastGood` 与 `adaptive` 都算救回但成本不同，接口同时给了两个原始计数。`POST /api/Monitor/diagnostics/selectors/reset`（仅回环）改完 XPath 后清零重测。

> **边界**：① 默认关闭时不产生任何样本（`enabled` 会是 `true` 但 `attempts=0`，`hint` 提示去开）；② XPath 规则与 CSS 规则都统计，智能抽取（AI 辅助）不进；③ 内存态、重启归零，`reset` 是全局的不能按域名清。

### 7.9.1 CSS 选择器：F12 里复制出来的可以直接用

以前 `rules` 只认 XPath，用户手上方便拿到的是 CSS（浏览器「Copy selector」）。现在每条规则多了 `css` 字段，填了就不再走 `xpath`：

```json
"rules": [
  { "name": "title", "css": "h1.title" },
  { "name": "links", "css": "a.item[href^='/p/']", "attribute": "href", "multiple": true },
  { "name": "price", "xpath": "//div[@class='price']" }
]
```

CSS 由 `CssSelectorTranslator` 翻译成 XPath 再交给 HtmlAgilityPack，翻译结果按选择器缓存，同一条规则每页不再重复解析语法。`lastGood` / `adaptive` 指纹自愈对 CSS 规则同样生效——规则类型不影响自愈，影响它的只是"第一次命中时存下的结构特征"。

支持的子集（够覆盖常见站点，超出会明确报错而不是瞎猜）：

| 类别 | 支持 |
| --- | --- |
| 基本 | 标签、`*`、`#id`、`.class`（整词匹配，`.btn` 不命中 `btn-primary`） |
| 属性 | `[attr]`、`=`、`~=`、`^=`、`$=`、`*=`、`\|=`，值可带单/双引号或不带引号 |
| 关系 | 后代（空格）、子代 `>`、相邻兄弟 `+`、一般兄弟 `~`、逗号分组 |
| 伪类 | `:first-child`、`:last-child`、`:only-child`、`:nth-child(n\|odd\|even)`、`:first-of-type`、`:last-of-type`、`:not(简单选择器)` |
| 不支持 | `:has`、`:contains`、`:nth-of-type(an+b)`、`nth-child(2n+1)` 这类公式写法 |

写错的 CSS 记为 `errors` 而不是 `misses`：`misses` 会被改版告警当成"站点变了"，`errors` 只会进日志和错误计数——一条 `div:has(a)` 不该让首页弹"站点改版"。

> **边界**：① 标签名按小写匹配（HAP 解析 HTML 后节点名就是小写）；② `:not()` 只接受单层简单选择器，`div:not(.a .b)` 会报错；③ 同一条规则同时写了 `xpath` 与 `css` 时按 `css` 执行并打一条警告；④ 翻译失败的那条规则本次不产出字段，只在结果里留 `<字段名>__error`。

### 7.9.2 改版告警：别等第二天才发现抓了一晚上空壳

命中率统计回答的是"长期准不准"，但抓取过程中没人会一直盯接口。现在按**连续未命中**判一次：同一 `(域名, 规则)` 连续 5 页都取不到，首页就出一条红色横幅；同域名两条以上规则同时连续哑火，额外加一条整站告警（比单条更像整站改版）。

阈值取 5 的理由：正常站点偶尔有列表页、登录墙这类结构不同的页面，连续 5 页同一字段彻底取不到，基本只剩"改版/换模板"一种解释。

```json
"structureAlertCount": 1, "structureAlertHostCount": 1, "structureChanged": true,
"structureAlerts": [{
  "level": "rule", "host": "127.0.0.1", "ruleCount": 1,
  "consecutiveMisses": 6, "attempts": 6, "hitRate": 0,
  "lastUrl": "http://127.0.0.1:8123/p14.html",
  "message": "127.0.0.1 的字段「price」连续 6 页没取到（累计 6 次、命中率 0%），站点可能改版了"
}],
"hint": "有 1 条规则连续 5 页未命中：站点可能改版，按 structureAlerts 去改选择器"
```

横幅上带一个「改完了，清空统计」按钮，直接调 `POST /api/Monitor/diagnostics/selectors/reset`（仅回环），不用自己去敲命令。

> **边界**：① 阈值是常量 `StructureAlertMinConsecutiveMisses = 5`，没做成可配置——先跑一段时间看误报率再决定要不要放开；② 命中一次（`exact`/`lastGood`/`adaptive` 都算）立刻把连续计数清零；③ `errors` 既不清零也不累加，避免配置错被当成改版；④ 告警是内存态，重启归零；⑤ 只覆盖"配置了 `rules` 且开着抽取"的部署——没配规则的站点本来就没有字段可抽，谈不上改版。

### 7.9.3 自愈别瞎救：结构像、内容不像的，按没取到处理

`adaptive=true`（默认）时有个比 miss 更危险的情况：**规则失效了，指纹把旁边的节点"救"了回来**。实测场景——`price: .price` 改版后连不上，同层的 `<div class="label">价格区（…）</div>` 结构几乎一样，`lastGood`/`adaptive` 都认了它：命中率 100%、告警不响，存下来的"价格"其实是一段说明文字。**数据错得无声无息，比取空严重得多。**

修法是不做语义理解，只比三件粗粒度事实（历史指纹里的 `textPrefix`，120 字符上限，字段本来就有，不需要迁移指纹文件）：

1. 候选节点必须**有文本**——空壳不算命中；
2. 历史样本里**有数字**、候选**一个都没有** → 不像同一个字段（价格、库存、评分几乎都带数字）；
3. 文本长度比值落在 **4 倍 / 0.25 倍之外** → 长度量级变了。

三件都不满足才放行；判为不可信时记 `suspect`：**不写字段值**、不计入命中率、照"没取到"累加连续未命中（所以照样会触发 7.9.2 的改版告警），并在日志里打一条 warning 写清原因。

```json
"price__match": "suspect"    // 只有这一项，extractedData 里没有 price 键
```

日志里会有一条 warning 写清原因，例如「字段 price 在 127.0.0.1 的自愈命中不可信（历史样本含 4 个数字，候选一个都没有），按未命中处理」；原因只用日志与横幅文案，不进抽取结果。

```json
{ "attempts": 16, "exact": 8, "misses": 0, "suspects": 8,
  "rules": [{ "rule": "price", "attempts": 8, "exact": 0, "suspects": 8,
              "consecutiveMisses": 8, "hitRate": 0 }],
  "structureAlertCount": 1,
  "hint": "有 1 条规则连续 5 页未命中：站点可能改版，按 structureAlerts 去改选择器" }
```

字段形态本来就会大幅变化时（比如"库存数量"从 `有货` 变成 `12 件`，或者干脆从数字改成文字评级），在配置里关掉校验：

```json
"SelectorExtraction": {
  "enabled": true,
  "adaptive": true,
  "validateRescuedText": false   // 默认 true；漏写等于开启
}
```

> **边界**：① 只做粗筛，不做语义匹配——"救到另一个同样带数字、长度相近的价格元素"仍会放过，这种情况只能靠人工核对；② 历史指纹没存 `textPrefix`（早期版本生成的文件）时一律放行，避免升级把老指纹全判死；③ 不把页面文本写进日志或统计，只记长度和数字个数，避免内容进日志；④ 关掉校验等于回到旧行为，自愈命中率会立刻变好看，但那只说明"救回来了"，不说明"救对了"。

### 7.9.4 SOCKS 代理：写 `socks5://` 才真走 SOCKS，凭据不再被吞

之前的代理只有"加个协议名"的表面支持，实际有两处会让人排查一整晚：

1. `ProxyServer.ToWebProxy()` 一律 `new WebProxy(host, port)`，即**默认按 HTTP 代理发 `CONNECT` 明文**。对着一个 SOCKS5 端口这么干，现象是"代理连上了，但每个请求都失败"，报错都在代理端，看不出是协议不匹配。
2. `ProxyManager.ParseProxyString` 只把 `http://`、`https://` 前缀切掉再按冒号分列，`socks5://127.0.0.1:1080` 会被当成主机名为 `socks5` 的地址；而配置页教用户写的 `host:port:user:pass` 格式，**凭据部分被静默丢弃**——看着配了账号密码，实际是空密码连。

现在所有代理串只有一个解析口径 `ProxyAddress`（`CrawlerEntity/Configuration/ProxyAddress.cs`），配置校验、代理池、下载器三处共用它，支持 `http` / `https` / `socks4` / `socks4a` / `socks5`：

```
proxy.example.com:8080                  → http://proxy.example.com:8080（不写协议头按 http）
proxy.example.com:8080:alice:secret     → http://proxy.example.com:8080 + 凭据（密码可含冒号）
socks5://127.0.0.1:1080                 → SOCKS5，走 SOCKS 握手而不是 HTTP CONNECT
socks5://alice:p%40ss@127.0.0.1:1080    → SOCKS5 + 凭据（userinfo 会做 URL 解码）
http://[::1]:8080                       → IPv6 保留方括号
```

配合 `crawlerConfig:Proxy` 使用：

```json
"Proxy": {
  "enabled": true,
  "proxyUrls": [ "socks5://127.0.0.1:1080" ],
  "allowDirectFallback": false,          // 关掉直连兜底，避免暴露真实出口 IP
  "testUrl": "https://example.com",
  "testTimeoutSeconds": 8
}
```

两处行为变化值得记：

- **配置里能过校验 ≠ 进池子能用。** 以前校验只看冒号段数（`parts.Length < 2`），`ftp://host:21` 能过校验、进池子时被丢弃；`host:port:user:pass` 能过校验、凭据丢失。现在校验直接调 `ProxyAddress.TryParse`，非法串在保存时就报错，错误文案带上原因（如 `Unsupported scheme 'ftp'`、`Port must be between 1 and 65535`）。
- **改配置不再抹掉凭据。** `SyncProxies` 以前先归一化（丢凭据）再重建池子，界面上新加的带密码代理会变成"地址对、密码空"。现在按 `Address` 复用已有实例、新加入的按原始串重建，凭据跟着代理对象走。

实测口径（本地最小 SOCKS5 服务端 + 4 页静态站，`allowDirectFallback=false`）：

| 场景 | SOCKS 服务端日志 | 源站访问日志 | 抓取结果 |
| --- | --- | --- | --- |
| SOCKS5 在线 | `CONNECT 127.0.0.1:8126` ×8 | 4 页各 `200` | 4/4 成功，`statusCode=200` |
| SOCKS5 停掉 | 无新连接 | **0 次**（没有直连泄漏） | 每次尝试都失败于 `127.0.0.1:1080`，`SocketException 10061` |

> **边界**：① 只支持无认证与用户名/密码认证，不实现 SOCKS5 的 GSSAPI / 自定义子协商；② 域名解析交给代理端（`socks5` 一律远端解析），本地不做 DNS 预解析，避免污染与泄漏；③ `socks4` 只支持 IPv4，`socks4a` 才走远端域名解析；④ 代理健康巡检仍按 `testUrl` 发真实请求，SOCKS 挂掉时巡检会把代理标死，此时 `allowDirectFallback=false` 的抓取会一直失败——这是有意行为，不是 bug。

### 7.10 薄正文诊断：`minContentLength` 终于有人读了

`minContentLength` 以前只有配置类、校验器和映射三处引用，**没有任何代码读它判断内容**——配了、校验了、能改，运行时不生效。现在解析成功后按阈值判一次：正文短于阈值就打标 `thinContent=true` + `contentChars=N`，并按域名计数。

```powershell
Invoke-RestMethod 'http://127.0.0.1:5391/api/Monitor/diagnostics/thin?top=20'
```

```json
{ "enabled": true, "minContentLength": 100, "total": 1, "hostCount": 1,
  "droppedHosts": 0, "minContentChars": 1,
  "hosts": [{ "host": "127.0.0.1", "count": 1,
              "lastUrl": "http://127.0.0.1:5413/short.html",
              "lastContentChars": 1, "lastThreshold": 100 }],
  "hint": "某个域名长期占多数 = 该站本来就这么薄（列表型站点，别动全局阈值）；只有个别页短 = 页面本身异常" }
```

判读：**某个域名长期占多数** → 该站本来就这么薄（列表页、登录墙），别动全局阈值；**只有个别页短** → 页面本身异常（改版、半渲染、错误页）。它与 `/diagnostics/shell` 的分工是：壳页看**下载侧可见文字**（该不该去渲染），薄正文看**解析侧正文**（够不够像一篇文章）；列表页和登录墙的 HTML 并不空，所以只会出现在后者。

长度按**非空白字符**计（满页缩进不能把短页面撑过阈值）；阈值 `0` 或读不到配置 = **不判**（刻意不给 100 的默认兜底，免得所有站点突然开始刷标记）；命中只打 Debug 日志。`POST /api/Monitor/diagnostics/thin/reset`（仅回环）改完阈值后清零重测。

> **边界**：① 只在解析成功后判，下载失败或不经高级解析器的内容类型不记；② 只统计"短于阈值"，不统计长正文分布（回答不了"这个站平均多长"）；③ 内存态、重启归零，每域名上限 200；④ 诊断只帮忙定位，**不改阈值、不做按站点覆盖**。

### 7.10.1 429 不是反爬，超时也分"等响应头"和"读正文"

以前统计里只有两个桶装这些事，而且都装错了：

| 实际发生 | 以前的归类 | 该做什么 |
| --- | --- | --- |
| 429 Too Many Requests | `AntiBot`（和 403 同一个桶） | 什么都别改，等 |
| 403 / JS 挑战 | `AntiBot` | 换 UA、换代理 |
| 2s 内没等到响应头 | `Timeout`（或者干脆 `Network`） | 调 `timeoutSeconds` 或降并发 |
| 响应头到了、正文发一半卡住 | 同上，混在 `Timeout` | 服务端的问题，重试或跳过 |
| 302 跳转链被拒 | `Unknown` | 查跳转环/降级 |

三处口径现在统一了：

1. **429 单独归 `RateLimited`**。它和 403 的处置完全相反——403 要"换身份"，429 是"你太快了、等着"，混一起会让人照着反爬去调参数，越调越坏。
2. **超时拆成 `TimeoutHeader`（等响应头）与 `TimeoutBody`（读正文卡住）**，老的、分不出阶段的记录仍留在 `Timeout`；对外汇总口径 `timeoutErrors` = 三者之和，历史页与外部消费者不用改。
3. **`HttpStatus` 当"没给类型"处理**。它是 `ErrorType` 枚举的占位名（"这是 HTTP 状态类失败"），以前被当明确类型：账本归 `Unknown`、分布归 `AntiBot`，同一件事三个名字。`Redirect` 则补进分类表，不再落成 `Unknown`。

面板新增三块：`限流（429）`、`超时·等响应头`、`超时·读正文卡住`；`超时（合计）` 保留，方便对旧数据。

```json
{ "antiBotErrors": 1, "rateLimitedErrors": 1,
  "timeoutErrors": 1, "headerTimeoutErrors": 1, "bodyTimeoutErrors": 0,
  "runtime": { "antiBot": 1, "rateLimited": 1, "timeout": 1,
               "timeoutHeader": 1, "timeoutBody": 0, "unknown": 0 } }
```

要让历史计数也分得开，落盘得带上类型：`UrlState` 与内容元信息各加一个可空 `ErrorType`，写入时存下载器给的值，读回时优先用它、缺失（老数据）就回落按状态码分类——**升级不改变老记录的归类**。

实测（四条假页面，`maxConcurrentTasks=1`、`timeoutSeconds=2`、`allowDirectFallback` 无关）：

| 页面 | 服务端行为 | 账本终局类型 | 是否落进 Network/Unknown |
| --- | --- | --- | --- |
| `/forbidden` | 403 | `AntiBot` | 否 |
| `/limited` | 429 + `Retry-After: 1` | `RateLimited` | 否 |
| `/slow-header` | 睡 6s 再回响应头 | `TimeoutHeader` | 否 |
| `/slow-body` | 回 200、发 200 字节后挂 20s | `TimeoutBody`（重投记录里可见） | 否 |

> **边界**：① 阶段靠下载器写的中文文案认领（"没有收到响应头" / "读取响应体超过"），不是从异常类型推断——`DownloadException` 无状态码时会被错误处理服务判成 `Network`，只认异常类型就永远看不到超时；② 408/504 仍归 `Timeout` 合计口径（服务端明说的超时，但分不出阶段）；③ 老记录只有状态码与文案，分不出阶段的就留在 `Timeout`，不做回溯重算；④ 超时仍属"可自动恢复"，会先进重投队列，账本上先看到 `deferredByType` 再看到终局数——那不是漏记。

### 7.10.2 `control/start` 发 `{}` 不再等于"全部用代码默认值"

同一个程序有两条启动入口，以前跑的是两套参数：

| 入口 | 走哪份配置 | 结果 |
| --- | --- | --- |
| 页面「开始抓取」（SignalR `ControlCrawler`） | `CrawlRunConfigurationFactory.FromAppConfig`，读 `crawlerConfig` 段 | 配置页改的值生效 |
| `POST /api/Monitor/control/start`（脚本/自动化） | `[FromBody] AdvancedCrawlConfiguration`，**整份替换** | body 发 `{}` 时全落代码默认值：超时 30s、深度 3、并发 10 |

于是出现过这种对不上的现场：`appsettings.json` 写 `basic:timeoutSeconds=2`，配置页也显示 2，但接口启动后日志打的是「本轮请求超时：30s」，慢页面照样 30 秒才判超时。以前只修了一半——空 body 时补了种子网址，其余字段仍按 body；而 body 里没有的字段，绑定器给的是构造默认值，根本分不清「调用方没写」和「调用方写了默认值」。

现在的口径是**配置为基线、请求体只覆盖出现过的键**：

1. 先按 `crawlerConfig` 生成完整运行配置（与页面按钮同一份来源）。
2. 请求体解析成 JSON 对象，逐个键往基线上盖；嵌套对象逐键合并（`{"retryPolicy":{"maxRetries":1}}` 不会把配置里的退避节奏清成默认）。
3. 键名匹配大小写不敏感（与原来 `[FromBody]` 的绑定口径一致）。
4. 存储三个键（`storageType`、`connectionString`、`outputDirectory`）由 DI 与启动参数决定，写在 body 里也不生效，直接列进 `ignored` 告诉调用方，而不是默默吃掉。
5. 响应体回一份账：`requestOverrides.applied` / `requestOverrides.ignored` 说明哪些键真的盖上了，`effective` 回显本轮实际生效的超时、深度、并发、页数、间隔与种子数。

```jsonc
// 请求：{}（只有配置，没有覆盖）
{ "requestOverrides": { "applied": [], "ignored": [] },
  "effective": { "timeoutSeconds": 2, "maxDepth": 1, "maxConcurrentTasks": 1,
                 "maxPages": 1000, "requestDelayMs": 0, "seedCount": 2 } }

// 请求：{"timeoutSeconds":8}
{ "requestOverrides": { "applied": ["timeoutseconds"], "ignored": [] },
  "effective": { "timeoutSeconds": 8, "seedCount": 2 } }   // 其余仍取配置文件
```

请求体不是 JSON 对象、或键值类型对不上（`{"timeoutSeconds":"abc"}`）现在回 400 并说明原因，不再按默认值闷头启动。

实测（假站两页：`/ok` 正常、`/slow-header` 睡 6s 才回响应头；`basic:timeoutSeconds=2`、`maxConcurrentTasks=1`、`maxRetries=0`）：

| 轮次 | 请求体 | 响应里的 `effective.timeoutSeconds` | 结果 |
| --- | --- | --- | --- |
| 第一轮 | `{}` | 2（以前是 30） | `/slow-header` 三次尝试全部 `TimeoutHeader`，账本文案「请求超时：2s 内没有收到响应头」 |
| 第二轮 | `{"timeoutSeconds":8}` | 8，`applied=["timeoutseconds"]` | 同一页面一次访问即在 6~7s 内成功，`runtime.total=0`、`errors/recent` 空 |

> **边界**：① `RequestDelay` 仍是「只收紧不放松」，请求体只能把间隔调大，调小改 `appsettings.json`（这条不变，见 `configAudit.note`）；② 页面按钮（SignalR）本来就按配置文件启动，本次只统一了接口这条；③ 配置服务未注册的宿主（嵌入式自建）没有基线可回落，仍用代码默认值，但那条路径不再假装读了配置；④ 超时阈值同时受 `HttpClient.Timeout` 兜底，两者先到点的生效——`AdvancedDownloader` 的 `RequestTimeout` 会把本轮值夹到 1~300 秒。

### 7.10.3 `maxRetries=0` 真的只打一次，以及"再点开始"不再零抓

这一段是把 7.10.2 实测里发现的两个"账对不上"补齐了。

**问题一：`maxRetries=0` 仍然把同一页打了 4 次。**

同一个 URL 的重试其实是两笔独立的账，以前只有一笔接了配置：

| 层级 | 谁在做 | 预算来源 | `maxRetries=0` 时 |
| --- | --- | --- | --- |
| 下载器内部重试 | `AdvancedDownloader` 的重试循环 | 读 `retryPolicy.maxRetries`（第 85 项已接线） | 0 → 不重试 ✅ |
| 调度器重投 | `PriorityScheduler.FailAsync` 判 `request.RetryCount >= request.MaxRetries` | `request.MaxRetries` 只有构造默认 **3**，**从来没被配置写过** | 仍重投 3 次 ❌ |

所以"0 就是不重试"只对了一半：站点看到 1 次下载 + 3 次重投 = **4 次请求**，账本上是 3 条 `deferred` + 1 条终局失败。这与"配 0 却没关住"的直觉完全相反。

修法：`IScheduler` 加 `ApplyRetryPolicy(int? maxRetries)`（默认空实现，不打断只实现部分能力的调度器与 mock），`PriorityScheduler` 在入队与重投前把这个预算盖到请求对象上。引擎在一轮开始时与下载器同一处下发，日志改成两层各报一个数。

**总请求数怎么算**：`（1 + 下载器内部重试）×（1 + 调度器重投）`，两层各用一份预算，**逐层相乘不是相加**。`control/start` 的响应现在直接给账：

```json
"effective": {
  "retryBudget": {
    "maxRetries": 0,
    "downloaderRetriesPerUrl": 0,
    "schedulerRetriesPerUrl": 0,
    "worstCaseAttemptsPerUrl": 1
  }
}
```

**问题二：同一进程里"再点一次开始"静默零抓。**

`PriorityScheduler._urlStates` 是"这个 URL 现在处于什么状态"（Queued / Processing / Done / Failed），它整进程生命周期不清。于是第二轮开始时，两个种子都还是 `Done`，`EnqueueCore` 的"已在队列中/已完成/已进死信都不再重复入队"判据直接把它们拒收——接口回"已启动"，站点一次都没被打。

去重那边早有同样的"单轮语义"清理（`duplicateTracker.Reset()`，注释写得很清楚："上一轮登记过的指纹不能带到这一轮"），调度器这一半漏了。现在补上 `ResetRunState()`：清 `_urlStates`、完成顺序表、主队列与延迟队列残留、页数预算计数。

还有一条更隐蔽的：上一轮**仍在运行**时再点开始。`CrawlerEngine.StartAsync(config)` 里调 `StartAsync(workerCount)` 会因为 `isRunning` 直接 `return`，而外面的种子入队照样跑——同样得到"已启动、0 条"。现在 `StartAsync(config)` 开头先判 `Running` 就 `StopAsync()` 再起（语义：`control/start` 是「开新一轮」，不是「追加」）。

同时 `control/start` 的响应补两个字段，让这种情形不再需要看站点日志才发现：

```json
{ "message": "已启动", "acceptedSeeds": 2, "seedHint": null }
// 种子全被拒时：acceptedSeeds=0，seedHint="已启动，但 0 个起始网址被接受：它们要么本轮页数预算已满，要么被判成重复 URL……"
```

实测（假站 `/ok` 正常、`/slow-header` 睡 6s 才回响应头；`timeoutSeconds=2`、`maxConcurrentTasks=1`、`maxRetries=0`、`Headless.enabled=false`，同一个进程连点两次开始）：

| 场景 | `acceptedSeeds` | 站点点名 | 账本 |
| --- | --- | --- | --- |
| 修复前·第一轮 | 2 | `/ok` 1 次、`/slow-header` **4 次**（1 次下载 + 3 次重投） | 3 条重投记录 + 1 条终局失败 |
| 修复前·第二轮 | **0** | 没有任何新请求 | 空转（接口仍回"已启动"） |
| 修复后·第一轮 | 2 | `/ok` 1 次、`/slow-header` **1 次** | `runtime.total=1`、`timeoutHeader=1`、`deferredTotal=0` |
| 修复后·第二轮（第一轮仍 `isRunning=true`） | 2 | `/ok`、`/slow-header` 各新增 1 次 | 同上 |

`recentUrls` 也跟着正常了：修复前后对比，`127.0.0.1:8130/ok` 的 `processedAt` 从"第一轮的时间"推进到最新一轮——**它以前看着像"没抓"，是因为真的没抓**，不是排序写错。

> **边界**：① 两层的账仍是两份预算，`maxRetries=3` 时最坏 16 次请求（现状如此，本次只让数字可见、让 0 真的等于 0；要不要把两层合并成"总次数"是另一个产品决定）；② 失败页不会出现在 `recentUrls`（进的是错误统计），不能拿它判断"这一页抓没抓"；③ 跨轮去重仍按轮清零，第二轮同内容页面会完整重存，不会被判重复——那是既有语义，本次没动；④ 自动停止（`enableAutoStop`）不保证一轮抓完就 `isRunning=false`，所以"再点开始"必须先停再起这条路是常态而非边角。

### 7.10.4 网络错误拆成三种：域名解析 / 连接 / TLS

以前所有"拿不到响应"都是 `Network` 一个桶。DNS 查不到、端口没开、证书过期三种处置完全不同：

| 类型 | 什么情况 | 该怎么办 |
| --- | --- | --- |
| `DnsError` | 域名解析不了（NXDOMAIN、本机 DNS 挂了） | 查域名拼写、查 DNS/代理；**重试没有意义** |
| `ConnectError` | 端口没开、连接被拒/重置 | 查服务是否在跑、端口对不对、代理是否可达 |
| `TlsError` | 握手失败、证书过期/域名不符、协议版本对不上 | 查证书、查是否把 http 打到了 https 端口 |
| `Network` | 其余拿不到响应（含代理层怪错） | 兜底桶，仍然是它 |

判定顺序固定为：`.NET 8+` 的 `HttpRequestException.HttpRequestError`（`NameResolutionError` / `ConnectionError` / `SecureConnectionError`）→ 内层 `SocketException.SocketErrorCode` → 文案兜底（中英文都认）。**TLS 必须排在连接之前**：Windows 上握手被对端关掉时，外层文案是 "The SSL connection could not be established"，内层偏偏是"远程主机强迫关闭了一个现有的连接"，先判连接就会把 TLS 问题记成端口问题。

实测（假站 `:8130` 明文、`:8140` 只 accept 后立刻 close；`maxRetries=0`、`Headless=false`，同一轮四个种子）：

| 种子 | 分类 | 说明 |
| --- | --- | --- |
| `http://no-such-host-cf105.invalid/` | `DnsError` | `.invalid` 是保留 TLD，必然 NXDOMAIN |
| `http://127.0.0.1:8140/rst` | `ConnectError` | accept 后立刻 close → `ConnectionAborted`（"你的主机中的软件中止了一个已建立的连接"） |
| `https://127.0.0.1:8130/` | `TlsError` | 把 https 打到明文 HTTP 端口 |
| `http://127.0.0.1:8130/ok` | 成功 | 对照组 |

同一轮账本：`runtime.total=3`、`dns=1`、`connect=1`、`tls=1`、`network=0`。

**顺带发现（本项一并处理）**：错误统计页的"错误概览"读的是**落库历史**，而 HTTP/传输失败从不落库（只有"空壳页"这类 HTTP 成功但内容不合格的记录会进历史）。所以三个细分数字如果只加在概览里，正常使用下永远是 0——那是个假指标。改为在错误统计页新增「本进程死信账本」卡片，直接读 `errorStats.runtime`，标签写明"重启归零、失败页不落库"。

> **边界**：① 概览仍是历史口径（`networkErrors` 等），细分在"本进程死信账本"里，两处口径不同、不能相加；② 账本是内存态，重启归零；③ 只有"没拿到响应"（`statusCode=0`）才判传输类型，4xx/5xx 仍走状态码分类；④ 代理返回 407/502 这类**有状态码**的失败进 `Http`/`AntiBot`，不会被算成 `ConnectError`；⑤ `HttpRequestError` 是 .NET 8+ 的属性，老运行时靠 SocketError 与文案兜底。

### 7.10.5 字段抽取规则搬进配置页：会复制粘贴就能配

CSS 选择器早在 `SelectorExtractor` 里支持了，但配置页一直没有这一节：`/api/config` 返回的 `CrawlerConfig` 只有 10 节，`Parsing` 不在其中，页面上也就没有编辑入口。想给一个站配"价格在哪"，只能去手改 `appsettings.json`——"把门槛降到会复制粘贴"这件事在界面上差最后一步。

这一节补完，并且顺手堵了一个会**静默丢数据**的洞。

**改动**

| 位置 | 改动 |
| --- | --- |
| `CrawlerEntity/Configuration/ParsingConfig.cs` | 新增：只映射 `SelectorExtraction` 一节 |
| `CrawlerEntity/Configuration/CrawlerConfigSection.cs` | 加 `Parsing` 属性，`/api/config` 从此能返回它 |
| `CrawlerCore/Configuration/ParsingSectionGuard.cs` | 新增：请求体**没有** `parsing` 键时补当前值；键名忽略大小写；`deserialize` 用 case-insensitive |
| `CrawlerCore/Configuration/ParsingRuleValidator.cs` | 新增：字段名必填且不重复、CSS/XPath 至少一个、CSS 必须能翻译 |
| `ConfigController.UpdateConfig` | 去掉 `[FromBody]` 自己读原文（否则框架先读走流，就没法判断键在不在）；保存与 `/validate` 共用同一套规则校验 |
| `Views/Config/Index.cshtml` | 第 8 个标签「字段抽取」：启用开关 + 规则表格（字段名 / CSS / XPath / 取属性 / 多个 / 删 / 新增）；`collectFormData` 改为"服务端原文深拷贝 + 只覆盖表单展示过的字段" |

**那个会丢数据的洞**：配置页原来是从零拼一个只含七节的对象（Basic/Domains/Performance/AntiBot/Proxy/Storage/Seeds）。`Parsing` 是后加的一节，老页面/脚本的请求体里根本没有这个键；如果写入路径按"没提交 = 默认值"处理，用户点一次普通的「保存配置」就会把已有的 CSS 规则清成 `[]`，而接口返回 `success`。现在写入时先看原始 JSON 里有没有这个键，没有就把当前生效的规则补进去，并在响应里回 `parsingPinned: true` 说明"这次用的是当前值"。`collectFormData` 同时改成深拷贝，将来再加节也不会被同样的方式抹掉。

**实测**（假站 `:8150` 返回 `<h1 class="title">` / `<span class="price">` / `.author-name`；`Headless=false`）

| 场景 | 结果 |
| --- | --- |
| GET `/api/config` | 返回 `Parsing.SelectorExtraction`，含 `enabled/adaptive/minScore/validateRescuedText/fingerprintPath/maxFingerprints/rules` |
| POST 只含七节（删掉 `Parsing` 模拟老页面） | `200`，`parsingPinned: true`；文件里规则**仍在**，`Headless/AI/Session` 等节也都还在 |
| POST 带 `Parsing` 改规则 | `200`，`parsingPinned: false`；文件里变成提交的两条规则 |
| POST `css: "div:has(> span)"` | `400`：`第 1 条规则「bad」 的 CSS 翻译不了：暂不支持的伪类：:has(…)` |
| POST 两条同名字段（`dup` / `DUP`） | `400`：`第 2 条规则「DUP」：字段名重复（同名会让后一条覆盖前一条，取到的值只可能是一个）` |
| `/api/config/validate` 传草稿 | `isValid:false` + 同一条 CSS 原因（与保存同一套判据） |
| 页面：新增一行填 `author` / `.author-name`，点保存 | 状态条「配置已保存」；文件里第三条规则落盘，`adaptive/minScore` 等未展示项原样保留 |
| 重启后抓一轮（`maxPages=2`） | `ExtractedData`：`title=Hello Rule`(`__match=exact`)、`price=["99.5"]`(`__match=exact`，`multiple=true` 取成数组)、`author=A Author`(`__match=exact`) |

单测新增 15 例（`ParsingRuleValidatorTests` 10、`ParsingSectionGuardTests` 7，其中 2 例合并计数），全量 1168 通过。

> **边界**：① **这一节的规则保存后要重启服务才生效**——`IParser` 是单例，解析器在首次解析时把规则绑成快照（`CrawlerServiceCollectionExtensions` 里 `ReadSelectorExtraction` 只调一次），运行期保存只改文件不动解析器；页面已用黄色提示条写明。（此条已在 **7.10.6 字段抽取规则热生效：保存即用，不重启** 修掉）② 页面只做 `enabled` 与 `rules`，`adaptive` / `minScore` / `validateRescuedText` / `fingerprintPath` / `maxFingerprints` 仍只能手改文件（保存时原样带回，不会被抹）。③ 七节 POST 现在会**多带**一个 `parsingPinned: true` 字段，老脚本若严格校验响应键需要知道这一点。④ CSS 不支持 `:has()` / `:contains()` / `:nth-of-type(an+b)`，保存时 400 并指到具体哪条。

### 7.10.6 字段抽取规则热生效：保存即用，不重启

7.10.5 交付后在真机实测里撞出一个缺口，不是文档写错，是行为真的差一截：在页面上加一条 `author` / `.author-name`、点保存、点开始，这一轮抓取结果里**没有** `author`；把服务重启再抓，`author` 才出现。页面当时挂了一句「保存后要重启才生效」把这事写明了，但"改完点保存即生效"是这个配置页对其它七节的承诺，这一节成了唯一的例外。

根因很具体：`IParser` 是单例，`AdvancedParser.InitializeDefaultExtractors` 在首次解析时用 `ReadSelectorExtraction(configuration)` 读一次规则，把 `SelectorExtractor` 建好塞进 `extractors` 字典，之后再不回头看配置。`/api/config` 的保存路径只写文件、发事件，没人重建解析器。

**改动**

| 位置 | 改动 |
| --- | --- |
| `CrawlerCore/Configuration/SelectorExtractionConfigProvider.cs` | 新增：单例配置代理。启动读一次，之后 `Current` 返回 `volatile` 快照；订阅 `IConfigService.ConfigChanged`（事件自带 `NewConfig`，不依赖文件监听时序）与 `IConfiguration.GetReloadToken()`（兜住手改 `appsettings.json`） |
| `CrawlerParser/AdvancedParser.cs` | selector 分支改挂 `RefreshableSelectorExtractor`（每次 `ExtractAsync` 前 resolve，双检锁重建真正的 `SelectorExtractor`）；新增可选构造参数 `selectorConfigProvider`（放在最后，不破坏既有调用） |
| `CrawlerServiceDependencyInjection/…/CrawlerServiceCollectionExtensions.cs` | 注册 provider 单例；`IParser` 工厂改为从 provider 取配置，并**无条件**建 `FileSelectorFingerprintStore`（构造不碰盘，文件只在首次读写时出现）；删掉已无调用者的 `ReadSelectorExtraction` |

**两个刻意的设计选择**

- **不把 selector 从 `extractors` 字典里挪出来**：字典的插入顺序就是抽取顺序（`content` → `selector` → `ai-assistant`），把它拆成独立字段会改顺序、动到解析主流程。所以改成"字典里放一个会自我更新的代理"，`ParseAsync` 一行未改。
- **变更时 `Clone` 出新对象，靠引用比较判变化**：`Clone` 保证旧快照不会被原地改写（正在跑的解析可能还拿着它）；内容等价时不换引用，避免每页重建。`IsEquivalent` 逐条比对 `enabled` / 各标量 / 每条规则的 `name`、`css`、`xpath`、`attribute`、`multiple`。

**同进程实测**（假站 `:8150` 返回 `<h1 class="title">` / `.author-name`；全程只有一个 `CrawlerMonitor` 进程，pid 未变）

| 轮次 | 动作 | `Content.ExtractedData` |
| --- | --- | --- |
| 1 | 启动配置里只有 `title` / `h1.title` → 点开始 | `title=Hello Rule`、`title__match=exact`；**无 `author` 键** |
| 2 | **不重启**，POST `/api/config` 追加 `author` / `.author-name`（与页面保存同一条路径）→ 点开始 | `title=Hello Rule`、`author=A Author`，两条 `__match` 均 `exact` |
| 3 | **不重启**，POST 把 `rules` 清成 `[]` → 点开始 | `ExtractedData` 里 `title`、`author` 都没有了，只剩基础字段（`Title` / `BodyText` / `H1Headings` …） |
| 4 | 又加另一条路径：**直接手改 `bin\appsettings.json`** 只留 `author`，等 8 秒 → 点开始 | `author=A Author`（`__match=exact`）。靠 `GetReloadToken()` 这条源生效，同样不用重启 |

第 2 轮的那份内容文件（`20:14:02`）与第 1 轮（`20:13:56`）同一个文件名、同一个进程写出来，差别只有多了一条 `author`。

单测新增 9 例（`SelectorExtractionConfigProviderTests` 6：完整字段读取、缺节点返回 `null`、只填 CSS 保留、`ConfigChanged` 换引用、同内容不换引用、`Clone` 独立；`AdvancedParserSelectorRefreshTests` 3：加规则下一轮就抽到、清空后停止抽取、配置不变时连续 3 次稳定），全量 1168 → **1177 通过**。

> **边界**：① 变更在**下一次解析**生效，粒度是「页」而不是「轮」——抓取进行中保存，保存前已经解析完的页面仍按旧规则，保存之后才解析的页面立即用新规则（实测见 7.10.7，同一轮结果里会新旧混着，不要当成 bug）。② `Current` 是只读快照，按约定不许拿到后原地改字段（改了不会触发变更，也不会被 `IsEquivalent` 发现）；要改就整体换一个实例。③ `adaptive` / `minScore` / `validateRescuedText` / `fingerprintPath` / `maxFingerprints` 仍只能手改文件，它们的变化同样会在下一次解析生效（`Clone` 时一并带走）。④ 页面黄色提示条已改成「保存后立即生效，不用重启」。

### 7.10.7 热生效的三条边界逐条验收，顺带修掉一处"白重建"

7.10.6 交付时留了三条约定的边界（变更粒度、只读快照、日志），其中一条当时是按代码推断写的，没实测。这一节把它们逐条跑掉，结果第一条的口径要改，还撞出一个真缺陷。

**验收结果**

| 边界 | 原口径 | 实测结论 |
| --- | --- | --- |
| 变更粒度 | 「正在跑的那一轮不会中途换规则」 | **错**。粒度是「页」：抓取进行中保存，保存前已解析完的页仍用旧规则，保存之后才解析的页立即用新规则，同一轮结果里新旧混着 |
| `Current` 只读 | 「原地改字段不会被发现」 | **确认**。引用没变就不会再比对，改了没人知道；已用单测把这条约定钉住 |
| 重载日志 | 「未验证：日志走 stdout」 | **确认打印**。`Field selector rules reloaded: enabled=…, rules=N` 由 provider 打，`Field selector rules applied without restart: N rule(s)` 由 `AdvancedParser` 在真正重建时打 |

粒度那条的实测（假站 `:8160` 首页挂 5 个链接、每页延迟 600 ms，`maxPages=6`、`requestDelay=1.2s`，一次抓取跨约 10 秒；保存动作发生在 `20:38:53`）：

| 写盘时刻 | 页面 | `title` | `author`（保存时才加的规则） |
| --- | --- | --- | --- |
| 20:38:50 | `/` | 有 | **无** |
| 20:38:52 | `/p4` | 有 | **无** |
| 20:38:53 | `/p3` | 有 | 有 |
| 20:38:56 | `/p1` | 有 | 有 |
| 20:38:57 | `/p2` | 有 | 有 |
| 20:38:59 | `/p5` | 有 | 有 |

`/p3` 与保存落在同一秒，属于分界线上的一页，此后所有页都是新规则——所以正确的说法是「页级生效」，不是「整轮不换」。

**顺带撞出的缺陷**：一次保存会让变更被应用两遍。日志里同一次保存打了两条 `reloaded: enabled=True, rules=2`，而不是一条。

根因是「两条变更源给出的空值不是同一种空」：保存路径的 `NewConfig` 来自 JSON 反序列化，规则里没写的 `XPath` / `Attribute` 是 `null`；`IConfiguration` 那条源走 `Read()`，读出来是 `string.Empty`。`IsEquivalent` 用 `string.Equals(…, Ordinal)` 逐项比，`null` 与 `""` 判为不同 → 第二次（来自 `GetReloadToken`）明明内容一样，还是换了引用、重建了抽取器、多打一条日志。这类"看似有变更"的误判还会一直来回翻转：每次保存都先换一次、再换一次。

修法是把空值归一放在唯一的快照入口 `Clone` 上——`Name` / `XPath` / `Attribute` 一律 `?? string.Empty`；构造时的第一份快照也改成 `Clone(Read(...))`，让两路来源拿到的对象形状一致。修复后同一次保存只打一条 `reloaded`（`mon4.out.log` 里四次变更对应四条，一一对上）。

单测新增 2 例（`ConfigChanged_JsonStyleThenConfigurationStyle_KeepsReference`、`Current_MutatedInPlace_IsNotDetected`），全量 1177 → **1179 通过**。第一例做过反向验证：把 `Clone` 的归一撤掉后该用例立刻失败（`Assert.Same` 不成立），说明它确实抓得住这个缺陷，不是摆设。

> **边界**：① 归一让 `XPath` / `Attribute` 的空值统一成 `""`，取属性判断用的是 `string.IsNullOrWhiteSpace`，行为不变。② `Css` 不归一（两条源天然一致：都是 JSON 里的字符串或 `null`）；若将来出现 `"Css": ""` 与 `null` 混用，需要把 `Css` 也加进归一。③ 「页级生效」意味着同一轮 `crawler_data` 里可能一半页面带新字段、一半不带，判断改版检测时别把它当成站点结构变化。

### 7.10.8 五个标量搬上配置页，并当场校验范围

7.10.6 让规则能在页面上改、保存即生效，但这一节还有五个标量只能手改 `appsettings.json`：`adaptive`、`minScore`、`validateRescuedText`、`fingerprintPath`、`maxFingerprints`。它们填错一个都不报错，表现只是"字段永远抽不到"或"自愈从来没生效"——比 CSS 写错更难查，因为 CSS 至少会在保存时被翻译器拒掉。

这一节把它们搬上页面，并把范围校验放在保存路径上。

**改动**

| 位置 | 改动 |
| --- | --- |
| `Views/Config/Index.cshtml` | 字段抽取面板加「选择器自愈」开关、「最低匹配分」数字（`min 0.05 / max 1 / step 0.05`）、「抢救后校验」开关、「指纹上限」数字、「指纹文件（相对路径）」文本框；`collectFormData` 从"只覆盖 enabled 与 rules"扩到覆盖这五项 |
| `Views/Config/Index.cshtml`（JS） | 新增 `getFloatValue` / `getIntValue`：输入框留空返回 `null`，由调用方回退到原值——`minScore` 是 `double`（非可空），传 `null` 会让服务端反序列化直接失败，用户看到的是"保存失败"而不是"某项没填" |
| `CrawlerCore/Configuration/ParsingRuleValidator.cs` | 校验从"只看规则集"扩到"标量 + 规则集"：`minScore` 必须在 0.05–1、`maxFingerprints` 必须 > 0、`fingerprintPath` 必须是相对路径且不含 `..` |
| `CrawlerCore/Configuration/SelectorExtractionConfigProvider.cs` | 重载日志补上标量（`adaptive` / `minScore` / `maxFingerprints`）：标量现在能从页面改，日志只说 `rules=N` 会让人以为"规则没变为什么重载" |

**为什么指纹路径要卡绝对路径**：`fingerprintPath` 决定了往哪里写文件，而绝对路径会把它写到配置目录外面。这台机器的约定是"代码与产物只落 D/E 盘、C 盘只放系统"，一个能从网页填进来的绝对路径等于给这条约定开口子。校验直接拒掉 `C:\…`、`/var/…` 与含 `..` 的写法。

**校验实测**（`POST /api/config`，改一项其余不变）

| 提交值 | 结果 |
| --- | --- |
| `minScore: 2` | `400`：`最低匹配分 2 超出范围：只能填 0.05–1（低于 0.05 等于取消分数门槛，任何命中都算）` |
| `minScore: 0` | `400`：同上文案 |
| `maxFingerprints: 0` | `400`：`指纹数量上限 0 不合法：必须大于 0（填 0 会让选择器自愈一个指纹都存不下）` |
| `fingerprintPath: C:\temp\fp.json` | `400`：`必须是相对路径（默认 metadata/selector_fingerprints.json），绝对路径会写到配置目录之外` |
| `fingerprintPath: /var/lib/fp.json` | `400`：同上（`Path.IsPathRooted` 在 Windows 上对 `/` 开头也判绝对） |
| `fingerprintPath: ../outside/fp.json` | `400`：`不允许出现 ..：指纹文件必须留在配置目录里，不能跳出去` |
| 合法组合 `minScore 0.7 / max 3000 / metadata/fp109.json / 两个开关关` | `200`，文件与 `GET /api/config` 回读全部一致 |

**页面实测**（浏览器里逐项输入，不是改文件）

| 步骤 | 结果 |
| --- | --- |
| 打开「字段抽取」标签 | 五个控件按 `GET` 的值回填：`adaptive=true`、`minScore=0.55`、`validateRescuedText=true`、`fingerprintPath=metadata/selector_fingerprints.json`、`maxFingerprints=5000` |
| 在控件上改：`minScore 0.65`、指纹上限 `1500`、路径 `metadata/fp109.json`、两个开关关 | 点「保存配置」→ 状态条 `配置已保存` |
| 查文件与 `GET` | `adaptive=false / minScore=0.65 / validate=false / path=metadata/fp109.json / max=1500`，两边一致 |
| 日志 | 一条 `Field selector rules reloaded: enabled=True, rules=1, adaptive=True, minScore=0.65, maxFingerprints=5000` |

**哪些会热生效、哪些要重启**（这一条必须说清，不然又是"看着像成功"）

| 项 | 保存后是否立即生效 | 依据 |
| --- | --- | --- |
| `enabled` / `rules` / `adaptive` / `minScore` / `validateRescuedText` | **是** | 每次变更都重建 `SelectorExtractor`，这些值在构造时被读走 |
| `fingerprintPath` / `maxFingerprints` | **否，要重启** | `FileSelectorFingerprintStore` 在 DI 工厂里只建一次（7.10.6 里为了"刚开 enabled 那一轮也能抽到"刻意改成无条件创建），路径与上限是它的构造参数 |

路径要重启这条做过实证：页面上把路径存成 `metadata/fp109x.json` 后**不重启**抓一轮，生成的是旧路径的文件；重启再抓，`metadata/fp109x.json` 才出现（396 B）。页面上这一项旁的提示文案已写明「改路径或上限要重启服务（指纹文件在启动时打开）」。

单测新增 8 例（`ParsingRuleValidatorTests`：`minScore` 越界三档、`maxFingerprints=0`、三种越界路径、合法组合含空路径），全量 1180 → **1188 通过**。

> **边界**：① `fingerprintPath` 留空视为"用默认"，不报错（`Read` 里空串会回落到默认路径）。② 校验只在"有 `Parsing` 节"时生效——七节老请求体走 `parsingPinned` 分支，用当前生效值补齐，不会被校验拦住。③ 页面数字框留空不会写 0，而是回退到原有值；想清零请显式填 0（`maxFingerprints=0` 会被拒，这是有意的）。④ `maxFingerprints` 改了不重启不会生效，但也不报错——只写配置、不改行为。

**同批验证时发现的另一个问题（未修，列入下一项）**：两个入口同时开（桌面壳 + 网页，第 95 项做的双入口）会互相覆盖配置。三条实证：① `5199` 保存 `title,author,idx` 后，`5200` 的 `/api/config` 仍显示 `title`；② `5200` 随后保存 `title`，把 `5199` 的 `author,idx` 从文件里抹掉；③ 而 `5200` 的**实际抓取**却已经用上了文件里的 `title,author`（`ExtractedData` 里有 `author`）。也就是说：解析器跟文件走，`/api/config` 跟进程内存走，保存又是"用内存覆盖整个文件"。下一项要处理的是这三者的源不一致。

### 7.10.9 两个入口同时开：版本号 + 拒绝过期保存

7.10.8 验证多进程写配置时撞出一条实测错误：两个入口（桌面壳 + 网页，各跑一个进程）共用同一份 `appsettings.json` 时，后保存的人会把前一个人的改动**整份抹掉**，而前一个人的界面还一直显示旧值。

三条实证（第 109 项当时记录的）：

| 观测 | 结果 |
| --- | --- |
| A 存 `title,author,idx` 后 B 的 `/api/config` | 仍显示 `title` |
| B 随后存 `title` | 把 A 的 `author,idx` 从文件里抹掉 |
| B 当时的实际抓取 | `ExtractedData` 里有 `author` |

根因是三个源指向三处：界面读进程内存、解析器读 `IConfiguration`（跟着文件走）、保存又拿内存里的整份去覆盖文件。谁最后写，谁那份旧快照就赢。

**改法**：给配置加一个内容版本号，保存时要求"你改的是我看到的那一版"，对不上就拒。

| 环节 | 行为 |
| --- | --- |
| `GET /api/config` | 先与磁盘对齐（文件被改过就重载并触发 `ConfigChanged`），响应头回 `X-Config-Revision` |
| 页面 | 把版本号存进 `loadedRevision`，保存时放进请求头带回来；保存成功用响应头给的新版本号刷新基线 |
| `POST /api/config` | 请求头版本号与磁盘当前版本不一致 → `409`，一句不写；一致才继续校验与保存 |
| 请求头缺省 | 照旧接受（curl / 脚本），不因"没带版本号"阻断写入 |

版本号是文件内容的 SHA256 前 8 字节（16 位十六进制），不是修改时间：写文件是"先写 `.tmp` 再改名"，同一秒内两次保存的 mtime 会撞，而只改一个数字时长度也不变。读文件用 `FileShare.ReadWrite`——别的进程正在改名时不该拒绝读，且改名是原子的，读到的永远是完整的一份。

**为什么不做文件锁 / 单实例**：那会把"两个入口同时开着"变成"第二个入口报错"，而双入口是第 95 项特意做出来的能力。冲突检测的语义是"你可以开两个，但别静默覆盖别人刚存的东西"。

**为什么不把 `GET` 改成"每次直接读文件"**：读文件不经过解密与校验流程，`EncryptedProxyUrls` 会被原样返回、非法配置也会显示；对齐一次（`SyncWithDiskAsync`）走的是与启动时同一条加载路径，结果和重启后看到的一致。

**实测**（两个进程 5199 / 5200，共用同一份文件）

| 场景 | 结果 |
| --- | --- |
| 两入口初始版本 | 都是 `e880e6b31ff1e10c`（一致） |
| A 保存 `minScore=0.61` | `200`，新版本 `8189809437b69cc9`，文件 `0.61` |
| B 拿自己那份旧版本保存 `0.62` | **`409`**，文案点名两个版本号，文件仍是 `0.61` |
| B 随后 `GET` | `minScore=0.61`，版本已是新版（界面跟上文件） |
| B 用新版本再存 `0.62` | `200`，文件 `0.62` |
| A 随后 `GET` | `minScore=0.62`（A 的界面也跟上） |
| 不带版本头的 `POST` | `200`，文件 `0.63`（兼容保留） |
| 同一页面连点 4 次保存 | 4 次全 `200`，版本号每次前进，不会被自己刚写的判成冲突 |
| 手改 `appsettings.json`（`0.48`）后页面保存 | `409`，文件保持 `0.48`，没被旧快照覆盖 |
| 冲突后点「从文件重新载入」再保存 | `200` |

**界面上的配套改动**：失败提示原来是一个 `float-end` 里的 badge，409 的两句文案塞进去会撑出容器、贴到页面边缘（第一版截图里就是这样）。现在改成按钮下方的整宽 `alert-danger` 块，两行完整可读；绿 badge「已保存」仍在按钮行右侧。

单测新增 5 例（`ConfigRevisionAndSyncTests`）：版本号在文件不存在时返回 `missing`、内容相同则相同/不同则不同、文件被别的进程改过时重载并通知、没改就不重载不通知、自己保存之后不再被自己判成冲突。做过反向验证：去掉"版本相同就早退"那段，后两条立刻失败。全量 1188 → **1193 通过**。

> **边界**：① 不带 `X-Config-Revision` 的写入不设防——脚本、curl、旧页面都走这条路，它们之间互相覆盖仍然可能。② 版本号是**2026-12-30 之后**才有的：升级前就在跑的进程回不出这个头，页面会退化成"每次都不带版本号"（等于不设防），重启两个进程即可。③ `SyncWithDiskAsync` 在 `ConsulConfigService` 上是默认实现，返回 `missing`——Consul 模式没有"本地文件被别人改过"这个信号，冲突检测在那里不生效。④ 每次 `GET` 都算一次文件哈希（约几十 KB），配置页刷新频率下可忽略。⑤ 浏览器同一进程开两个标签页仍会被拦（它们共享同一个 `loadedRevision` 基线之外的各自页面变量，后开的那页拿到的基线更新，所以先开的那页保存会 `409`）——这是期望行为，不是缺陷。

### 7.10.10 手改配置写错一个字符，不该把整份配置换成默认值

起因是第 109 项之后一直没验的一条路径：用户直接在编辑器里改 `appsettings.json`，改完少写一个逗号。

实测（`maxPages` 后面多打一个逗号）：

| 步骤 | 修前 | 修后 |
| --- | --- | --- |
| 写坏文件后等 2 秒（文件监听触发重载） | `maxConcurrentTasks` 从 `7` 变 **`10`**（默认值），字段抽取规则从 `1` 条变 **`0`** 条 | 仍是 `7` / `1` 条 |
| 页面点「从文件重载」 | `200 {"success":true,"message":"已从配置文件重新载入"}` | `400`，正文给出行号与列号 |
| 这时在页面点「保存配置」 | `500 服务端内部错误` | `200`，原文备份后整份写入 |

三处故障是一条链：重载走的是启动用的 `LoadConfigAsync`（读不出来就退回默认）→ 配置被默认值顶替 → 接口却回"已重新载入" → 用户以为没事，点保存时又因为旧文件不是合法 JSON 而 500。**结果是他既读不出来也写不回去，只能自己去文本编辑器里找那个逗号。**

**改法**

| 位置 | 改动 |
| --- | --- |
| `JsonConfigService.ParseConfigFileAsync`（新） | 把"读文件 → 摘 null 键 → 反序列化 → 校验 → 解密"抽成一段，返回"配置 + 错误 + 提示"，不再自己决定失败后怎么办 |
| `JsonConfigService.TryReloadAsync`（新） | 读失败时**不动 `currentConfig`**，把原因带回；成功才替换并触发 `ConfigChanged` |
| `IConfigService` | 加默认方法 `TryReloadAsync`（默认实现返回"不支持，但已保留当前配置"）、`LastReloadError`、`LastBrokenBackupPath`；Consul 实现不受影响 |
| 文件监听 `Changed` | 改调 `TryReloadAsync` |
| `SyncWithDiskAsync` | 改调 `TryReloadAsync`；失败时仍返回文件当前版本号（让页面保存拿到 `409`，不会拿旧配置悄悄覆盖） |
| `POST /api/config/reload` | 失败回 `400` + 具体解析错误（含 `LineNumber` / `BytePositionInLine`）+ `keptPreviousConfig: true` |
| `WriteConfigFileAsync` | 旧文件不是合法 JSON 时：先原样备份成 `appsettings.json.broken-时间戳`，再整份写入；根是数组这类"结构不对"仍然拒绝 |

**顺带修掉的一个坑**：`JsonNullTolerance.StripNulls` 本身在 JSON 语法错时会抛 `JsonReaderException`，而它原先写在 `try` 外面——于是"少一个逗号"这类错误根本进不了错误收集，直接冒到调用方变成 500。现在它和反序列化在同一个 `try` 里。

**实测（修后）**

| 场景 | 结果 |
| --- | --- |
| 写坏文件，等 3 秒 | `maxTasks=7 rules=1`，响应头出现 `X-Config-Load-Error: 1` |
| 点「从文件重载」 | `400`，`errors[0]` 为 `JSON 解析失败（appsettings.json）：',' is an invalid start of a property name. Expected a '"'. LineNumber: 19 | BytePositionInLine: 23.` |
| reload 之后再看配置 | 仍是 `7` / `1` 条 |
| 把逗号补回去再点重载 | `200`，`loadErr` 头消失 |
| 坏文件状态下点保存 | `200`，生成 `appsettings.json.broken-20261230222515`（4298 B，含那个错误逗号），新文件 `maxTasks=7 rules=1` 合法可读 |
| 保存后再点重载 | `200` |

页面上坏文件状态是一条黄条「配置文件当前读不出来…页面显示的是上一次成功加载的那一份」；点重载失败时红框给出行列号并附「（当前配置没有变，仍是上一份能用的）」；保存成功但做过备份时黄条写明备份文件名。

单测新增 5 例（`JsonConfigServiceReloadTests`：成功替换并通知、坏文件保留配置不通知、`SyncWithDiskAsync` 坏文件不重置、修好后成功并清错、坏文件上保存会备份），另改 1 条既有用例的口径（`ConfigWritePathTests` 里"坏文件拒绝覆盖"→"坏文件备份后写入"，并新增一条"根是数组仍拒绝"）。全量 1193 → **1199 通过**。反向验证做过：在失败分支注入"退回默认配置"，两条用例立刻失败。

> **边界**：① **启动路径没变**：进程启动时文件就读不出来，仍然退回默认配置并照常起服务——那是"没配置也得跑起来"的合理语义，变的只是运行期重载。② 坏文件状态下页面保存**会覆盖**那个坏文件（这正是"用页面救回来"的路径），原文在 `.broken-时间戳` 里，程序不会自动清理这些备份。③ `X-Config-Load-Error` 只回 `1` 不回头文本：HTTP 头里塞中文与路径既不合规也不好读，具体原因要调 `/api/config/reload`。④ 配置值非法（能解析但校验不过，例如并发数写成 0）走的是同一条保留路径，但错误信息来自校验器而不是 JSON 解析器。⑤ 备份文件名精确到秒，同一秒内两次保存坏文件会覆盖同一个备份（`File.Copy` 带 `overwrite`）。

### 7.10.11 「恢复默认」要先备份、说清会丢什么、并且能撤回

这个按钮是灰色 secondary，长在「基础」页最底下，点下去却是全站破坏力最大的一个动作：字段抽取规则、域名白名单、代理列表、种子网址都在**别的标签页**上，用户从「基础」页点它时眼前只有几个数字。

修前的行为只有一句 `confirm('确定把所有设置恢复成默认值吗？当前表单里的改动会丢掉。')`，然后：

| 问题 | 修前 | 修后 |
| --- | --- | --- |
| 会丢掉什么 | 一句"所有设置"，不列举 | 点数后列清：`2 条字段抽取规则、2 个域名白名单、1 条代理、1 个种子网址` |
| 原文还在不在 | 直接整份覆盖，**没有备份** | 覆盖前 `File.Copy` 成 `appsettings.json.reset-时间戳`，备份失败就不恢复 |
| 点错了能不能回去 | 不能，只能自己翻文件历史 | 点「撤回恢复默认」，一秒回到恢复之前 |
| 令牌会不会被抹 | 会（旧实现连 `Monitor.ApiToken` 一起清） | 不会，`SaveConfigAsync` 的合并逻辑保留 `Monitor` 与 `Logging:File` |

**改法**

| 位置 | 改动 |
| --- | --- |
| `JsonConfigService.ResetToDefaultAsync`（新） | 先 `File.Copy` 备份 → 再 `SaveConfigAsync(new AppCrawlerConfig())`；备份或写入任一步失败都回失败并保留原配置 |
| `JsonConfigService.RestoreFromResetBackupAsync`（新） | 用服务端记下的那份备份 `File.Copy` 回原路径 → `TryReloadAsync`；成功后清空记录（一次撤回一次） |
| `ConfigReloadResult.BackupPath`（新属性） | 破坏性操作留下的原文备份路径，让接口能告诉页面"原文在哪" |
| `IConfigService` | 加 `ResetToDefaultAsync` / `RestoreFromResetBackupAsync` / `LastResetBackupPath` 三个默认成员，Consul 等实现只报不支持、不写任何东西 |
| `POST /api/config/reset` | 改用 `ResetToDefaultAsync`；成功回 `resetBackupPath` 与 `revision`，失败回 `400` + 具体原因 |
| `POST /api/config/restore-reset`（新） | 撤回恢复默认；只认服务端记录的路径，**不接收调用方传路径** |
| `Index.cshtml` | `confirm()` 换成页面内红色确认块（列清单 + 确认/取消）；完成后一条蓝条写备份文件名 + 撤回按钮；撤回后蓝条改成"已撤回…"并藏起按钮 |

**实测（5199，配置 `maxConcurrentTasks=7` + 2 条规则 + 2 个域名 + 1 条代理 + 1 个种子）**

| 步骤 | 结果 |
| --- | --- |
| 点「恢复默认」 | 红色确认块：`会一起清掉：2 条字段抽取规则、2 个域名白名单、1 条代理、1 个种子网址。表单里尚未保存的改动也会丢掉。原文件会先备份一份，点完还能撤回。` |
| 点「确认恢复默认」 | 表单 `7`→`10`，蓝条：`原文件备份为 appsettings.json.reset-20261230224232`，右侧出现「撤回恢复默认」 |
| 磁盘变化 | 备份 4622 B，**与恢复前文件逐字节相同**；`rules=0`、`maxTasks=10`、`allowedDomains=0`、`seedUrls=0` |
| 不在 `AppCrawlerConfig` 里的键 | `Logging.File` 保留；把 `Monitor.ApiToken` 手改成 `e2e-token-112` 后再恢复默认，令牌**仍在** |
| 点「撤回恢复默认」 | 表单回到 `7`，蓝条改为`已撤回，配置还原到恢复默认之前…`，撤回按钮消失 |
| 撤回后接口 | `200`，`restoredFrom: appsettings.json.reset-20261230224305`，`revision` 回新版本号；文件里 `maxTasks=7 rules=2`、令牌保留 |
| 再撤一次 | `400`，`没有可撤回的恢复默认：本进程还没执行过恢复默认，或上一次撤回已经完成` |
| 连做两次恢复默认 | 两个备份文件（`…224232` 4622 B、`…224305` 4635 B）都在，第二次的备份是那份默认配置 |

单测新增 `JsonConfigServiceResetTests` 7 例（备份生成且内容一致 / 保留 `Monitor` 与 `Logging:File` / 文件不存在时无备份仍成功 / 撤回还原并清记录 / 没有可撤回时报错 / 备份被删时报错且不弄坏当前配置 / 两次连做两个备份都在）。1199 → **1206 通过**。反向验证做过：把 `File.Copy` 从 `ResetToDefaultAsync` 里删掉，3 条用例立刻失败。

> **边界**：① **备份不会自动清理**，`appsettings.json.reset-*` 要用户自己删，页面文案已写明。② 撤回**只在本次进程内有效**：`LastResetBackupPath` 是内存字段，重启后不能再撤（备份文件还在磁盘上，可以手动拷回去再点「从文件重载」）。③ `BuildBackupPath` 的序号逻辑防的是同一秒内连点两次撞名，跨秒本来就不会撞。④ **"备份失败则中止恢复"这条分支没有实测**：Windows 上很难稳定伪造"目录可写但无法创建文件"，只做了代码路径审查与单测层面的间接覆盖（文件不存在→不备份→仍成功）。⑤ 恢复默认会触发 `ConfigChanged`，字段抽取等消费方立刻拿到默认配置——这是有意的，"恢复默认"必须当场生效。

### 7.10.12 重载前拦住未保存的改动，重载后说清变了哪几节

「从文件重载」原来是个盲操作，两头都不告诉人：

| 场景 | 修前 | 修后 |
| --- | --- | --- |
| 把最大并发数改成 `6` 没保存，直接点重载 | 值静默回到 `10`，**一个提示都没有**，改动无声消失 | 弹红色拦截块：`丢掉改动，仍要重载` / `取消`；点取消表单仍是 `6` |
| 重载本身 | 只回 `{"success":true,"message":"已从配置文件重新载入"}`，看不出文件里到底改了什么 | `changedSections:["Basic"]`，页面蓝条：`已重新载入：这次变了 1 处——基础（Basic）。` |
| 没变化的空重载 | 和"改了 5 处"长得一模一样 | 明确写：`文件里的配置和进程里正在用的那份完全一样，没有任何节发生变化。` |
| 改到一半去点别的链接 | 浏览器直接走人 | `beforeunload` 拦一下（浏览器原生提示，文案不可定制） |

**改法**

| 位置 | 改动 |
| --- | --- |
| `ConfigReloadResult.ChangedSections`（新属性） | 节级变化清单，如 `["Basic","Domains","Seeds"]` |
| `JsonConfigService.BuildChangedSections(before, after)` + `JsonEquals`（新） | 逐节 JSON 序列化比较；比较 `Basic/Domains/Performance/AntiBot/Proxy/Storage/Monitoring/DataProcessing/Seeds/Parsing/downloads` 与顶层 `Logging/AllowedHosts` |
| `TryReloadAsync` / `ResetToDefaultAsync` | 成功分支填入 `ChangedSections`，日志同时打 `变化节点：…` |
| `ConfigController` | reload / reset / restore-reset 三处成功响应都加 `changedSections` |
| `Index.cshtml` | `savedSnapshot` + `isFormDirty()` + 黄色 badge「有未保存的改动」；`reloadConfig()` 脏则弹 `#reloadConfirm`；`showReloadResult()` 渲染节名 |

**实测（5199）**

| 步骤 | 结果 |
| --- | --- |
| 改 `maxConcurrentTasks` 为 `6` 不保存 | 按钮行右侧出现黄色 `有未保存的改动` |
| 点「从文件重载」 | 红色拦截块 + 两个按钮；点「取消」表单**仍是 `6`** |
| 点「丢掉改动，仍要重载」 | 值回 `10`，脏 badge 消失，绿 badge `已从配置文件重新载入` + 蓝条 `…完全一样，没有任何节发生变化` |
| 手改文件 `maxPages: 1000→1500` 后点重载 | `已重新载入：这次变了 1 处——基础（Basic）。`，表单 `1500` |
| 再改 `maxPages→2000` 且 `allowedDomains: []→["a.com"]` | `已重新载入：这次变了 2 处——基础（Basic）、域名（Domains）。` |
| 接口层（改 Basic 后立刻 reload） | `changedSections:["Basic"]`；watcher 抢先重载后再 reload 回 `[]`；同一版再 reload 回 `[]` |
| watcher 日志 | `配置已从 …\appsettings.json 重新加载（版本 397ec04caa2177f7，变化节点：Basic）`，紧接着一次 `变化节点：无` |

单测新增 `ConfigChangedSectionsTests` 6 例（只改 Basic 只报 Basic / 同内容重写报空 / 改规则报 Parsing / 改顶层 Logging 报 Logging / 多节改动报 `Basic,Domains,Seeds` / 恢复默认报清了哪些节）。1206 → **1212 通过**。

> **边界**：① `Session` / `Headless` / `AI` 三节**没有**建模进 `CrawlerConfigSection`（该类型只有 11 个属性），所以"从文件重载"永远报不出它们的变化——代码注释里已写明，不要假装能报。② `beforeunload` 的原生提示文案由浏览器决定，且**无法在无头浏览器里验证**，只做了代码审查。③ 脏检测靠 `input`/`change` 事件委托，如果将来加了纯 JS 改值又不派发事件，badge 不会亮。

### 7.10.13 数据保护密钥不再往系统盘写，并且加密存储

表单令牌（Antiforgery）会拉起 DataProtection，而它**由框架隐式创建**：没有任何一行配置，进程就往 `%LOCALAPPDATA%\ASP.NET\DataProtection-Keys` 里写密钥 XML，启动日志只留一句 `Using '...' as key repository`。部署约定是"程序产物一律不进系统盘"，这条就这样被悄悄破了——实测该目录已有 3 个 `key-*.xml`（最新一个 2026-12-05），删程序目录也带不走它们。

| 项 | 修前 | 修后 |
| --- | --- | --- |
| 密钥落在哪 | `%LOCALAPPDATA%\ASP.NET\DataProtection-Keys`（系统盘，全机 ASP.NET 程序共用） | 程序目录下 `keys\`（跟着程序走，删目录即清干净） |
| 谁决定 | 框架默认，代码里搜不到 `DataProtection` | 显式 `PersistKeysToFileSystem` + `SetApplicationName("CrawlerFramework")` |
| 密钥内容 | 明文 XML，能读目录就能解开令牌 | Windows 上 `ProtectKeysWithDpapi()`，密文在 `encryptedSecret`/`encryptedKey`，只能同机同用户解 |
| 交付时知不知道 | 只有框架那行英文日志 | 启动打印 `数据保护密钥目录: …（DPAPI 加密）` |
| 程序目录不可写 | 框架仍写系统盘，没人知道 | 回退到 `%LOCALAPPDATA%\CrawlerFramework\keys` 并打警告，写明回退原因与建议 |

**改法**

| 位置 | 改动 |
| --- | --- |
| `Program.ResolveDataProtectionDirectory()`（新） | 优先 `AppContext.BaseDirectory\keys`；`Directory.CreateDirectory` 抛 `IOException`/`UnauthorizedAccessException` 时回退到用户目录，并把回退原因返回给调用方 |
| `Program.Main` | `AddDataProtection().PersistKeysToFileSystem(...).SetApplicationName("CrawlerFramework")`；Windows 上再 `.ProtectKeysWithDpapi()`（非 Windows 保持明文并在日志里写明没有可用加密器） |
| 启动日志 | 走正常分支打路径 + 加密方式；走回退分支打 `LogWarning`，含异常类型与消息 |

**实测（5199，bin 为 `…\win-x64`）**

| 步骤 | 结果 |
| --- | --- |
| 起服务 + 打开 `/Config/Index` | 生成 `keys\key-*.xml` 1015 B；日志 `数据保护密钥目录: …\win-x64\keys`；系统盘那 3 个 key 的**文件名与时间戳逐项未变** |
| 加 DPAPI 后重来（先删 `keys`） | 生成 1885 B 的 key，文件内**找不到 `<masterKey>` 明文**，密文在 `encryptedSecret`/`encryptedKey` 的 `value` 里；框架那条 `No XML encryptor configured` 警告**消失** |
| 重启进程 | 仍是同一把 key（未出现 `Creating key`），`/Config/Index` 200，说明 DPAPI 密文读得回来 |
| 伪造"程序目录不可写"（把 `keys` 建成同名文件） | 页面仍 200，日志：`程序目录不可写，数据保护密钥回退到 %LOCALAPPDATA%\CrawlerFramework\keys（IOException: Cannot create … because a file or directory with the same name already exists.）；建议把程序放到可写目录，别占系统盘`，回退目录里确实生成了 key |
| 还原（删占位文件、把 `keys.bak` 改回、删回退目录） | `/Config/Index` 200，`keys` 仍是原来那 1 个文件 |

> **边界**：① **这一项没有单测**：`ResolveDataProtectionDirectory` 是 Web 宿主里的私有方法，测试项目不引用 CrawlerMonitor，加测试要为它专门开可见性——两条分支已用真实进程实测覆盖（正常 / 回退），但 **CI 不覆盖**。② 换加密器后，此前系统盘里的旧明文 key 不再被读取，等于换了一把新 key；影响仅限于旧进程签发的表单令牌作废（页面重新打开即恢复），没有任何持久数据依赖它。③ **跨机/跨用户解不开是设计意图，未实测**（要造第二个 Windows 用户）。④ 非 Windows 平台仍是明文，只靠日志提示，没有加密方案。⑤ 这把钥匙只保护"表单令牌"这类短期数据，本程序没有 Cookie 登录态，所以风险面很小——写在这里是为了让"程序不碰系统盘"这条约定可验证，不是把 DataProtection 当安全边界。
>
> **顺带查到的另外三个系统盘写入点**：`%LOCALAPPDATA%\CrawlerFramework\` 下的 `blobs`（3 个历史内容块，现有启动警告已提示迁移）、`crawler_data`、`WebView2`。其中 `WebView2` 已在 §7.10.14 处理 —— 上一版这句把它说成"headless 兜底每次都会写"，是**说错了**：那其实是桌面壳的浏览器 profile，兜底抓取走的是 Playwright（浏览器目录由 `PLAYWRIGHT_BROWSERS_PATH` 决定，本机已指到数据盘）。

### 7.10.14 桌面壳的浏览器缓存也搬出系统盘

上一节把 `%LOCALAPPDATA%\CrawlerFramework\WebView2` 说成了"兜底抓取每次都会写"，**这是错的**：兜底走 Playwright（浏览器目录 `PLAYWRIGHT_BROWSERS_PATH` 决定，本机已指到数据盘 `E:\…\ms-playwright`）。那 40 MB 是**桌面壳**（`CrawlerDesktop`）内嵌 WebView2 的 Chromium profile——`CoreWebView2Environment.CreateAsync(null, WebViewDataFolder)` 的第二个参数写死了 `%LOCALAPPDATA%`。

| 项 | 修前 | 修后 |
| --- | --- | --- |
| profile 位置 | `%LOCALAPPDATA%\CrawlerFramework\WebView2`（实测 **336 个文件 / 40.85 MB**，用几次就长起来，每次启动都在写） | 程序目录下 `webview2\`，与 `crawler_data` 同级；程序目录整体搬走时缓存跟着走 |
| 程序目录不可写 | 无处理（会落到"内核初始化失败"的提示里，看着像缺 Runtime） | 回退到用户目录，并把 `程序目录不可写，浏览器缓存回退到 …` 写进状态栏 + 悬停提示 |
| 初始化失败的说法 | 只说"可能缺少 WebView2 Runtime" | 补上第二种可能："浏览器缓存目录不可用（当前指向 …）"，不再甩锅给 Runtime |

**改法**

| 位置 | 改动 |
| --- | --- |
| `MainForm.PreferredWebViewDataFolder`（新） | `Path.Combine(ResolveAppDirectory(), "webview2")`，复用已有的"壳在后端目录旁"解析（含 `CRAWLER_DESKTOP_APPDIR` 覆盖） |
| `MainForm.PrepareWebViewDataFolder()`（新） | 先建首选目录；`IOException`/`UnauthorizedAccessException` 时建回退目录并把原因记到 `_profileFallbackReason` |
| `MainForm.InitializeAsync` | 用 `PrepareWebViewDataFolder()` 的返回值建环境；状态栏在回退时追加原因（`ToolTipText` 存全文） |
| `MainForm.ShowFailure`（初始化 catch） | 文案补上实际 profile 路径 |

**实测（本机，壳直接跑 bin 输出）**

| 场景 | 结果 |
| --- | --- |
| 修前基线 | 系统盘 profile **336 个文件 / 40.85 MB** |
| 调试形态（壳在 `net9.0-windows`）启动 20 秒 | `net9.0-windows\webview2` 生成 85 文件 / 3.22 MB；系统盘那 336 个文件的**文件名与时间戳逐个未变** |
| 安装形态（设 `CRAWLER_DESKTOP_APPDIR` 指后端目录）启动 25 秒 | `{后端目录}\webview2` 生成 138 文件 / 3.51 MB；壳拉起后端（`CrawlerMonitor` 1 个进程，监听 5000，首页与 `/Config/Index` 都 200）；系统盘 profile 仍是 336 且未变 |
| 硬证据：壳的 WebView2 到底用哪个 profile | `CrawlerDesktop`(PID 24868) 的直接子 `msedgewebview2.exe` 命令行 `--user-data-dir=D:\…\win-x64\webview2\EBWebView`；全机没有指向 `CrawlerFramework\WebView2` 的 webview2 进程 |
| 关壳 | 后端跟着退出（`CrawlerMonitor` 归 0），与既有的"关窗默认停服务"一致 |
| 收尾 | 系统盘那 40.85 MB / 336 个文件已删除（`%LOCALAPPDATA%\CrawlerFramework` 下只剩 `blobs`、`crawler_data`）；本次实测生成的运行期缓存目录已清 |

> **边界**：① **回退分支（程序目录不可写）本项未实测**——同一模式（`CreateDirectory` 捕获 `IOException` 后回退并回报原因）已在 §7.10.13 用同名文件占位法实测过，这里没再重复。② **壳内网页是否真的渲染出来，没有截图确认**：本机 CU 工具两次超时（`TASK_TIMEOUT`、`DEADLINE_EXCEEDED`，`replay_safe=false`），只验证了"壳拉起后端 + 后端首页与配置页都 200 + 壳的 webview2 子进程命令行指向新 profile"。③ 状态栏那行回退文案属 UI，同样没有截图证据，只有代码路径。④ 换 profile 目录后旧的浏览器缓存不再使用（Cookie/离线缓存全丢），对本地监控页没有影响；已删的 40.85 MB 不会再生。⑤ `webview2` 目录**没有清理机制**，长期会随使用增长，但它现在长在程序目录里，随程序目录一起删。

### 7.10.15 桌面壳等错了端口：「120 秒内后端没有就绪」的真因

真机报障：双击桌面壳，界面停在「没能连上本地服务。120 秒内后端没有就绪。日志见 …\logs。」——**可后端明明起来了**，同一时刻用浏览器打开 `http://127.0.0.1:5000` 完全正常。

根因是两处写死的端口对不上：

| 项 | 修前 | 修后 |
| --- | --- | --- |
| 壳去哪等就绪 | 写死 `BaseUrl/Port = 5180` | 先按候选端口探测：5180 → 5000 → 后端 appsettings 里的 |
| 壳怎么起后端 | `StartBackend` **不传 `--urls`**，后端按自己的配置走 ASP.NET 默认 **5000** | 显式 `--urls http://127.0.0.1:5180`，壳与后端必然同端口 |
| 已有后端在别的端口跑着 | 壳看不见，硬等 5180，120 秒后报超时（后端其实一直健康） | 探测到就复用，状态栏写「已连接到运行中的后端（端口 5000）」 |
| 端口被占的说法 | 提示"修改 appsettings.Production.json 里的监听端口"（改了也没用，壳仍等 5180） | 改为"关掉占用 5180 的程序再重开桌面窗口"，不再把人引向改配置 |

**实测（同一台机器，壳跑 bin 输出）**

| 场景 | 修前 | 修后 |
| --- | --- | --- |
| 修前复现 | 壳活着 130 秒，后端日志有 `Now listening on: http://localhost:5000`、`/health` 200，但**没有任何来自 WebView2 的页面请求**（说明壳压根没把页面加载起来），5180 无人监听 → 120 秒超时 | — |
| 壳自己拉后端 | 后端监听 5000，壳等 5180 → 必失败 | 后端监听 `http://127.0.0.1:5180`（日志原文），5180 监听、5000 不监听；日志出现 `GET http://127.0.0.1:5180/` 以及 `site.css`、`chart.umd.min.js` 等静态资源请求 —— **页面确实被 WebView2 加载了** |
| 后端已在 5000 手动跑着 | 壳无视它，再拉一个实例，还继续等 5180 | 壳直接复用：后端进程数仍是 1、启动段数 3→3 不变、5180 未被拉起，状态栏结论带端口号 |
| 连开第二个壳 | 会再拉一个后端 | 第二个壳自行退出（单实例转交），后端进程数仍是 1 |

**改法**

| 位置 | 改动 |
| --- | --- |
| `BackendLauncher` 常量 | 删掉 `BaseUrl/Port`，换成 `PreferredPort = 5180` 与 `BackendDefaultPort = 5000` |
| `AppUrl` / `HealthUrl` | 从 `static` 改为实例属性，端口取 `_port`（由 `EnsureBackendAsync` 定下来） |
| `IsPortListeningAsync` / `IsBackendHealthyAsync` | 增加 `port` 参数，探测 URL 显式拼 `127.0.0.1:{port}` |
| `CandidatePorts()` / `ReadConfiguredPorts()` / `CollectPorts()` / `AddPortFromUrl()`（新） | 候选端口 = 5180 + 5000 + 后端 `appsettings.json`、`appsettings.Production.json` 里的 `urls`/`Urls`/`Kestrel:Endpoints:*:Url`；配置读不懂就跳过，不拦启动 |
| `StartBackend` | `ArgumentList` 追加 `--urls http://127.0.0.1:{_port}` |
| `MainForm.OpenInBrowser` | 从 `static` 改实例方法，用 `_backend.AppUrl`；`InitializeAsync` 里同样改用实例属性 |

> **边界**：① **桌面壳项目没有单测覆盖**（测试项目只覆盖 CrawlerCore），本项靠真实进程实测，**CI 覆盖不到**。② 已发版的 1.1.0 安装包**仍是旧代码**，要让它也修好得重新打包——本次没有打包（按约定等真机验收后才定版本号）。③ 若后端配置里显式写了 5180 以外的端口，壳现在会**先探测到它并复用**；这条路径用"手动跑 5000"实测过，但"配置写 8899"没有实测。④ 复用已跑后端时，壳关闭**不会**停掉那个不是它拉起的实例（沿用既有语义，`OwnsRunningBackend` 为 false）。

### 7.10.16 把「怎么找后端」从界面层搬进核心层

上一节末尾留了四条边界，这一节逐条收口：

| 上一节的边界 | 现在 |
| --- | --- |
| ① 桌面壳没有单测覆盖，CI 覆盖不到 | 找后端的规则下沉到 `CrawlerCore/Hosting/DesktopBackendLocator.cs`，新增 12 条用例（总数 1212 → 1224）；壳改调它，壳内的重复实现删掉 |
| ② 已发版的 1.1.0 安装包仍是旧代码 | **没解决**：仍未重打包（按约定等真机验收后再定版本号） |
| ③ 「配置写 5180 以外的端口」没实测 | 实测 `Urls: http://127.0.0.1:8899`：后端只听 8899，壳复用 8899 |
| ④ 「复用外部后端时关壳不停它」没测 | 实测：壳退出后后端（pid 不变）仍活着，8899 仍监听、`/health` 200 |

**顺手修掉的体验缺口：开发目录双击也能用了**

修前在 `CrawlerDesktop\bin\Debug\net9.0-windows` 双击壳，只会得到「找不到 CrawlerMonitor.exe」——壳和后端不在同一棵子树里（后端在 `CrawlerMonitor\bin\Debug\net9.0\win-x64`）。现在按这个顺序找：

| 顺序 | 规则 | 什么时候命中 |
| --- | --- | --- |
| 1 | 环境变量 `CRAWLER_DESKTOP_APPDIR` | 开发时手动指（壳和后端分居两棵树） |
| 2 | 壳自己那一层有 `CrawlerMonitor.exe` | 后端和壳装在一起 |
| 3 | 上一层有 `CrawlerMonitor.exe` | 安装形态：`{app}\desktop` + `{app}` |
| 4 | 顺着 `CrawlerFramework.sln` 回仓库根，在 `CrawlerMonitor` 下各输出里挑 `win-x64` 那份 | 开发形态双击 `bin\Debug\net9.0-windows\CrawlerDesktop.exe` |
| 5 | 都没有 → 退回起点 | 报错里写清「查找起点」和「怎么用环境变量指过去」，不再只说一句找不到 |

第 4 条特意优先 `win-x64` 输出：`bin\Debug\net9.0\` 下那份 exe 是历史遗留、构建不再更新它，挑中了会「能启动但首页 500」。

**实测（真进程，同一台机器）**

| 场景 | 结果 |
| --- | --- |
| 开发形态双击（不设环境变量） | 自动找到 `…\CrawlerMonitor\bin\Debug\net9.0\win-x64`，后端 `Now listening on: http://127.0.0.1:5180`，日志出现 `GET /`、`/api/Monitor/capabilities`、`/api/Monitor/diagnostics/selectors`、`crawlerHub` 长连接 —— 页面确实被 WebView2 加载了 |
| 关窗（后端是壳自己拉起的） | 弹「是／否／取消」，点「是」后壳与后端一起退出，5180 不再监听（「否」最小化到托盘是既有行为） |
| 模拟安装布局 `D:\Work\_run117\app\` + `app\desktop\` | 不设环境变量，从 `app\desktop` 启动 → 上一层命中，拉起 `app\CrawlerMonitor.exe`，数据落 `app\crawler_data`，页面 200 |
| 配置里写 `Urls: http://127.0.0.1:8899` | 后端 `Now listening on: http://127.0.0.1:8899`，5180／5000 都不监听；起壳后**复用 8899**（后端进程仍 1 个、壳的 `desktop-backend.log` 追加 0 行，说明没另起后端），页面请求打到 8899 |
| 上一条里关壳 | 不弹确认框（后端不是它拉起的，`OwnsRunningBackend` 为 false），壳退出、后端 pid 不变仍存活、8899 `/health` 200 |

**改法**

| 位置 | 改动 |
| --- | --- |
| `CrawlerCore/Hosting/DesktopBackendLocator.cs`（新） | 常量 + `ResolveAppDirectory`（返回 `DirectoryResolution(Directory, Source)`，`Source` 取值：环境变量／同目录／上一层／解决方案目录／起点）+ `LocateBackendExe` + `CandidatePorts` + `ResolveConfiguredPorts` + `AddPortFromUrl` |
| `CrawlerDesktop.csproj` | 加 `ProjectReference` 指向 `CrawlerCore` —— 只为让这套规则能被测试项目引用（壳输出多 447 KB 的 `CrawlerCore.dll`） |
| `MainForm.ResolveAppDirectory` | 四十多行缩成一次调用，`Source` 记到 `AppDirectorySource` |
| `BackendLauncher` | 删掉自带的 `LocateBackendExe`／`CandidatePorts`／`ReadConfiguredPorts`／`CollectPorts`／`AddPortFromUrl`，改调 locator；新增 `AppDirectory` 属性供状态栏／报错使用 |
| `CrawlerCore.Tests/Hosting/DesktopBackendLocatorTests.cs`（新） | 12 条：环境变量优先、忽略不存在的环境变量、同目录、上一层、解决方案目录、`win-x64` 优先（故意让旧 exe 的写入时间更新）、退回起点、只查自身与上一层、候选端口默认两条、配置追加 8899、Kestrel 端点去重、坏 JSON 不抛、端口抠取边界 |

**实现时踩到的坑**：`ResolveAppDirectory` 一开始用 `LocateBackendExe(dir) is not null` 判「同目录」，而 `LocateBackendExe` 会连上一层一起查 —— 于是 `{app}\desktop` 里明明没有 exe，也被判成「同目录」，安装形态落到了错误分支。用例 `ResolveAppDirectory_FindsBackendInParentDirectory` 直接把它抓出来（期望「上一层」、实际「同目录」），改成只查目录本身。

> **仍属未验证**：① 安装包没重打包，装 1.1.0 的用户拿到的仍是旧代码（包括 7.10.14／7.10.15／本节）；② 非 Windows 平台没跑过壳（`EnableWindowsTargeting` 只保证能编译，WinForms 与 WebView2 都不跨平台）；③ 「同目录有 exe」这一支只有用例覆盖，没搭过那种布局实测。

### 7.10.17 错误统计页原来是「孤儿页」：补入口，并修掉它的空白图表

有人问「ErrorStats 页面入口在哪」，查下来的答案是**没有入口**：

| 事实 | 位置 |
| --- | --- |
| 路由存在 | `HomeController.cs:90` —— `ErrorStats()` 直接 `return View()` |
| 页面存在 | `Views/Home/ErrorStats.cshtml`，标题「错误统计看板」 |
| 导航栏只有四项 | `_Layout.cshtml:24-33` 是 首页／关于／配置／TestConfig（最后一项还是注释掉的） |
| 首页也没有入口 | `index.cshtml` 里没有任何指向它的链接，只有一句注释提到「别让用户翻错误统计才发现数据是空的」 |
| 页面自己没有出口 | `ErrorStats.cshtml` 是独立完整 HTML，没有返回链接，进去只能靠浏览器后退 |

也就是说：这个页面建成后一直只能靠手输 URL 打开，进去了还出不来。

**补的入口**

| 位置 | 改动 |
| --- | --- |
| `_Layout.cshtml` 导航 | 加「错误统计」；顺序同时调成 首页／错误统计／配置／关于（原顺序把「关于」夹在首页后面） |
| `index.cshtml` 标题行 | 「抓取监控台」右侧加「错误统计 →」 |
| `index.cshtml` 抓取进度 | 「错误：0」变成链接「错误：0 →」—— 看到非零错误时，最自然的下一步就是点进去看类型分布与最近错误 |
| `ErrorStats.cshtml` 标题行 | 加「← 返回监控台」「去配置选择器」 |

**顺手修掉：错误类型分布图一直是空白**

补入口后截图取证，发现「错误类型分布」是一大片空白。实测把原因钉住了：

| 检查项 | 结果 |
| --- | --- |
| 接口 | `/api/monitor/errors/distribution` 200，`{"distribution":[{"errorType":"Network","count":2,"percentage":100}],"totalErrors":2,...}` —— 有数据 |
| Chart 实例 | 往页面世界注入 `<script>` 探针读到：`typeof window.Chart === "function"`、`errorDistributionChart` 存在、`data=[2]`、`labels=["网络"]` —— 实例和数据都正常 |
| 画布像素 | `getImageData` 采样 12703 点，**不透明像素 0** —— 一帧都没画 |
| 画布尺寸 | HTML 里 `width=400 height=200` 的 canvas，被 Chart.js 改成 **1110×1110**（正方形，等于容器宽度） |
| 控制台 | 无 JS 异常，只有 `CrawlerMonitor.styles.css` 的 404（既有问题） |

根因：`responsive: true` 而容器没有确定高度时，Chart.js 会把画布改成「容器宽 × 容器宽」，尺寸反复变化 —— 每次 resize 先清画布、再等下一帧重画，最后停在「已经清空、还没重画」的状态，于是「数据有、图空白」。

| 位置 | 改动 |
| --- | --- |
| canvas 标签 | `width="680" height="340"` + `style="width:680px; max-width:100%; height:auto"`（窄屏等比缩，宽屏不被放大） |
| Chart options | `responsive: false` + `animation: false`（这页每 10 秒自动刷新，动画只会让人看到尺子在跳） |

修后实测：canvas 属性与 CSS 都是 680×340；画布采样 6249 点中不透明 **2487 点（约 40%，与饼图占面积相符）**；主色 `0,123,255`（配置里 Network 的蓝）；canvas 底 900 ≤ 卡片底 921，不溢出。

### 7.10.18 全站视觉重做：一套设计系统 + 拆掉双层 html/body

「把所有的页面重新设计一下，现在的丑丑的」—— 这不是换配色，是把四个页面各自为政的样式收拾成一套系统。

**根因：每个页面都自成一个完整 HTML，又套了 `_Layout`**

`index.cshtml`（855 行）和 `ErrorStats.cshtml`（579 行）都是 `<!DOCTYPE html><html><head><body>` 开头、`</body></html>` 结尾，同时又在自己顶部写 `Layout = "_Layout"`。Razor 会把页面整体塞进 `_Layout` 的 `<main>` 里，于是浏览器收到的是**两层 `html` 和 `body`**。浏览器容得下，但这是结构错，也解释了为什么每个页面都得在 `<head>` 里重复引一遍 Chart.js、重复写一份 `.card / .btn / .stats-grid`：

| 页面 | 改前 | 重复内容 |
| --- | --- | --- |
| `Views/Home/index.cshtml` | 855 行，自带 `<!DOCTYPE>`，内联 `<style>` 187 行 | Chart.js + signalr、`.card`、`.btn`、`.stats-grid`、进度条、日志区 |
| `Views/Home/ErrorStats.cshtml` | 579 行，自带 `<!DOCTYPE>`，内联 `<style>` 93 行 | Chart.js、`.card`、`.btn`、`.stats-grid`、错误类型标签、错误表 |
| `Views/Config/Index.cshtml` | 1073 行，已套 `_Layout`（无 doctype） | Bootstrap `nav-tabs` 原色、`alert-info` 青色提示条 |
| `Views/Home/Privacy.cshtml` | 26 行裸 HTML | 无 |

**做法**

| 层 | 改动 |
| --- | --- |
| 新增 `wwwroot/css/console.css`（约 750 行） | 一套设计令牌：`--bg/--surface/--border/--text-1~3/--brand/--ok/--warn/--danger/--radius/--shadow/--mono`；顶栏 `.app-nav`（sticky + 毛玻璃 + 品牌方块 + 当前页高亮）、页面骨架 `.page/.page-head`、面板 `.panel/.panel-head/.panel-title/.panel-sub`、指标 `.metric-*`、按钮 8 色变体、状态 `.pill`、进度条、`.table-clean/.table-wrap`、日志、`.banner`、表单、`.empty` 空态、响应式断点（860 / 480）、`prefers-reduced-motion` |
| `_Layout.cshtml`（60 → 73 行） | 去 `site.css`、引 `console.css`；导航加 `brand-mark` 与 `ActiveNav` 高亮；新增 `@RenderSectionAsync("Head")` 让页面级脚本/样式有地方放；`<main class="page">` 统一宽度；footer 换成 `.app-footer` |
| `index.cshtml` | 去掉 doctype/html/head/body 外壳，内联样式 187 → 34 行（只留指标网格、进度条、日志、图表盒），脚本搬进 `@section Scripts`；新增「控制」卡片（原来四个按钮裸挂在页面流里）；性能趋势图改 `.chart-box`（死高度 260px）+ `maintainAspectRatio:false`；网址表包 `.table-wrap` |
| `ErrorStats.cshtml` | 同样去外壳，内联样式 93 → 40 行；错误类型饼图改 `.chart-box`（死高度 340px）+ `responsive:true` + `radius:'76%'`（118 项关掉 responsive 是因为容器没高度，现在父容器有死高度，可以放心让它随宽度走，窄屏不再留一大片空白）；图例窄屏(<620px)自动挪到底部；配色按错误类型固定映射（不按数组下标，后端只返回部分类型时不会串色） |
| `Config/Index.cshtml` | 删掉外挂 `.container`（它与 `_Layout` 的 `.page` 形成双容器，宽屏时内容比顶栏宽）；标题行换 `page-head`（带「← 回监控台」）；`alert-info` 换 `banner`；`nav-tabs` 由 `console.css` 重绘成胶囊式（灰底容器 + 选中白底投影）；`tab-content` 换 `.panel` |
| `Privacy.cshtml` | 重排成 2×2 面板 + 文档排版（`.doc-list/.doc-p`），补「← 回监控台」 |
| 空态 | 首页「已抓取网址」与错误页「最近错误」在原位放一行占位说明，第一条数据到来/渲染时移除；「最近活动」用 `:empty::after` 出提示 |

**实测（本机 5199，chromium-1148 无头截图）**

| 检查项 | 结果 |
| --- | --- |
| 双层外壳 | 四个页面（`/`、`/Home/ErrorStats`、`/Config`、`/Home/Privacy`）修后 `<!DOCTYPE`=1、`<html`=1、`<body`=1 |
| 静态样式 | `/css/console.css` 200，14257 B |
| 横向溢出（iframe 定宽 390） | 首页 `scrollWidth=373 / clientWidth=373`；错误统计 373/373；配置 373/373；关于 373/373 —— 无横向溢出。错误统计里仍有 5 个元素 `right>391`，全部是 `.table-wrap` 内的 `.error-table`（6 列，容器内横向滚动，预期） |
| 横向溢出（768） | 错误统计 751/751，无溢出 |
| 多类型配色 | 注入 9 类（Network/Timeout/AntiBot/Http/Parse/Storage/Config/Concurrency/Other）后饼图 9 段各自成色，采样主色 `37,99,235` / `217,119,6` / `225,29,72` / `219,39,119` / `13,148,136` / `124,58,237` / `22,163,74` / `234,88,12` / `156,184,245`，与配置的 9 个色值逐一相符 |
| 饼图真的画了 | 768 下 canvas `681×340`，`getImageData` 采样 231540 点，不透明 **94523（40.8%）**；390 下 `303×340`，不透明 **67916/103020（65.9%，图例挪到下方后饼占比更大）** |
| 窄屏布局 | 390 下：控制按钮 2×2、指标 2 列、饼图图例两行、配置页 8 个 tab 折成 2 行、字段单列、无横向滚动 |
| 桌面布局 | 1440 下：顶栏 1240 居中、卡片等宽对齐、性能趋势图占满卡片宽、饼图带留白 |

**踩坑记录**

| 坑 | 事实 | 处理 |
| --- | --- | --- |
| 无头截图视口 ≠ `--window-size` | 本机系统 DPI 125%：传 `--window-size=390,844` + `--force-device-scale-factor=2`，页面里读到的 `innerWidth` 是 **487**（不是 390），所以 `@media (max-width:480px)` 不命中，截图看着"溢出"其实是我量错了视口 | 用 `<iframe style="width:390px">` 定宽取证（iframe 内 media query 按 iframe 宽度算），并读 `scrollWidth/clientWidth` 判断真溢出 |
| 长说明撑破卡片 | `.panel-head` 里 `justify-content:space-between` + 一句长说明（「开始 = 开新一轮；暂停 / 继续作用于当前这一轮」）不换行，把卡片顶宽 | `.panel-head{flex-wrap:wrap}` + `.panel-head>*{min-width:0}` |
| 表格撑破页面 | 网址表 5 列、错误表 6 列，`th{white-space:nowrap}` 让 min-content 宽到 520/377 | 包 `.table-wrap{overflow:auto}`，表内横向滚动；错误表单元格加 `word-break:break-word` |
| 饼图在白板与"太大"之间 | 118 项为治白板关掉了 `responsive`，代价是窄屏按位图等比缩、图例字号小到 6px | 现在父容器 `.chart-box` 有死高度，`responsive:true + maintainAspectRatio:false` 不会再反复改尺寸；实测不透明像素 40.8%~65.9%，无白板 |

> **边界与未验证**：① `Config/Index.cshtml` 只做了「外壳 + 标题 + tab + 表单控件 + 提示条」的重绘，它内部 8 个 tab 里的字段密度、按钮位置没有逐个重排（1073 行，属下一批）；② 多类型配色是用页面内注入的假数据验的渲染，不是让服务真跑出 9 种错误；③ 只验了 390 / 768 / 1440 / 1920 四种宽度，平板竖屏与超宽屏（2560+）没看；④ 无头截图用的是 chromium-1148 的 `--screenshot`，不是真人浏览器交互（悬停、tab 切换动效未点）；⑤ 页面级 `<style>` 仍留在 `.cshtml` 里（已压到 34/40 行），下一步可以彻底搬进 `console.css`；⑥ `site.css` 文件仍在（已不被引用），未删。

### 7.10.19 换成「暗色霓虹控制台」，并把首页从六张等宽卡片重构成三段

上一项交付后用户的评价是「感觉页面还是很 AI 味，我希望能够酷炫的那种风格，让人一看就能赏心悦目」。也就是说 7.10.18 的**技术路线（统一设计系统）没问题，被否的是观感**。

**先定位「AI 味」到底来自哪里**

不是配色丑，是两个结构性原因叠在一起：

| 原因 | 表现 |
| --- | --- |
| 底色体系是通用 SaaS 后台 | 浅灰底 `#f6f7f9` + 纯白卡片 + 蓝色主色 + 12.5px 灰辅助字 —— 这套组合是几乎所有后台模板的默认答案，看多了就像"生成出来的" |
| 页面是六张等宽卡片的纵向流 | 控制 / 当前状态 / 抓取进度 / 性能趋势 / 最近活动 / 已抓取网址，尺寸一样、间距一样、一列到底，没有主次、没有节奏 |

第二条比第一条更致命：**排列方式本身就是模板感**，换色救不了。

**改法一：底色体系（`console.css` 整份重写为暗色）**

| 项 | 改前（7.10.18） | 改后 |
| --- | --- | --- |
| 底色 | `#f6f7f9` 纯平 | `#070b10` + 48px 极细网格（`rgba(255,255,255,.022)`）+ 顶部两团很淡的青色径向光斑（`rgba(34,211,238,.13)` / `rgba(56,189,248,.10)`） |
| 卡面 | 纯白 `#fff` + 1px 灰边 | 三层叠加：左上角青色径向（`.085`）+ 自上而下白 5.5%→1.5% 渐变 + 实底 `#0b1119`；`inset 0 1px 0 rgba(255,255,255,.07)` 做玻璃顶沿 |
| 主色 | `#2563eb` 蓝 | 唯一主光 `#22d3ee` 青 → `#38bdf8` 天蓝；`--glow: rgba(34,211,238,.45)` |
| 文字 | `#111827` / `#4b5563` / `#8b95a1` | `#e9eef7` / `#9aa8bb` / `#64748b` |
| 标题 | 15px 纯色 | 卡片标题前加 3px 青色发光竖条（`linear-gradient(180deg,#67e8f9,#0ea5e9)` + `box-shadow 0 0 10px .65`），全站统一锚点；`h1` 与指标数字用 `linear-gradient(180deg,#fff,#9fd7e4)` + `background-clip:text` 渐变字 |
| 顶栏 | 半透明白 + 毛玻璃 | `rgba(7,11,16,.78)` + `saturate(160%) blur(14px)`；底部一道 1px 青色扫光（`nav-scan` 7s 循环） |
| 按钮 | 主按钮蓝底 | 主操作（开始抓取 / 保存配置）是**全站唯一实心发光按钮**：`linear-gradient(135deg,#22d3ee,#0ea5e9)` + 深色字 + 外发光；暂停/继续/停止改半透明底 + 同色描边 |
| 发光纪律 | 到处阴影 | 只有四类元素允许发光：运行中状态点（`status-breathe` 呼吸）、进度条、图表曲线、主操作按钮。其余一律压灰 |
| 其他 | — | 滚动条改细灰（hover 转青）、`color-scheme: dark` + `theme-color`、`prefers-reduced-motion` 下关全部动效、空态扫描线 |

**改法二：首页布局重构（六卡 → 三段）**

| 段 | 内容 |
| --- | --- |
| Hero（一张卡） | 左：状态点 + 34px 状态字（渐变）+ 一行说明；右：四个控制按钮右对齐；下方整宽进度条 + `已处理 / 队列中 / 错误 →`；再下方 3 个指标微卡（已抓取总数 / 内存占用 / 运行时长），用 `border-top` 分隔。原来「控制」「当前状态」「抓取进度」三张卡合成这一张 |
| 性能趋势 | 占满整宽，空态时有遮罩：径向青光 + 中心说明 + 一条 5.5s 循环的扫描线（像设备待机，不是死黑一块） |
| 双列 | `.grid-2`：左「最近活动」、右「已抓取网址」（表从 5 列压到 4 列，去掉"时间"列，半宽下才不挤） |

**顺带修掉的三处真实缺陷**

| 缺陷 | 根因 | 处理 |
| --- | --- | --- |
| 「最近活动」空态文案一直不显示 | 容器里有换行缩进 + HTML 注释，`:empty` 不成立（CSS 的 `:empty` 忽略注释但**不忽略空白文本节点**） | 把 `<div>` 写成空标签，`:empty::after` 才生效 |
| 性能趋势在无数据时是一堆 `0~1.0` 的刻度线，像坏了 | 只有一个点或没有点时，Chart 会把 Y 轴画成 0~1 | 采样点 < 2 时给 `.chart-box` 加 `is-empty`，叠遮罩说明"等待抓取数据" |
| 配置页同一行两个字段的标签永远对不齐 | Bootstrap `.row/.col-md-6` 靠 flex + gutter，**每列是独立流**，左边字段的 `form-text` 高一点就把右列推下去了 | `console.css` 里把 `.config-panel .row` 改成 `display:grid; grid-template-columns:repeat(2,minmax(0,1fr))`，一行两列共享行高；`[class*="12"]` 跨两列；`form-check` 重排成 flex 小方框（16px） |

**错误统计页**

| 项 | 改动 |
| --- | --- |
| 图表类型 | `pie` → `doughnut`，`cutout:'68%'`、`radius:'62%'`（原来 76% 的整块纯青饼在暗底上刺眼） |
| 中心数字 | 写了 `centerText` 插件，在 `chartArea` 中心画「错误总计 + 数字」—— 用 `chartArea` 而不是容器中心，legend 占位后位置仍然准 |
| 描边 | `borderColor:'#0b1119'` `borderWidth:2`：多类时有分隔缝，单类 100% 时也不会是一整块 |
| 图例 | 一律 `position:'bottom'` + `align:'center'` + `usePointStyle`（原来宽屏放右侧，被推到 canvas 最右边，离环很远） |
| 配色 | 9 类换成暗底友好色：`#22d3ee` `#34d399` `#fb7185` `#fbbf24` `#a78bfa` `#4ade80` `#fb923c` `#f472b6` `#64748b`，`.error-type-*` 标签与图表同色、字改深色 `#04161d` |
| 指标密度 | `minmax(150px)` → `minmax(100px)`：1160px 内容宽下 10 个指标正好一行（150px 时只能放 9 个，第 10 个"错误率"孤零零掉到第二行）；字号 24px + `nowrap` 防换行 |

**实测（本机 5199，chromium-1148 无头截图）**

| 检查项 | 结果 |
| --- | --- |
| 编译 | `dotnet build` 0 错 |
| 单测 | 1224 通过 / 0 失败（首次跑 `CookieSessionTests.SetCookie_ThenSave_ThenNewInstanceLoadsIt` 偶发失败一次，重跑即过；该项与本轮前端改动无关，怀疑与后台服务同时占用临时文件有关） |
| 四页渲染 | `/`、`/Home/ErrorStats`、`/Config/Index`、`/Home/Privacy` 全部 200，1440 视口截图 `D:\Work\_run120\final-*.png` |
| 窄屏无横向溢出 | iframe 定宽 390：首页 `scrollWidth=390 / clientWidth=390`，探针报 `over=6` 全是 `.table-wrap` 内的 `.url-table`（`min-width:520`）及其 `tr/th/tbody`，属容器内预期横向滚动 |
| 标题锚点 | 竖条在 4 个页面所有卡片标题左侧、不再压字（第一版曾因 `h2` 未设 `position:relative`，竖条以 `.card` 为基准跑到卡片左边缘） |
| 配置页两列对齐 | 1440 下「最大并发任务数 / 请求间隔」「最大抓取深度 / 超时」两行标签与输入框顶部严格齐平 |
| 环形图 | 中心"2 错误总计"可见，环外径约 165px，`D:\Work\_run120\final-err1440.png` |
| 概览 10 项 | 一行 10 个不换行，`40.00%` 完整显示 |

**踩坑记录**

| 坑 | 事实 | 处理 |
| --- | --- | --- |
| 伪元素竖条压字 / 跑位 | 第一版用 `display:inline-block` + `flex:none`，竖条直接叠在"控""抓""性"上；改成 `position:absolute` 后又跑到卡片左边缘 —— 因为 `::before` 的定位基准是最近的 positioned 祖先，而 `h2` 自己没设 `position:relative` | `h2 / .panel-title / h1` 全部 `position:relative` + `padding-left`，伪元素 `left:0;top:50%;translateY(-50%)` |
| `--window-size` 又一次骗人 | 传 `--window-size=390` 得到的截图看起来右侧全被裁，实际是本机 DPI 125% 让 CSS 视口变成 487，内容按 487 排、画面只有 390 | 仍然用 iframe 定宽 + 页面内探针读 `scrollWidth/clientWidth`，不信肉眼 |
| 图表空态遮罩下方漏一条 | 把 `.chart-box.is-empty` 高度从 260 缩到 200 想让页面紧凑，结果 Chart 的 canvas 仍按 260 建，遮罩只盖住 200，底部露出 60px 没被盖住的 canvas | 空态高度保持 260，只叠遮罩；宽度自适应交给 Chart |
| 指标数字溢出格 | `40.00%` 在 105px 格里 32px/27px/25px 都会顶出右边界（百分比被切一半） | 错误页指标 24px + `white-space:nowrap`；首页 Hero 指标才用 32px（那里格宽 380） |
| 控制按钮在窄屏变一列 | `.hero-actions` 同时是 `.control-panel`（`@media 480` 里设 `display:grid` 两列）和页面内的 `display:flex` —— 页面 `<style>` 在 `console.css` 之后加载，flex 赢，加上 `.btn{width:100%}` 就变成四行 | 在页面自己的 560 断点里显式写 `.hero-actions{display:grid;grid-template-columns:1fr 1fr}` |

> **边界与未验证**：① 只验了 1440 与 iframe 定宽 390 两种宽度，1280 / 1920 / 平板竖屏没实看；② 暗色主题下**没有**做浅色主题切换（`console.css` 现在硬写暗色，`site.css` 仍在但已不被引用）；③ 首页 Hero 里 3 个指标在无数据时都是 `0`，真实跑起来后密集数字的观感（尤其内存 3 位数 + 运行时长）没验；④ 环形图只有 Network 一类（现网 `totalErrors=2` 全是网络错误），9 类真实分布下的分隔缝与图例换行没验；⑤ 扫光 / 呼吸点 / 扫描线三处动效只在截图（静态帧）确认存在，没有录制确认循环是否流畅；⑥ `prefers-reduced-motion` 分支没在真机（系统开"减少动态效果"）下验；⑦ 桌面壳（WebView2）里没截图验证，只在 chromium 里看；⑧ 配置页另外 7 个 tab（域名 / 性能 / 反爬 / 代理 / 存储 / 种子网址 / 字段抽取）只靠统一 CSS 被动对齐，没逐个点开看。

### 7.10.20 四套可切换皮肤：漫画描边 / 纸墨 / 琥珀工业，配色全部收进变量

第 120 项交的暗色霓虹控制台，用户看完回了一句「方向对，再加一个漫画描边风的，或者多来几套可以切换的皮肤」。这一项做的是**皮肤系统**：`<html data-skin="cyan|comic|paper|ember">`，顶栏四个色点一键切，选中的记在 `localStorage`，跨页保持。

**四套皮肤**

| 皮肤 | 底 / 主色 | 线 / 阴影 | 特有动作 |
| --- | --- | --- | --- |
| `cyan`（默认）暗色霓虹 | `#070b10` + 青色主光 `#22d3ee` | 1px 半透明白边、`16px` 圆角、`inset` 高光 | 48px 极细网格、顶部两团青光、顶栏一道扫光、主按钮发光 |
| `comic` 漫画描边 | 米黄纸底 `#f5efe0` + 漫画红 `#e8452f` / 黄 `#ffd93d` | **3px 纯黑描边 + 5px 硬投影**（`5px 5px 0 #14110c`）、`10px` 圆角、零发光零动画 | 14px 网点纸、顶栏双层描边（黑 + 黄 + 黑）、tab 黄底黑框、表头黑底白字、主按钮红底黑字、空图表画成虚线"空白画格" |
| `paper` 纸墨 | 米白 `#f6f3ec` + 墨绿 `#2f7a6b` | 1px 细边 `#e4ded1`、`12px` 圆角、极轻投影 | 44px 细格纸、顶栏半透明磨砂、指标卡浅米底（靠边线分层，不靠阴影堆叠） |
| `ember` 琥珀工业 | 焦黑 `#120d09` + 琥珀 `#f59e0b` | 1px 琥珀色描边、`16px` 圆角 | 卡片描边转暖、指标卡左侧一道琥珀刻线、进度条改成**斜纹条**（`repeating-linear-gradient`）、卡片顶部扫光从青换琥珀 |

**四套皮肤各有自己的"结构性差异"，不是只换颜色**（这是上一项被否掉的教训）：`comic` 换的是**线宽与投影**（3px 黑边 + 硬投影能改掉整个质感）、`ember` 换的是**纹样与描边**（斜纹进度条 + 左刻线）、`paper` 换的是**分层手段**（用细边而不是阴影）。只有换配色不改这类结构信号，才会被一眼判成同一套模板换个色。

**关键改动：把颜色从页面内联样式里挖出来，全部变量化**

第 119/120 项遗留的问题：`index.cshtml` 与 `ErrorStats.cshtml` 的页面级 `<style>` 和 JS 图表配置里硬编码了一堆颜色（`linear-gradient(180deg,#fff,#9fd7e4)`、`#22d3ee`/`#f472b6`、`rgba(255,255,255,.055)`、9 色数组）。**页面 `<style>` 在 `console.css` 之后加载，同特异性下页面赢**，所以皮肤块改不动它们 —— 浅色皮肤下会露出一堆暗色残渣。处理方式：

| 原来写死的 | 现在 |
| --- | --- |
| `.hero` 背景（青色径向 + 白色渐变 + 实底） | `var(--hero-bg)` |
| `.hero-state-text` / `.stat-value` 渐变字 | `var(--num-gradient)` |
| 图表空态遮罩底色 / 文字色 / 扫描线 | `var(--chart-empty-bg)` / `var(--chart-empty-text)` / `var(--scan-line)` |
| 进度条填充 + 外发光 | `linear-gradient(90deg,var(--brand),var(--brand-2))` + `var(--glow)` |
| 日志区底色、分隔线、四级文字色 | `var(--surface-2)` / `var(--border)` / `var(--text-2)` / `var(--ok|warn|danger-soft)` |
| 性能趋势图曲线 / 网格 / 刻度 / 图例 | `--chart-1` `--chart-2` `--chart-fill-1` `--chart-fill-2` `--chart-grid` `--chart-text` `--chart-legend` |
| 环形图 9 色数组 + `.error-type-*` 标签色 | **同一组** `--et-network` … `--et-other`（9 个变量），JS 用 `getComputedStyle` 读同一组值 |
| 存储降级提示条的黄/红 | `cssVar('--warn'|'--danger')` |
| "改完了，清空统计"按钮的玫红内联样式 | `var(--danger-soft)` + `var(--danger)` |

**换皮肤时图表要跟着换，但不能刷新页面**（刷新会把"最近活动"日志清空）：`_Layout` 暴露 `window.cfTheme()` 从 CSS 变量取当前配色，切换时派发 `cf:skinchange` 事件；首页的性能趋势图与错误页的环形图各自监听该事件，重取配色后 `update('none')` 重画（不重建图表、不丢数据）。环形图的类型色映射也从"数组下标"改成"类型名 → CSS 变量名"，后端只返回一种类型时不会串色。

**顺手修掉的四个真实缺陷**

| 缺陷 | 事实 | 处理 |
| --- | --- | --- |
| 暗色说明小字对比度不达标 | `--text-3: #64748b` 在卡片底 `#0b1119` 上实测 **3.98:1**，低于 WCAG 小字线 4.5（第 120 项报告里没单独量这一项） | 提到 `#7a8aa3` → **5.41:1**；主/次/说明三级变成 16.27 / 7.84 / 5.41，层级仍在 |
| `other` 类型标签文字看不清 | 底色 `#64748b` + 浅字 `#e2e8f0` 实测 3.6:1 | 底色改 `#5a6779` + 字改 `#f1f5f9` → **5.25:1** |
| 环形图图例配置被整体替换后丢了圆点 | `updateErrorDistribution` 里直接替换 `legend.labels` 对象，`usePointStyle/pointStyle` 没带上，圆点变回方块 | 替换时把 `usePointStyle:true, pointStyle:'circle'` 一并写入 |
| 环形图在整宽卡片里"像没画完" | 卡片 1150px 宽、`chart-box` 高 340，环直径被高度限制只有 ~200px，左右各空 400px | 新增 `.chart-box-ring { max-width:480px; margin:0 auto; height:340px }`，`radius` 62% → 80%，环直径约 270px |

**对比度实测（交付前跑，不靠肉眼）**

| 组合 | 比值 | 判定 |
| --- | --- | --- |
| comic 主文字 / 卡片 `#14110c` on `#fffdf6` | 18.50 | 舒适（≥6） |
| comic 次级 / 说明 | 11.78 / 7.27 | 舒适 |
| comic 说明字 / 纸底 `#5b5548` on `#f5efe0` | 6.45 | 舒适 |
| comic 主按钮黑字 `#14110c` on `#e8452f` | **4.77** | 达标（白字只有 3.88，所以按钮改黑字） |
| comic 主按钮 hover 黑字 on `#ff5b43` | 6.12 | 舒适 |
| comic `other` 标签黑字 on `#8d8474` | 5.10 | 达标 |
| paper 主 / 次 / 说明 `#17211f` `#4a5a57` `#5c6c68` on `#fffdf9` | 16.23 / 7.15 / 5.44 | 达标以上 |
| paper 说明字 / 米白底 | 4.99 | 达标（原 `#7d8c88` 只有 3.17） |
| paper parse / timeout / other 标签白字 | 5.33 / 5.28 / 5.22 | 达标（原 `#3f8f5a` 3.97、`#a86a00` 4.44、`#7d8c88` 3.51 都不达标） |
| ember 主 / 次 / 说明 on `#17110b` | 15.58 / 8.00 / 5.24 | 达标以上 |
| ember `other` 标签 | 5.75 | 达标 |
| cyan 主 / 次 / 说明 | 16.27 / 7.84 / 5.41 | 达标以上 |

合计 20 项关键组合，**不达标 0 项**（小字线 4.5、自定舒适线 6.0）。

**实测（本机 5199，chromium-1148 无头截图）**

| 检查项 | 结果 |
| --- | --- |
| 编译 | `dotnet build` 0 错（1 个增量警告） |
| 单测 | **1224 通过 / 0 失败**（本轮没动后端逻辑，跑一遍确认没连带影响） |
| 皮肤是否真的切过去 | 探针读 `documentElement.getAttribute('data-skin')` 与实际 `getComputedStyle`：comic 下 `rootBg=rgb(245,239,224)`、`h1color=rgb(20,17,12)`、`h1 fill=rgb(20,17,12)`（渐变字已退回实色）；cyan 下 `h1 fill=rgba(0,0,0,0)`（渐变字仍生效）—— 说明皮肤没有互相污染 |
| 卡片描边按皮肤变 | comic 探针 `card bw=3px bc=rgb(20,17,12) radius=10px shadow=rgb(20,17,12) 5px 5px 0`；paper `bw=1px bc=rgb(228,222,209) radius=12px`；ember `bw=1px bc=rgb(245,158,11,.2)`；cyan `bw=1px bc=rgba(255,255,255,.075)` |
| 进度条按皮肤变 | comic `h=14px bw=2px bc=rgb(20,17,12)`；cyan/paper/ember `h=6px bw=0`（cyan 保持极细，只有 comic 变成粗黑框条） |
| 四页 × 四皮肤 | 16 个组合全部 200，1440 视口截图见 `D:\Work\_run121\f2-*.png`、`final-*.png` |
| 窄屏无横向溢出 | iframe 定宽 390，四套皮肤 `scrollWidth=390 / clientWidth=390`；探针 `over=8` 全是 `.table-wrap` 内 `.url-table` 及 `thead/tr`（`min-width:520`，容器内预期滚动） |
| 皮肤切换持久化 | `localStorage['cf-skin']` 写入后跨页读取，`<head>` 内联脚本在首屏绘制前 `setAttribute`，不会闪一下默认配色 |
| 图表跟随换肤 | 性能趋势图与环形图监听 `cf:skinchange`，重取 CSS 变量后 `update('none')`；环形图类型色与 `.error-type-*` 标签同源（同一组 `--et-*`） |

**踩坑记录**

| 坑 | 事实 | 处理 |
| --- | --- | --- |
| 空图表的虚线框看不见 | 先给 `.chart-box.is-empty` 加 `outline`，截图里没有 —— `::after`（遮罩）是子元素层，`inset:0` + 实底把父元素的 `outline` 整片盖住了 | 虚线改画在 `::after` 自己的 `border` 上 |
| 皮肤块改不动页面内联样式 | 页面 `<style>` 后加载，同特异性下页面赢；`[data-skin=x] .foo` 靠"多一个属性选择器"提特异性才赢，但仍属于两套规则打架 | 治本：页面颜色全部改 `var()`，皮肤只改变量；确实需要覆盖的（卡片 `border`/`box-shadow` 原本带 `!important`）才用 `!important` |
| ember 卡片顶上挂了一条青线 | `.card::before` 是青色扫光，颜色写在 `.card::before` 里，换底色时漏了这一条 | 皮肤块补 `[data-skin="ember"] .card::before` 换成琥珀渐变 |
| comic 顶栏双层描边会挤压内容 | 一开始想给 `::after` 换成分段斜纹，但它绝对定位在 `bottom:-1px` 只有 1px 高，改成 6px 会悬空压住页面标题 | 用 `.app-nav` 的 `box-shadow: 0 3px 0 #ffd93d, 0 6px 0 #14110c` 画在元素外侧，纯 CSS、不占布局、不影响后续元素 |
| 无头截图命令带 `2>$null` 会静默失败 | 同样的 `--screenshot` 命令，`2>$null` 时 exit=0 但文件不生成；改成 `2>&1 \| Out-Null` 就正常写盘 | 后续截图统一 `2>&1 \| Out-Null`，并每次都 `Get-ChildItem` 核对文件长度 |
| `--force-device-scale-factor=1` 让截图完全不落盘 | 加上该参数后 exit=0、无输出、无文件（怀疑与本机 125% DPI 下的 GPU 进程有关） | 不用该参数，改回"窗口尺寸按 125% 放大" + iframe 定宽来保证 CSS 像素准确 |

> **边界与未验证**：① 皮肤切换的**过渡动画**没做（切的一瞬间是硬切），也没验在 `prefers-reduced-motion` 下是否还需要额外处理；② 四套皮肤只在 chromium（1440 / iframe 定宽 390）里看过，**桌面壳 WebView2 里没截图**；③ 环形图只有 `Network` 一类真实数据（`totalErrors=2`），9 类齐全时的分隔缝、图例两行折行、以及 9 种标签在 comic 黑描边下的观感没验；④ `paper` / `ember` 下**表单校验态**（`.is-invalid` 红框、`.alert` 系列）只按 CSS 推断，没在真机上触发一次让后端返回 400 来看；⑤ comic 皮肤的网点背景在 4K / 高分屏下是否显得脏没验；⑥ 四套皮肤的「打印样式」没做（`@media print` 仍是空白）；⑦ 配置页 9 个 tab 里只有「基础」逐个比对过，其余 8 个仍靠统一变量被动跟随；⑧ 皮肤选择没有"跟随系统 `prefers-color-scheme`"这一档，是纯手动。

### 7.10.21 打 1.3.0 安装包并发布：顺带修掉冒烟脚本「误判 + 误杀」

第 98–121 项一直没有进过任何 release（最新一版 `v1.2.0` 停在「界面全中文」那一项）。这次把 1.3.0 打出来发布，并补齐安装包里的说明书。

**版本号策略**：`crawlerframework.iss` 用 `#ifndef MyAppVersion` + ISCC 的 `/DMyAppVersion=1.3.0` 传入，**仓库里没有任何版本号文件需要改**。这样同一个工作区可以打出任意版本，不会出现「代码是新的、安装包写的是旧版本号」。

**两条发布路径，选的是 CI**

| 路径 | 做法 | 结论 |
| --- | --- | --- |
| 本地手工 | `dotnet publish` × 2 → `ISCC.exe` → 手工上传 | 可以用来在本机先验一遍，但上传要 `gh`，本机没装 |
| **CI（用这个）** | `git push origin v1.3.0`，`.github/workflows/release.yml` 自动完成 | 构建 → 打安装包 → **真装一遍冒烟** → 建 release 传资产，12 个步骤全绿 |

CI 的好处不是省事，是**「能打出包」和「装完能跑」被强制绑在一起**：冒烟不通过就不上传、不发布。

**本机先验了一遍，抓到两个真缺陷**

为了不在 CI 上瞎等，先在本地 publish + ISCC + 冒烟跑通。第一次冒烟就挂了：

```
==> 确认壳退出后后端一并退出
Exception: 桌面壳退出后后端 CrawlerMonitor 仍在运行
```

但此时 5180 端口是空的、`TEMP\cf-installer-smoke` 下没有任何残留进程——真正在跑的是我另开的调试后端（`CrawlerMonitor\bin\Debug\net9.0\win-x64\CrawlerMonitor.exe`，监听 5199）。冒烟脚本用 `Get-Process -Name 'CrawlerMonitor'` **全局按进程名**判断，把那个实例算成了这次壳拉起的后端。

同一个错误写法还有第二个分支，危害更大：

| 位置 | 错在哪 | 后果 |
| --- | --- | --- |
| 降级分支（壳起不来时） | `Get-Process -Name 'CrawlerMonitor' \| ForEach-Object { $_.Kill() }` | 在开发机上跑冒烟，会**直接杀掉用户正在用的那个实例**；CI 上因为只有一份，永远暴露不出来 |
| 壳退出校验 | 同上，全局按名字找 | 开发机上有别的实例 → 正常冒烟被判失败；CI 上永远不会撞 |

改法：新增 `Get-BackendProcess -AppDir`，按「进程路径以本次安装目录开头」过滤（`$_.Path` 取不到时按不匹配处理，权限不足不报错）。三处调用全部换掉。

**实测证据（本机，5199 调试实例全程在跑）**

| 检查项 | 结果 |
| --- | --- |
| 改之前 | 冒烟失败：`桌面壳退出后后端 CrawlerMonitor 仍在运行`（实际是 33116 那个调试实例） |
| 改之后 | 冒烟通过，且**那个调试实例一直在跑没被碰** —— 这正好是最强的回归证据：同一台机器上既有干扰源、又通过 |
| 装 → 起 → 健康 | `/health` 200（79 秒，单文件自包含首启要解压） |
| 壳退出后后端 | 后端已随壳退出（5180 释放） |
| 卸载 | 主程序已移除、`crawler_data` 已清空（带 `/DELETEAPPDATA`） |
| 安装包 | `CrawlerFramework-1.3.0-win-x64.exe` **138.9 MB**（publish 460 MB → lzma2 压到 139 MB） |
| 安装包内不能带抓取数据 | 冒烟断言 `crawler_data` 只有空目录、0 个文件 |
| 发布后 CI | run `52888171050`，12 步全 success（含 Smoke test the installer） |
| release 资产 | `CrawlerFramework-1.3.0-win-x64.exe` 145,704,713 B + `SHA256SUMS.txt`，state = uploaded |

**安装版说明书补了第 8 节**（`deploy/installer/使用说明.txt`，186 → 237 行）

用户上一版反馈过「1.1.0 安装后的使用说明不清楚」，所以这次把 1.3.0 的新东西写成人能照着做的七条：换皮肤（四个圆点在哪、记不记住）、CSS 选择器怎么写（给了 `selectorType` + `rule` 的例子，以及「写错会报错、不会被当成没抽到」这个关键区别）、错误统计页从哪三个入口进、socks5 两种写法、429 与超时的两段拆分怎么读、改版提示、桌面壳超时的三种原因。

**踩坑记录**

| 坑 | 事实 | 处理 |
| --- | --- | --- |
| `crawler_data` 删不掉 | publish 出来的目录里有子目录，`Remove-Item -Recurse -Force` 报「目录不是空的」但里面 0 个文件（有进程短暂持有） | 用 `cmd /c "rd /s /q"` 删；两次都成功。冒烟脚本会断言安装后这个目录必须是空的，作为兜底 |
| ISCC 的 `x64` 架构标识已废弃 | 编译警告：`Architecture identifier "x64" is deprecated. Substituting "x64os"` | 不影响产物，官方建议改 `x64compatible`；本次未改（改它要连带验一遍 Windows 10 老版本兼容） |
| 换发布包配置后必须重打 | 只改 `使用说明.txt` 也要重跑 ISCC（约 3.5 分钟压缩），否则发出去的包里还是旧说明 | 改完重打 + **再跑一次冒烟**，保证「发出去的包就是被验过的那个包」 |

> **边界与未验证**：① CI 上跑的是 `windows-latest`，冒烟成功只证明 Windows Server 2022/2025 环境能跑，**没在真实 Win10 / Win11 用户机上静默装一遍**；② 安装包的「未知发布者」SmartScreen 提示无法在本地验证（未签名就是会提示），只能靠说明文档兜住；③ CI 出的包和本机出的包**字节不一定相同**（编译器环境差异），所以只有 CI 那份是「被 CI 冒烟验过的」，本机那份仅用于提前发现问题；④ 桌面壳在真正的「无桌面会话」环境（如 Server Core）下会不会起不来、降级分支是否真能生效，未实测；⑤ 安装包内 `.playwright` 目录只有驱动没有浏览器，装完「动态渲染」会显示 Unavailable —— 这次在本机 `$env:TEMP` 里跑冒烟时它显示 Ok，因为本机全局设了 `PLAYWRIGHT_BROWSERS_PATH`，**不能据此认为用户机上也是 Ok**。

### 7.10.22 把 6 条「未验证」验掉：顺带修出 5 个真缺陷

上一批收尾时列了 6 条没验的账。这一批逐条验，验的过程里撞出 5 个真问题，一并修了。结论如下。

| 上批列的未验证项 | 这次验的方式 | 结果 |
|---|---|---|
| 皮肤切换是硬切，没有过渡动画 | 探针点另一个皮肤圆点，读 `transition-property` / `transition-duration` / 类是否挂上又摘掉 | 已加 120ms 淡入：`transDur=0.12s`，`transProp` 列的是 `background-color, background-image, border-color, color, box-shadow, fill, stroke, opacity`（逐个列，不用 `transition` 简写，免得冲掉 `.card:hover` 的 transform）；点后 `skin-fade` 在场、260ms 后已摘 |
| 只在 chromium 里看的，桌面壳 WebView2 里没截图 | 试过 `WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS` 走 CDP | **仍未验**，见文末边界 |
| 环形图 9 类齐全时的分隔缝、图例折行、9 色标签 | 探针往页面里持续注入 9 类分布（页面自己每 10s 刷新，单次注入会被刷掉） | 9 色环 + 图例折两行（8+1）+ 中文标签，四套皮肤都验了；**paper 的 9 色在这里被判不合格**，已改配色（见下） |
| paper / ember 下表单校验态（红框） | 把一个数字字段改成越界值，走页面自己的 `saveConfig()` 真触发后端 400 | 页面**没有字段级红框**，只有一条 `.alert-danger` 提示条；四套皮肤下都验了对比度；paper 的辅助文字被判不达标，已改（见下） |
| comic 网点在 4K / 高分屏下会不会显脏 | `--window-size=3840,2400` 直接截 | 不脏：网点是固定半径，屏幕越宽点越细，整体偏浅米色，比 1440 下更干净 |
| 没有打印样式 | 本机 `chrome --print-to-pdf` 会挂死（17 个实例全卡），改成把 `@media print` 的内层规则搬到屏幕上取值 | 已有打印样式并验到：导航/皮肤圆点 `display:none`、`h1` 的 `-webkit-text-fill-color` 从 `rgba(0,0,0,0)` 改成 `rgb(17,17,17)`（渐变字不退回实色就是「白字白纸」）、白底黑字、表头浅灰底黑字；**卡片硬阴影没被盖住**，已修（见下） |

这一批修掉的 5 个真缺陷：

| # | 现象 | 根因 | 修法 |
|---|---|---|---|
| 1 | 9 类齐全时 paper 的环形图「糊成一团」 | 一套 `--et-*` 同时当「标签底色（要够深放白字）」和「环形图扇区（要够鲜明）」，为了白字把三个绿压成同一档暗绿 | 按色相均匀重排 9 色（青蓝→绿→红→金→紫→黄绿→橙棕→洋红→灰蓝），白字对比度实测最低 4.73（`config` `#6d7a0f`），全部 ≥4.5 |
| 2 | paper 的辅助说明字偏淡 | `[data-skin="paper"] .form-text/.hint` 被硬写成 `#7d8c88`，在米白底 `#f6f3ec` 上只有 **3.18:1** | 改成与 `--text-3` 同值的 `#5c6c68` = **4.97:1** |
| 3 | 打印出来卡片右边带一道硬影 | print 段的 `* { box-shadow: none !important }` specificity 只有 0，压不住各皮肤的 `[data-skin="paper"] .card { box-shadow: … !important }`（0,2,0） | print 段改用 `html[data-skin] .card/.panel(:hover, ::before)` 抬到 0,2,1 再盖一次，实测 `pCardShadow=none` |
| 4 | 抓了 10 个 URL，首页仍显示 0、已抓取网址空 | 初始化 5 步串在一条 `await` 链上，`DOMContentLoaded` 的 async 没有外层 catch，**前面任一步抛异常，后面全被静默跳过**；「已抓取网址」表只由 SignalR 的 `CrawlCompleted` 逐条插行，没有回溯来源 | 5 步各自包 `safeStep` 互不阻断，并把不依赖连接的 `refreshServerStatus` 提到最前；表格用 `statistics.recentUrls` 铺一次历史（只在空态时铺，不覆盖实时行）。实测 `domTotalBefore` 从 0 变 10 |
| 5 | comic 的黑底表头里字也是黑的，几乎读不出来；页脚「关于」是粉红链接像报错 | 表头填充色被继承链盖回；页脚 `a` 吃的是全局 accent | 表头补 `-webkit-text-fill-color: #fffdf6`；页脚链接改墨色 + 下划线 |

为了验「有真实抓取数据时的观感」，用 `/api/config` 把种子指向本机页面（`http://127.0.0.1:5199/Home/Index`、`allowedDomains=127.0.0.1`、`maxPages=40`、`depth=2`），真跑了一轮：`totalUrls=10`、`recentUrls=8`、内存 13–26 MB。**这一轮还暴露两个口径问题，没改**（见下「边界与未验证」）。

> **边界与未验证**：① **桌面壳 WebView2 里仍未截图**——`omni_device_use` 截桌面壳窗口在本机两次超时（`TASK_TIMEOUT`/`DEADLINE_EXCEEDED`），`WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS` 走 CDP 这条路没试通，所以「四套皮肤在 WebView2 内核里长得一样」仍属推断（WebView2 与 Chromium 同内核，风险低但不等于验过）。② **打印只验了样式，没产出真 PDF**：本机 `chrome --print-to-pdf` 把 17 个实例挂死（已按可执行文件路径精确清掉，没碰用户浏览器），改用「把 `@media print` 规则搬到屏幕」取证，等价于样式正确，但**不等于真实分页/边距/切页位置验过**。③ **图表 canvas 内容不受打印 CSS 影响**：图例文字仍是屏幕配色，在纸上偏淡；要修得加 `beforeprint` 重绘，本批未做。④ **皮肤切换的 120ms 中间态抓不到**：无头浏览器不推进 CSS transition，只验到「过渡属性与时长已生效、类挂上又摘掉」，中间帧像素未取证。⑤ **两个口径问题未改**：`statistics.totalUrls`（累计 URL 数，含仅发现未抓的）与 `/status` 的 `processedCount`（本轮已处理）会写同一个 `#totalUrls` 元素，后写的覆盖前写的 —— 实测同一页面上「已抓取总数 10」与「已处理 0」并列，容易让人以为数据丢了；；另外 `/api/Monitor/statistics` 把 `recentUrls[].downloadResult.content`（整页 HTML）也序列化进响应，实测 185 KB，页面每 5s 拉一次，属浪费。⑥ **4K 只验了布局，没验真机缩放**：用 `--window-size=3840,2400` 模拟，`--force-device-scale-factor` 在本机会静默失败，所以「150% / 200% 系统缩放下的观感」未验。⑦ 抓本地 loopback 页面时 `enableAntiBotDetection=true` 会被判反爬（本轮第一次抓被拦 1 次），为造数据临时关掉；这是启发式判断，不是缺陷，但**内网/本机站点会被误判**这点值得后面单独看。

### 7.10.23 理顺两条口径问题：statistics 瘦投影 + 总数字段分家，顺带验掉 6 条未验证

上一批留了两条「看着像数据丢了」的口径问题，这一批先修它们，再把仍悬着的 6 条未验证逐条验掉。验的过程里又撞出 2 个真缺陷（都在打印路径上），一并修了。

**一、`/api/Monitor/statistics` 把整页 HTML 塞进响应（185 KB / 每 5 秒一次）**

`GetStatistics` 原样返回 `recentUrls`，其中 `downloadResult.content` 是整页 HTML。但全仓只有 `Views/Home/index.cshtml` 消费它，且只用 `url / contentLength / contentType / isSuccess` 四个字段。

修法：加 `ProjectRecent(IEnumerable<CrawlResult>, bool includeContent)` 做瘦投影，只留 `request{url,depth,referrer,method}` 与 `downloadResult` 里 14 个标量字段，`content` 置 `null`；`GetStatistics` 加 `[FromQuery] bool includeContent = false`，需要全文时显式带 `?includeContent=true`。

**刻意不改 `CrawlResult` / `DownloadResult` 模型本身**——那是导出、重放、落库三条链路共用的公共模型，为一个读接口的带宽省事去动它，会把影响面扩散到不该动的地方。这一点写进了方法注释。

实测响应体积：默认 **185199 B → 4412 B**（降 97.6%），`?includeContent=true` 仍可拿 **179528 B** 全文。

**二、`#totalUrls` 被两个不同口径的字段抢写**

`updateStatisticsDisplay`（读 `/status` 的 `processedCount`，本轮已处理）和 `refreshServerStatus`（读 `statistics.totalUrls`，累计含仅发现）都写同一个 `#totalUrls`，后写的覆盖前写的。所以同一屏上会出现「已抓取总数 10」与「已处理 0」并列，像数据丢了。

修法：`processedCount` 只写 `#processedCount`；文案「已处理」→「**本轮已处理**」；「已抓取总数」的 `.stat-label` 加 `title="累计 URL 数，含只发现还没抓的（口径与「本轮已处理」不同）"`。两个口径现在各占一个位置，都留着——它们是两个真实的指标，不该合并成一个。

**三、6 条未验证的验收结果**

| 上批列的未验证项 | 这次验的方式 | 结果 |
|---|---|---|
| 桌面壳 WebView2 里没截图 | `WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS='--remote-debugging-port=9223 --remote-allow-origins=*'` 起壳，`curl /json/list` 拿 ws 地址，PowerShell 用 `ClientWebSocket` 直接发 `Page.captureScreenshot` | **验成了**：1440×900 截图 176041 B，皮肤圆点、渐变状态字、性能趋势真实曲线、「本轮已处理 0 / 已抓取总数 10」、SignalR 最近活动全部与 Chromium 下一致 |
| 打印只验样式、没出真 PDF | **chromium-1148 的 `--print-to-pdf` 挂死**，换 Edge（`msedge.exe --headless=new --print-to-pdf`）7 秒出 115–123 KB | 出了 3 轮真 PDF，并据纸面修掉 2 个新缺陷（见下） |
| 图表 canvas 内容不受打印 CSS 影响 | 真 PDF 成实证 | 环心文字在纸上是浅灰，几乎不可见 → 已修（见下） |
| 9 类齐全时的图例折行/分隔缝/9 色 | 上一批已验（探针注入 9 类） | 无需重验 |
| 4K 网点 | 上一批已验 | 无需重验 |
| 皮肤 120ms 淡入中间帧 | 无头浏览器不推进 transition，抓不到 | 仍不可验，但过渡属性与时长已取证 |

**四、真 PDF 暴露的 2 个新缺陷**

| # | 现象 | 根因 | 修法 |
|---|---|---|---|
| 1 | 打印时 10 个指标卡排成 2 列 5 行，白占半页 | A4 打印视口约 700 CSS px，命中 `@media (max-width:860px)` 的 2 列断点 | print 段把 `.stats-grid` 钉成 `repeat(5, minmax(0,1fr))`，`.stat-value` 17px、`.stat-label` 10.5px，真 PDF 里变成 **5 列 2 行** |
| 2 | 环形图中心的总数在纸上几乎看不见 | **canvas 内容不受打印 CSS 影响**（Chart.js 画在 canvas 上）；先试 `beforeprint → chart.update('none')`，但 **Edge headless 打印不派发 `beforeprint`**，PDF 里环心仍是浅灰 | 环心改成 **HTML 覆盖层** `.ring-center`（`position:absolute; top:44%; pointer-events:none`，`b` 30px 用 `var(--text)`、`span` 12px 用 `var(--text-3)`），删掉 `centerText` 插件、`plugins: []`；屏幕与纸面都从 `--text` 取色，天然跟着皮肤和打印覆盖走 |

补的还有 print 段的变量覆盖：`--text:#111 / --text-2:#333 / --text-3:#555 / --chart-legend:#333 / --surface-solid:#fff` 全部 `!important`。canvas 与 `var()` 消费方需要**变量本身变深**，改单个选择器没用。

> **边界与未验证**：① **`chromium-1148` 的 `--print-to-pdf` 会挂死**（17 个实例全卡，已按可执行文件路径精确清掉、没碰用户浏览器）——本机出 PDF 只用 Edge。② **Edge headless 打印不派发 `beforeprint`**，所以任何依赖 `beforeprint` 的打印适配在本机都验不了；canvas 类内容只能改成「屏幕也生效」的 HTML 覆盖层。③ **WebView2 截图依赖 `--remote-allow-origins`**：不加上这条，`/json/list` 能读但 ws 握手会被拒；`Invoke-RestMethod` 读 `/json` 会超时，要用 `curl.exe`。④ **壳的 WebView2 进程与系统 SearchHost 的 `msedgewebview2.exe` 混在同一进程列表里**（user-data-dir 指向 `MicrosoftWindows.Client.CBS_*`），不能按进程名判断壳的内核是否带调试参数。⑤ **首页打印 PDF 未逐页看过**（只验了指标排布与首页字段，未核分页位置）。⑥ 桌面壳「复用非壳拉起的外部后端时，关壳不会停掉那个实例」这条语义未改，属既有设计。⑦ 抓取配置里 `AntiBot.enableDetection=false`、seeds 指向本机页面，是在造数据的临时状态，发布前需恢复。

### 7.10.24 把上一批列的 5 条未验证逐条验掉：验出 1 个真缺陷并修好，另发现 2 个新缺陷

上一批收尾时留了 5 条没验的账。这一批全部验掉，方式与结论如下。

| 上批列的未验证项 | 这次验的方式 | 结果 |
|---|---|---|
| 首页打印 PDF 没逐页看，分页 / 切页位置未验 | **先发现 `--print-to-pdf` 漏了 `--virtual-time-budget`**，打出来的 PDF 是空数据（「已停止 / 0」）；补上 12000ms 后才拿到有 10 条数据的两页 PDF，逐页看 | 验出**真缺陷：表格横向溢出被裁**（见下）。分页本身正常：第一页 head+hero+指标+趋势+最近活动，第二页网址表 |
| `beforeprint` 相关打印适配在本机验不了 | 两条路：① `Emulation.setEmulatedMedia(print)` + A4 视口 794×1123 + `deviceScaleFactor:2` 截图，看 print 渲染的真实像素；② **先 `clearRect` 清空 canvas，再手动 `window.dispatchEvent(new Event("beforeprint"))`**，读 `toDataURL` 长度变化 | **验成了**：`before:52638 → cleared:19778 → afterBeforeprint:52638`，处理器把清空的 canvas 完整画回来。9 类环形图在 print 渲染下 9 色齐全、图例一行、环心 97 可读 |
| 4K 只验布局没验系统缩放（`--force-device-scale-factor` 静默失败） | 绕开命令行参数，走 CDP `Emulation.setDeviceMetricsOverride` 的 `deviceScaleFactor:2` | 得到 **3840×2160** 真 2x 渲染（不是位图放大，文字边缘锐利），1920 CSS px 布局正常 |
| 抓取配置仍是造数据的临时状态 | 进 `/api/config` 按字段还原，**不整份覆盖备份** | `seedUrls=[]`、`allowedDomains=[]`、`maxPages=1000`、`maxDepth=3`、`requestDelay=0.5s`、`respectRobotsTxt=true`、`enableDetection=true` 全部还原 |
| 桌面壳「复用外部后端时关壳不停它」的语义未改 | 手动在 5180 起一个后端（PID 28460）→ 起壳 → 关壳，全程记录进程表 | **验成**：起壳后无新增 `CrawlerMonitor` 进程（4716、28460 不变）＝确立复用；关壳后 28460 仍存活、5180 仍 200 ＝ 语义与设计一致 |

**修掉的真缺陷：首页打印时网址表横向溢出 180px 被裁**

`.grid-2` 用的是 `repeat(auto-fit, minmax(320px, 1fr))`。A4 打印视口约 700 CSS px，`auto-fit` 算得出 2 列，每列只剩约 **340 px**；而 `.url-table` 有 `min-width: 520px`，于是溢出 **180 px**（CDP 实测 `wrapW=340, wrapScrollW=520, wrapOverflow=180`）。屏幕上 `.table-wrap` 是 `overflow:auto` 有滚动条，纸上没有滚动条，溢出就是被裁 —— 真 PDF 里「状态」列只剩半个字、「类型 / 大小」整列不见。

修法（print 段）：`.grid-2` 钉成单栏 `1fr`；`.url-table` 去掉 `min-width`、`table-layout:fixed`、按 56% / 12% / 18% / 14% 固定列宽；`.table-wrap` 的 `overflow` 改 `visible`；单元格加 `word-break:break-all`（固定列宽后长 URL 必须能断行）。修后真 PDF 4 列完整、8 行数据全在。

**新发现的两个真缺陷（这批没动，因为动的是下载器核心）**

| # | 现象 | 证据 |
|---|---|---|
| 1 | **熔断器开口后仍继续重试** | 日志里同一 URL 先 `Circuit breaker is open for 127.0.0.1, skipping retry attempt (current: 2, consecutive errors: 10)`，紧接着又 `Retrying http://127.0.0.1:1/ (attempt 4) after 8000ms delay`。熔断器的 skip 决议没被下载器的重试循环采纳，退避 2s→4s→8s→16s 一直涨。整轮抓取 128 秒仍未结束，`totalProcessed` 卡在 10 不动，55 次 `Retrying` / 17 次熔断跳过 / 0 次进死信 |
| 2 | **`stop` 不能打断在途的重试退避** | `POST /api/Monitor/control/stop` 在 15 秒时超时；换 70 秒超时才返回 200。语义是「停止调度新任务」，但已进入 `Task.Delay` 退避的那条不会被打断，用户按「停止」要等几十秒 |

这两条的正确修法都要先定设计（熔断开口时直接判终局失败进死信？`stop` 是否要传取消令牌穿透到下载器的退避等待？），涉及 `AdaptiveRetryStrategy` 与 `AdvancedDownloader.DownloadWithRetryAsync` 的协作，与 UI 层的改动不是一个风险量级，所以先记账、下批做。

> **边界与未验证**：① **`--print-to-pdf` 会清空 canvas 且不派发 `beforeprint`**：命令行打印出的 PDF 里，首页趋势图与环形图扇区都是空白。但 print 媒体渲染截图证明 canvas 本身能照常出版，手动派发 `beforeprint` 也证明处理器能把清空的 canvas 画回去 —— 所以真实浏览器 Ctrl+P（会派发 `beforeprint`）路径是正确的，命令行路径验不了。② **Edge 带新 `--user-data-dir` 起 headless 会弹「同步确认」页**（`edge://sync-confirmation-dialog/`）占满视口，必须加 `--disable-sync`；不加时 CDP 连上去读到的 DOM 是空的（`title=""`、`canvas:false`），会误判成页面没渲染。③ **chromium-1148 的 `Page.printToPDF` 会挂死**（与命令行 `--print-to-pdf` 同病），2 分钟无返回；Edge 的 headless 导航在 CDP 下不稳定（`Page.navigate` 后 `Runtime.evaluate` 返回空）。本机做打印取证只能用「print 媒体 + 截图」，出 PDF 只能走 Edge 命令行。④ **`--virtual-time-budget` 是 `--print-to-pdf` 的必需参数**：漏了它 Edge 会在页面 JS 跑完前就打印，出来的是「已停止 / 0」的空数据页面（139697 B），不是真实观感；补 12000ms 后才是 147800 B 的有数据版本。⑤ 9 类环形图在 print 渲染下是**图例一行**（A4 宽 + 小字号），屏幕 1440 下是两行，属正常差异，不是回归。⑥ 修完首页表格后只重打了 `Home/Index` 的 PDF，`ErrorStats` 与 `Config` 的 PDF 未重打（它们的表格列结构不同，未受影响）。⑦ 两个待定语义仍未改：「累积 totalUrls 与本轮 processedCount 是否合并成一个」已拆成两个字段（上一批），「复用外部后端时关壳不停它」确认是设计而非缺陷。

### 7.10.25 把上一批 5 条「据实未验证」逐条验掉：两条旧结论被推翻，另发现 3 个新缺陷

上一批（7.10.24）列了 5 条自认没验透的边界。这一批全部真跑了一遍，结论里有两条与上一批的说法相反——记在这里，避免后面的人继续按错的说法办事。

#### 一、5 条验证结果

| # | 上一批的说法 | 实测结论 | 判定 |
|---|---|---|---|
| 1 | `--print-to-pdf` 会把 canvas 清空，命令行 PDF 里趋势图/环形图必空白 | **不成立**。Edge `--print-to-pdf` 打一个自带绘制的测试页（DOM 标题 + 红块 + 蓝圆 + 白字），PDF 里色块与像素文字全在（81353 B）；ErrorStats 的环形图在真 PDF 里正常出版（140522 B，环心「2 / 错误总计」可读） | **旧结论作废** |
| 2 | Edge 带新 `--user-data-dir` 起 headless 会弹同步确认页**占满视口** | 机制不同但坑仍在：业务页从 t=0 就是 page target，**约 4 秒后追加**一个 `edge://sync-confirmation-dialog/` 的**第二个 page target**（标题「我们现在正在你的所有设备上同步你的浏览数据」）。按「最后一个 page target」取就会取到同步页。带 `--disable-sync` 时全程只有 1 个 target | **机制修正，坑属实** |
| 3 | chromium 的 `Page.printToPDF` 挂死；Edge headless 在 CDP 下 `Page.navigate` 后 `Runtime.evaluate` 返回空 | chromium-1148 的 `--print-to-pdf` **确认挂死**（60 秒未退出，强杀 PID 15464）。但 Edge 的 `Page.navigate` **既不挂死也不断 ws**（`navigateOk: true`）；「返回空」的真因是**旧 `contextId` 在导航后失效**，CDP 返回的是 error，代码把「无 result」当成了「空值」 | **前半属实，后半归因错误** |
| 4 | 只重打了 Home/Index 的 PDF，ErrorStats/Config 未重打，「列结构不同、未受影响」 | 重打后 `err.pdf` 140522 B / `cfg.pdf` 122296 B 各 1 页。**Config 并不「未受影响」**：输入框里的值（10/3/1000/500/30）在纸上是浅灰，几乎不可读 | **误判，见缺陷 ②** |
| 5 | 9 色图例 print 下一行、屏幕 1440 下两行，属正常差异不是回归 | 读 `legend.legendHitBoxes` 的 `top` 去重：屏幕态（canvas 480×340）9 项全部 top=318，print 态（canvas 712×258）9 项全部 top=236——**两边都是 1 行，不存在行数差异** | **旧结论作废** |

第 3 条顺带把 Edge CDP 取证的正确姿势定下来了（前两批踩的坑大多源于此）：

1. **启动时直接带目标 URL**，不要在 `about:blank` 上 `Runtime.enable` 再 `Page.navigate`；
2. 轮询 `/json/list`，等到 page target 的 **`title` 非空**再连 ws（`url` 会先变成目标地址，但文档与执行上下文还没建好，`title` 才是就绪信号）；
3. `Runtime.enable` 后从 `executionContextCreated` 事件里取 `contextId`，并**校验 `origin` 等于目标 origin**；
4. 每次 `Runtime.evaluate` **必须带 `contextId`**，否则落在停在 `about:blank` 的默认游标上（实测：不带时 `title=""`、`location.href="about:blank"`、`typeof Chart === "undefined"`，重试 5 次结果一致）。

另有一条 PowerShell 侧的坑：`ClientWebSocket.ReceiveAsync` 一旦被 `CancellationToken` 取消，连接会进入 `Aborted` 且不可再用——所以不能靠「短超时 + catch break」去轮询事件，要在等自己响应时顺带把事件收进列表。

#### 二、本批新发现的 3 个真缺陷（均未修）

| # | 页面 | 现象 | 根因（已定位到位置） |
|---|---|---|---|
| ① | ErrorStats | 纸上图例几乎看不见，环下方的项只剩极淡的痕迹 | Chart.js 的 legend 颜色是**创建时**用 `cssVar('--chart-legend')` 取的快照（`ErrorStats.cshtml` 的 `initializeChart`/`updateErrorDistribution`）。print 段虽然把 `--chart-legend` 改深了，canvas 不会重新读变量——浅灰 `#94a3b8` 落在白纸上对比度约 2.6:1，低于小字 4.5 的下限 |
| ② | Config | 输入框里的数值在纸上几乎不可读，复选框也几乎看不见 | `console.css` 第 13 行 `:root { color-scheme: dark }`，print 段没有把它切回 light。表单控件因此走 UA 的深色主题（浅色文字），而打印默认不输出背景色 → **浅色文字画在白纸上** |
| ③ | Config | 打印只出「基础」页签的内容 | tab 面板非当前页签是 `display:none`，打印沿用屏幕状态。这一条属于**语义选择**（打印当前页签是合理的），但用户若要打印整份配置就得先点一遍，值得在页面上加一句提示，不算缺陷本体 |

①的修法与 7.10.23 里把环心总数改成 HTML 覆盖层是同一个思路：**能交给 CSS 管的就不要留在 canvas 里**。要么把 legend 换成 HTML（颜色跟着 `--chart-legend` 走，屏幕/打印/换肤自动对），要么监听 `matchMedia('print')` 的 change 事件重设 `legend.labels.color` 再 `update('none')`——前者更彻底，后者改动小但要确认 Edge 打印时该事件真的会触发（本批没验）。

②的修法是一行：print 段加 `:root { color-scheme: light !important }`（或对 `input,select,textarea` 单独覆盖）。

#### 三、一条与打印有关的机制更正

上一批写「打印时 canvas 不会重绘」。实测：**当容器尺寸变化时会重绘**——print 媒体下 `.chart-box-ring` 的 canvas 从 480×340 变成 712×258，Chart.js 的响应式 resize 触发了重绘（`arcOuterR` 122 → 89，`arcX` 240 → 356）。所以准确说法是：**尺寸不变时不重绘，尺寸一变就会重绘**。这解释了为什么环形扇区在真 PDF 里有、而颜色仍是屏幕色——重绘用的是创建时的颜色快照，不是 print 段的 CSS 变量。

#### 四、两个代码缺陷的方案

上一批记账的两个真缺陷（熔断器开口仍重试、`stop` 等退避）已单独出方案，见仓库根 `熔断与停止语义修复方案.md`。查过 `README` 与 `项目结构思维导图.txt`：`retryPolicy.maxRetries` 被 DI 配置覆盖这件事**记过且已修**（`runMaxRetries` + `ApplyRetryPolicy`），熔断在引擎层「开口即判终局」也记过（本文件后文与思维导图均有）；但「下载器内循环要不要采纳熔断结论」「`stop` 要不要穿透到退避等待」这两条**没有既有设计**，属于本方案新增。

补一条容易误判的事实：本批实测里看到的 `attempt 4 / attempt 5` **不是 `maxRetries` 那个坑复发**，而是 `control/start` 没带请求体时 `maxRetries` 取到了配置默认值 3，叠加死信 TTL 重投让 attempt 重新起算。判断这类问题时先看请求体有没有 `retryPolicy`。

#### 五、验收与产物

- Edge 真 PDF 三份：`D:\Work\_run126\home.pdf`（157062 B，2 页）、`err.pdf`（140522 B）、`cfg.pdf`（122296 B）
- canvas 判定页：`canvas-test.html` → `canvas-edge.pdf`（81353 B，6.4 s）；chromium 侧 60 s 未退出，强杀
- 9 色图例几何：屏幕 480×340 / print 712×258，`legendHitBoxes` top 均单一值
- 同步页对照：`--disable-sync` 关=1 个 target、开=2 个 target（第 4.5 秒出现）
- 构建 0 错，单测 1224 通过 / 0 失败，脱敏 460 文件 0 命中

### 7.10.26 打印观感修复：图例改 HTML、Config 纸面可读、按钮不上纸

上一批列出 3 个打印缺陷，本批全修，并验掉 3 条遗留未验证。

#### 缺陷① ErrorStats 纸上的图例几乎看不见

根因不是颜色浅。Chart.js 的 legend 画在 canvas 里，而**真打印引擎不会重绘 canvas**：位图尺寸停在屏幕上那一份（480×316），print 段却把容器改成 712×260，canvas 被拉伸/裁切，紧跟在它下面的内容被挤出可见区。`Emulation.setEmulatedMedia(print)` 会触发 Chart.js 的 resize，所以**模拟 print 的截图看起来完全正常**——这一度把排查带偏。

修法（按用户选定的方向，改 HTML 图例，而非监听 `matchMedia('print')`）：

- `ErrorStats.cshtml`：`plugins.legend` 关掉；canvas 与环心包进 `.ring-canvas`，其下新增 `<div class="chart-legend" id="errorLegend">`；新增 `renderErrorLegend(labels, colors)`，用 DOM 节点拼接而不用 `innerHTML`——未识别的错误类型会把后端字符串带进来。
- print 段把环形图尺寸钉回屏幕值：`.chart-box-ring{height:340px!important;max-width:480px!important}`、`.ring-canvas{height:316px!important}`、`.chart-legend{min-height:24px}`。canvas 不需要 resize，图例就待在原地。

验收：真 PDF 环形居中、环心「2 错误总计」、「● 网络」清晰可读（`fix2-err.pdf`）。

#### 缺陷② Config 纸上输入值不可读

`:root{color-scheme:dark}` 让表单控件按 UA 深色主题出图（浅色文字），而打印默认不输出背景，浅字落在白纸上。print 段变量块加 `color-scheme: light !important`，并补 `input, select, textarea { color:#111!important; background:#fff!important; border-color:#bbb!important }`。

验收：真 PDF 里 10 / 3 / 1000 / 500 / 30 全部黑色可读、有边框白底（`fix-cfg.pdf`）。

#### 缺陷③ Config 长页签把按钮条挤到第 2 页

「只出当前页签」是既有设计（8 个页签同屏打印会互相覆盖），保留。但逐个打 8 个页签时发现新问题：「字段抽取」内容高 814px，操作按钮条被挤到第 2 页，第 2 页只有四个按钮、其余全白。按钮在纸上没有意义，print 段加 `.config-actions { display:none!important }`（按钮条 div 补了该类名，原先是裸 `mt-3`，无法精确选中）。

验收：8 个页签全部 1 页，「字段抽取」由 2 页降为 1 页，内容无裁切。

#### 本批验掉的 3 条未验证

| 上批遗留 | 结果 |
|---|---|
| `matchMedia('print')` 打印时是否真触发 | **不再需要**——方向已改为 HTML 图例，不依赖该事件 |
| Config 其余 7 个页签的打印观感 | 已逐个出 PDF（`D:\Work\_run126\tabs\*.pdf`）。修复后均 1 页，字段与说明可读 |
| 9 色在真 PDF 里的观感 | 已验。`pdf9b.pdf`：9 色环形完整、分隔缝正常、**9 项图例一行放下且全部可读**（网络/解析/反爬/限流/超时/存储/DNS/TLS/其它） |

#### 工具认知更新（重要）

- **Edge 的 `Page.printToPDF` 可用、不挂死**（本批出了 10 份 PDF，72–197 KB）。挂死是 chromium-1148 那个版本的问题，与 CDP 无关。上一批「命令行打印是新实例、注入进不去」的死结由此打开：现在可以先用 `Runtime.evaluate` 注入 9 类数据，再 `printToPDF` 出真 PDF。
- 注入 Chart.js 数据后必须**同时重建 HTML 图例**，否则 PDF 里图例仍是旧的那一项——这是本批第一版 9 色 PDF「图例只有网络」的原因，不是产品缺陷（`pdf9-edge.pdf` 132529 B）。补上重建后 `pdf9b.pdf` 136854 B 正确。
- 逐页签打印脚本 `D:\Work\_run126\tabs.ps1`：切 `.tab-pane` 的 `active`/`show` 类（绕过 Bootstrap JS）后直接 `printToPDF`。副作用是顶部 tab 高亮仍停在「基础」，**这是探针没同步 nav 的 active，不是产品缺陷**。
- `Recv-Cdp` 的内层超时从 5 秒改 120 秒。`Page.printToPDF` 常超过 5 秒，短超时会取消 `ReceiveAsync`，WebSocket 随即进入 Aborted 且不可再用——这一坑此前已记录，本批再次踩到。

#### 仍属实未验证

- 桌面壳 WebView2 里的打印（未截图、未出 PDF）。同内核风险低，但没验过就是没验过。
- 真 PDF 的分页策略由引擎决定，本批只验了「每页签 1 页」，未验超长内容跨页时的表头重复。
- 「字段抽取」的复选框在纸上只有极浅的方框（未勾选态），可辨但不醒目；是否要在 print 段给 checkbox 加边框未做。

### 7.10.27 熔断否决权、停止语义与打印三处收口（第 128 项）

这一批做了两件代码修复和三条打印取证的收口。方案依据是仓库根的 `熔断与停止语义修复方案.md`（第 126 项产出），按其中推荐的 A+B 组合实施。

**① 熔断否决权：熔断打开后不再被"可自动恢复"推翻**

修前 `AdvancedDownloader` 的重试判定只有两个出口：`ShouldRetryAsync` 和 `CanAutoRecover`。`CanAutoRecover` 对 `Network / Timeout / AntiBot` 一律返回 true，于是熔断（连续 10 次错误打开）刚拉起就被兜底逻辑绕过去，熔断形同虚设。

改法是把"要不要重试"从布尔升成三态：

```csharp
public enum RetryVerdict { Allow, Deny, DenyByCircuitOpen }
```

- `AdaptiveRetryStrategy.ShouldRetryAsync` 退化成一行转发 `EvaluateRetryAsync(...) == RetryVerdict.Allow`，5 个既有调用点签名与行为不变；
- 新增 `EvaluateRetryAsync` 承载原方法体，熔断处返回 `DenyByCircuitOpen`；
- `AdvancedDownloader` 主路径与反爬分支都改成 `verdict switch { Allow => true, DenyByCircuitOpen => false, _ => canRecover }` —— **`DenyByCircuitOpen` 不给 `CanAutoRecover` 兜底**；
- 新增只读 `IsCircuitOpen(domain)`，在 `while (retryCount <= maxRetries)` 之前做一次预检，熔断中直接返回 `"域名熔断中，未发起请求"` 并记 `circuit_open`，**一次请求都不打**。`IsCircuitOpen` 只读：不新建字典条目、不累加 `ConsecutiveErrors`，并复用 `CheckCircuitState` 让冷却期满转 HalfOpen 时与决策路径一致。

一个必须记住的边界：**"没有策略"不等于"允许重试"**。两处 `strategy == null` 的默认值最初写成 `RetryVerdict.Allow`，被全量单测当场抓住（`AntiBotDetectionWiringTests` 期望 `ErrorType=="AntiBot"` 实际拿到 `""`）。历史语义是"策略不表态、只由 `CanAutoRecover` 兜底"，默认值必须是 `Deny`。

单测新增 `CircuitBreakerVetoTests`（6 例），其中造"可被 `CanAutoRecover` 兜底"的场景要用连接被断（`internal sealed class DroppingServer`：accept 后立刻 `Close()`），不能用 500/404 —— 后者不进可恢复集合。推进熔断态时用 `currentRetryCount=99` 让 `EvaluateRetry` 直接判 false，可跳过退避等待。

**② 停止语义：卡在退避窗口里的 worker 不再拖住 stop**

修前 `stop` 实测 **21.2 秒**才返回 200。原因是 `Task.Delay(delay)` 不带令牌，worker 卡在 6 秒退避里，`StopCoreAsync` 只能等它自然醒。

修法走"运行态注入"而不是改接口签名（方案明确不动 `IDownloader.DownloadAsync`）：

```csharp
public interface IRunCancellationSink { void ApplyRunCancellationToken(CancellationToken token); }
```

- `CrawlerEngine.Lifecycle.cs` 在 `new CancellationTokenSource()` 之后把令牌注入下载器与重试策略（**两处都要给**：退避一半在下载器、一半在策略内部），`StopCoreAsync` 结束后置回 `CancellationToken.None`，避免已取消的令牌泄漏到下一轮；
- `AdvancedDownloader` 的退避 `await Task.Delay(delay, token)` 与两处 `EvaluateRetryAsync` 都包 `catch (OperationCanceledException)`，返回 `BuildCanceledResult`（`ErrorType="Canceled"`、`IsCanceled=true`）；
- `CrawlerEngine.Workers.cs` 在 `!IsSuccess` 分支最前面判 `IsCanceled` 直接早退：**不计失败、不进死信、不记账**。`DownloadResult.IsCanceled` 带 `[JsonIgnore]`，不进接口响应；`Canceled` 也刻意不进那 9 类错误配色。

修后同场景 `stop` **0.25 秒**返回，`isRunning=false`，日志出现"退避等待被停止请求中断"。单测 `RunCancellationTests`（4 例）。

**③ 打印三处收口**

- **勾选框在纸上几乎看不见**：print 段补 `input[type=checkbox|radio] { -webkit-appearance:none; appearance:none; 14px; border:1.2px solid #333 }`，`:checked` 用 `background:#333 + inset 0 0 0 2px #fff` 画实心块。出真 PDF 确认未勾选=深色空心方框、已勾选=实心块。
- **长表格在纸上整片空白（本批最值钱的一条）**：往"最近错误"表灌 45 行出真 PDF，第 2 页只有卡片标题、表格完全没有。两次误判后定位到真因：print 段上面给 `.card` 设了 `break-inside: avoid`（本意是短卡片不被撕成两半），而 45 行的卡片根本塞不进一页，**整卡被推到第 2 页、又因高于一页被裁掉**。覆盖 `.card / .table-wrap / .table-responsive { break-inside: auto }` 后正常分页，且 `thead { display: table-header-group }` 让**表头在第 2、3 页各重复一次**。短卡片本来不跨页边界，放开这条不影响它们。
  - 中途踩的两个坑要记下：注入脚本第一版拿"占位行"当模板，占位行是 `colspan=6` 的单格 → `cells=1`，表头 6 列却只灌 4 列；更要紧的是**页面每 5s 轮询 `/api/monitor/errors/recent` 会 `replaceChildren` 重绘表格**，注入的行在打印前就被冲掉 —— 先前两版 PDF 字节数完全相同（204987 B）就是这个原因，和 `overflow` 一点关系都没有。取证时必须先掐掉定时器并覆盖 `window.fetch`。
- **`overflow:auto` 仍要放开**：`.table-wrap { max-height:none; overflow:visible }` 保留，纸上没有滚动条，溢出就是被裁。
- **桌面壳 WebView2 里的打印**（此前两批一直没验成）：给壳加环境变量 `WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS=--remote-debugging-port=9223`，配合 `CRAWLER_DESKTOP_APPDIR` 指向后端 `win-x64` 启动，即可用 CDP 接管壳内的 WebView2。`Page.printToPDF` 在 WebView2 里**可用、不挂死**，出的 PDF 与 Edge 同内核结果一致（ErrorStats 单页、环形居中、图例可读；Config 输入值黑字白底、勾选框可辨）。**注意 `Page.navigate` 之后要重新 `Runtime.enable` 并取"最后一个" origin 为 http 的 contextId** —— 取第一个会拿到被废弃的旧上下文，evaluate 回来的还是上一页的 title。

**验收**：构建 0 错；单测 1234 通过 / 0 失败（基线 1224，本批 +10）；真 PDF 取证 4 份（`long-table4.pdf` 3 页含重复表头、`shell-err.pdf` 135816 B、`shell-cfg.pdf` 104495 B、`tabs\parsing.pdf` 184633 B）。**仍未达标并已定位原因的两条**：方案 5.2 的"Retrying ≤6"——熔断阈值是连续 10 次错误，单个 URL 最坏只打 9 次，撞不到阈值，方案又明确"不改阈值"；"一轮 ≤60 秒结束"——拖时间的是重投队列 `deferredTtlSeconds=600` 的既有设计，与本批改动无关。

### 7.10.28 桌面壳打印入口、跨页取证与两条验收线的实测（第 129 项）

这一批是取证批：把上一批列的"据实未验证"逐条验掉，顺带补了壳里缺失的打印入口。

**① 桌面壳原来一个打印入口都没有**

`CrawlerDesktop` 从建壳起就没接过打印：既没有按钮，也没开浏览器快捷键。想留纸质凭证只能截图，或者"在浏览器打开"同一个地址再按 Ctrl+P —— 而已知 `omni_device_use` 截壳窗口会超时，等于壳里根本没法出凭证。

- `MainForm.cs`：新增 `PrintCurrentPage()`，走 WebView2 自带的 `core.ShowPrintUI(CoreWebView2PrintDialogKind.Browser)`；工具条加「打印」按钮，托盘菜单加「打印当前页」。
- `core.Settings.AreBrowserAcceleratorKeysEnabled = true` —— 关掉它键盘就全被页面吃掉，Ctrl+P 到不了壳。
- **API 名字要按版本对**：WebView2 1.0.2903 里是同步的 `ShowPrintUI(...)`，没有 `ShowPrintUIAsync`（编译直接报 CS1061）；另有 `PrintToPdfAsync` 走无对话框直出 PDF。

真发 Ctrl+P 取证：`SetForegroundWindow` → 点内容区拿焦点 → `SendKeys "^p"` → 截全屏。截图 `D:\Work\_run128\ctrlp.png` 显示 WebView2 打印对话框弹出（"打印 · 总数：2 纸张"、打印机列表、纵向、双面打印），右侧预览就是监控页本身。**注意对话框默认带页眉页脚，所以它认为要 2 张纸，而 CDP `printToPDF`（`--no-pdf-header-footer`）是 1 页 —— 这不是回归，是打印选项差异**。

**② 300 行跨页：22 页、表头全重复、行没被撕开**

上一批只验到 45 行 3 页。这次灌 300 行进真 PDF（`D:\Work\_run128\long-300.pdf`，587944 B）：**22 页**，第 2、3、12、22 页逐页抽查，`thead` 每页重复，`tbody tr { break-inside: avoid }` 让行不被页边界切开，末页只剩第 300 行也带表头。第 14 行结束于第 2 页底、第 15 行起于第 3 页顶，无跨页残行。

**③ Config 8 个页签逐份出真 PDF（壳内），并抓到一个打印观感缺陷**

脚本 `D:\Work\_run128\tabs-shell.ps1` 在同一个 CDP 会话里逐个点 `#{pane}-tab` 再 `Page.printToPDF`，并回读 `.tab-pane.active` 的 id 确认切换真的生效（8 个页签 all ok、`实际生效` 全部对上）。

| 页签 | 页数 | 字节 | 结果 |
|---|---|---|---|
| basic | 1 | 104495 | 正常 |
| domains | 1 | 79618 | 正常 |
| performance | 1 | 81051 | 正常 |
| antibot | 1 | 78030 | 正常（未改 CSS 前是 56226，说明当时也踩了下面那条 fade） |
| proxy | 1 | 107563 | 正常，代理地址多行文本可读 |
| storage | 1 | 71972 | 正常 |
| seeds | 1 | 70960 | 正常 |
| parsing | **2** | 184493 | 内容完整，但整块落在第 2 页，第 1 页只剩标题与页签 |

两个要点：

- **打印时 `.fade` 的页签会停在"有 active、没 show"**。bootstrap 要等 `transitionend` 才补 `show`，打印（以及无头渲染）不推进 CSS 过渡，于是 `opacity: 0`，纸上整页空白 —— 这就是 antibot 页签前后字节从 56226 变 78030 的原因。print 段加 `.tab-pane.fade { opacity: 1 !important }` 兜底：纸上只认 `display`，非 active 的 pane 本来就是 `display:none`，不需要靠透明度藏。
- **「字段抽取」多出一张白纸（未解决）**：pane 内容高 795px，加标题页签区放不进一页，整块跳到第 2 页。已试 `.tab-pane { break-inside: auto }` 无效，全库也没有 `page-break-before/break-before` 规则，**真实推页原因未定位**。内容本身完整可读（第 2 页说明了、勾选框、指纹路径、字段表头全在），只是浪费一张纸。
- 取证顺序也要注意：点完页签只等 900ms 就打印会拿到 `没 show` 的中间态，等 2.5 秒才稳定（`tab-pane fade active show`、opacity 1、高 678）。这是取证脚本的时序坑，不是产品问题。

**④ 方案 5.2 两条验收线的实测（结论：不改设计就不可能达标）**

脚本 `D:\Work\_run128\oneurl-probe.ps1`：只给一个必然失败的种子 `http://127.0.0.1:1/`、`maxPages=1`、`maxDepth=0`、`maxConcurrentTasks=1`、`retryPolicy.maxRetries=2`、退避 500ms，看单个 URL 究竟能打几次、会不会熔断。

实测：**一轮 92.4 秒**自然 idle、本轮新增日志里 **`Retrying` 9 次、`熔断` 0 次、`取消` 0 次**，`attempt` 出现 2/3/4 —— 请求次数是 `(1+maxRetries)² = 9`。

- **「Retrying ≤6」不可能达标**：熔断要求连续 10 次错误，而单个 URL 的请求上限是 9，**永远撞不到阈值**（熔断实测 0 次）。方案又明确"不改阈值"，两条约束互斥。要达标只有两条路：下调阈值到 ≤9，或者把两层重试预算合并（`(1+r)²` → `1+r`）。
- **「一轮 ≤60 秒」不能靠这次改动达成**：92.4 秒是既有机制（双层重试 + 重投队列 `deferredTtlSeconds=600`）的固有耗时，退避已经压到 500ms 仍超。要压下去得改重投 TTL 或砍掉一层重试，属于设计变更，不在本批范围。

**⑤ 上一批新写的两条用例原来是 flaky，已修掉**

整包并发跑时出现过两次偶发失败，而且是两个不同用例：

- `CircuitBreakerVetoTests.Download_WhenCircuitOpensDuringRetries_StopsInsteadOfFallingBack`（期望 `Hits==2`，实际 3）
- `RunCancellationTests.Download_WithoutInjectedToken_KeepsHistoricalRetryBehavior`（期望 `Hits==3`，实际 2）

两个都用 `DroppingServer` 造断连并断言**精确的请求次数**。真因是断连在系统里可能被分类成 `Network`（`CanAutoRecover` 返回 true，会走完两层重试预算）也可能被分类成 `ConnectError`（不可兜底，提前收尾）——**分类会随机器负载变，次数就跟着变**。这不是产品缺陷，是把"内部错误分类"当作断言对象造成的测试脆性。

改法：次数断言只留"确实发出过请求"，真正要锁的语义改用确定性断言：

- 熔断用例：电路已开时 `EvaluateRetryAsync` 必须返回 `DenyByCircuitOpen`，且旧签名 `ShouldRetryAsync` 仍为 false（防止 5 个既有调用点漏改）。
- 取消用例：没有注入令牌时 `IsCanceled` 必须为 false —— 这才是这条用例的真意（"没令牌 ≠ 会被当取消"）。

连跑 4 次全量：1234 通过 / 0 失败，四次全绿。

**验收**：构建 0 错；单测 1234 通过 / 0 失败（连续 4 次）；真 PDF 共 12 份（22 页的 300 行一份 + 壳内 ErrorStats/Config 各一份 + 8 个页签 + 1 份模拟 print 截图）。**仍未解决**：parsing 页签第 1 页空白（原因未定位）；壳内 Ctrl+P 会带页眉页脚（用户可在对话框里关）。

### 7.10.29 桌面端启动链：并行拉起 + 骨架首屏（第 130 项）

起点是用户一句"桌面端启动很慢"。先量，再改。

**① 先打点，看清慢在哪**

`startup-probe.ps1` / `startup-probe2.ps1`（`D:\Work\_run130\`）以 100ms 粒度记录：窗口可见 → 骨架页 → 后端进程出现 → `/health` 200 → 真实页首帧。

修前（串行）两次样本：窗口 2.4 s、`/health` 200 在 **10.8 s**（冷启动那一次是 24.0 s），后端进程 **8.9 s** 才出现。

**关键事实：后端本身不慢。** 单独拉起 `CrawlerMonitor.exe` 时，TCP 监听、`/health` 返回 `healthy`、`/ready` 200 全在 **122 ms** 内完成。所以那 10~24 秒里绝大部分不是后端在启动，而是**壳自己在串行地干三件事**：

```
EnsureCoreWebView2Async（内核初始化，4~6 s）
  → await 完成 → EnsureBackendAsync（后端 1.9 s）
  → await 完成 → _webView.Source = AppUrl（页面加载）
```

三段没有任何重叠，用户等的是三段之和；而且后端就绪之前 `Source` 根本不赋值，所以那段时间眼前只有覆盖层上的几行字。

**② 两处改动（`CrawlerDesktop\MainForm.cs`）**

- **并行**：`InitializeAsync` 里先把 `EnsureBackendAsync` 起成一个 Task 不 await，接着做 WebView2 初始化，最后统一 `await backendTask`。两者互不依赖，后端那 1.9 秒可以藏在 4~6 秒的内核初始化里。
  - `EnsureBackendAsync` 是 async 方法，异常都在 Task 里，所以"先起后 await"不会丢异常；WebView2 初始化失败的分支里补了一次 `await backendTask`（吞掉异常），避免留下未观察的任务异常和没人收的后端进程。
- **骨架首屏**：内核一就绪就 `core.NavigateToString(BootSkeletonHtml)`，把覆盖层收起来。骨架是内联 HTML（`NavigateToString` 不加载外部资源），深色底 + 青色 spinner + "正在启动本地服务…"，配色跟监控页的暗色系一致。这样"界面已经出现"不再取决于后端，只有"真实页"取决于后端。
  - 后端失败时 `ShowFailure` 会把覆盖层重新盖上并给出错误文案，骨架不会挡住报错。

**③ 修后实测（并行版，连跑 3 次取中位）**

| 指标 | 修前（串行） | 修后（并行） | 变化 |
|---|---|---|---|
| 窗口可见 | 2.4 s | 0.97–1.42 s | 更快（样本受系统缓存影响） |
| **界面可用（骨架页）** | 无，一路覆盖层到 10.8 s | **1.29–3.26 s（中位 3.2 s）** | 用户提前约 7 秒看到真界面 |
| 后端进程出现 | 8.9 s | 5.6–6.8 s | 提前（并行开始得更早） |
| `/health` 200 | 10.8 s | 8.3–9.2 s | 省约 2 s |
| **真实页首帧** | **10.8 s** | **8.5–9.2 s（中位 8.9 s）** | 省 1.9 s，正好等于后端冷启动时长 |

省下的 1.9 秒与"后端经壳拉起要 1.9 秒"完全吻合，说明并行确实把这段重叠掉了；再往下压就得动 WebView2 内核初始化那 4~6 秒，属于另一个量级的事（关 GPU 合成、换 profile 策略），没在本批做。

**④ 顺手给的一条使用建议（已写进骨架文案）**

壳「关闭」会连后端一起杀，所以每次重开都是完整冷启动。选"最小化到托盘"、或者在对话框里选"否"让服务继续跑，下次开壳会因为 `CandidatePorts` 探到 5180 已健康而直接复用 —— 那条路径是秒开。

**未验证（据实）**：① 只在 Debug 构建上量过，Release / 安装包形态没量（R2R 会更快，但没有数字）；② "从托盘恢复到复用后端"的秒开只按代码逻辑推断，没真跑一次计时；③ 第 1 次测量出现 16.9 s 的离群值（刚 build 完，后端 exe 文件刚落地），3 次稳态样本里没有，但冷机器上的真实数字只能靠用户实际感受。

### 7.10.30 发布形态实测：单文件拖慢启动、两个真瓶颈、复用路径 2.19 秒（第 131 项）

上一批只量了 Debug 构建，Release / 安装包形态、托盘复用路径、以及那次 16.9 秒离群值都标着"未验证"。这一批把三件事都量了，顺手量出两个比上一批更严重的真问题。

**① Release + 安装形态怎么量**

按安装后的真实布局（`{app}\desktop\CrawlerDesktop.exe` + 上一层 `{app}\CrawlerMonitor.exe`）发布到 `D:\Work\_run131\`，**不设** `CRAWLER_DESKTOP_APPDIR`，让壳走自己的"上一级目录"推断。`startup-probe3.ps1` 打点，`-SkipAppDir` 就是这个场景。

**这个顺带证明了一件事**：安装形态下壳能找到后端。上一批说的"开发目录双击壳会报找不到 CrawlerMonitor.exe"确实是**开发目录布局**的问题，不是壳的定位逻辑坏了。

**② 单文件（`PublishSingleFile`）是启动慢的真凶，而且每次启动都要付**

同一份代码，只改打包方式：

| 场景 | `PublishSingleFile=true`（194 MB 一个 exe） | `false`（949 个文件，271 MB） |
|---|---|---|
| 后端独立冷启动（第 1 次，全新落地） | 86.2 s | 44.2 s |
| 后端独立冷启动（第 2 次） | 18.9 s | 1.6 s |
| 后端独立冷启动（第 3 次） | 12.4 s | 1.4 s |
| 壳拉起后到真实页（3 次中位） | 10.5 s | 9.4 s |

两家都"预热过"，但单文件**热了还是 8~19 秒**。原因是大 bundle 里两百多个程序集每次启动都要重新解析加载，且那个 194 MB 文件反复被扫；普通目录只在第一次被扫时慢（44 秒），之后走页缓存就是 1.4 秒。

**结论：发版不再打单文件。** 代价是装完占 271 MB（多 77 MB），换浏览器模式启动快一个数量级。`release.yml` 已改，注释里写了这段实测依据。

**③ 壳那 8 秒：两个真瓶颈**

上一批"并行"之后，真实页仍是 8.9 秒，后端进程要 5.7~6.4 秒才出现。这批用**进程创建时间**（`StartTime`，内核记账，不受轮询延迟污染）重新量，确认不是测量误差，然后从日志时间戳定位到归属：

```
壳进程创建        20:37:22.580
「桌面壳启动后端」  20:37:28.986   ← 5.7 秒全在这之前
后端进程创建        20:37:29.024   ← StartBackend 只用 38ms
```

5.7 秒花在 `EnsureBackendAsync` 开头的**候选端口探活**上。候选是 `[5180, 5000, 配置里写的]`，逐个发 HTTP `/health`，超时 3 秒。实测这台机器上 **5000 端口是"静默丢包"而不是"拒绝连接"**：TCP 连不上也不回 RST，HTTP 探活要等满 2.1 秒，两个候选叠加就是 5.7 秒。

两处改动：

1. **先探 TCP 再发 HTTP** —— 端口没人听就直接跳过，不发 HTTP。`IsPortListeningAsync` 的超时从 700 ms 收到 250 ms（本机回环的结果都在毫秒级返回，拖到超时本身就说明在丢包）。
2. **`Task.Run` 甩到线程池** —— 上一批直接在 UI 线程发起 `EnsureBackendAsync`，它内部每个 `await` 的续体都要排回 UI 线程，而紧接着的 WebView2 初始化正占着 UI 线程，"并行"实际退化成"内核跑完才轮到后端"。

改完：后端进程 5.7~6.4 s → **2.3~4.2 s**，真实页 8.9 s → **6.0~7.1 s**。

**④ 复用已在跑的后端：2.19 秒**

后端先独立起来（模拟"上次关壳时选了否，服务还在跑"），再开壳：

| 指标 | 耗时 |
|---|---|
| 窗口可见 | 874 ms |
| 骨架页可见 | 1424 ms |
| **真实页首帧** | **2186 ms** |
| 壳是否重复拉起后端 | 否（复用生效） |
| 关壳后外部后端存活 | 是（符合既有语义） |

冷启动 6~7 秒 vs 复用 2.19 秒，差的 4 秒就是后端启动本身。所以**想快就用托盘那条路**：关窗口时选"否"，下次开壳直接复用。

**⑤ 16.9 秒离群值的解释**

是真的，而且比预想更极端：**全新落地的 194 MB 单文件，第一次启动 86.2 秒**（Defender 要完整扫一遍 194 MB + 首次解析全部程序集）。同一份文件第二次 18.9 秒、第三次 12.4 秒。第 130 项那次 16.9 秒就是"刚 build 完、文件刚落地"的状态。

去掉单文件后同样是"首次被扫"的代价（44.2 秒），但**只付一次**，之后 1.4 秒。这一条也说明：装完第一次打开慢是系统扫描的账，不是程序在等什么。

**未验证（据实）**：① 本机没有 Inno Setup（装它要装进 C 盘，与"机器上 C 盘只放系统"的约定冲突），所以**没有真装一遍**；安装形态的首启耗时改由 CI 冒烟的 `/health 200（N 秒）` 日志给出，那是 1.4.0 发版时的真数字；② 271 MB 装完占用、以及 Inno 压缩后的安装包体积，要等 CI 打完才有；③ 一次 5000 端口静默丢包的成因没查（可能是某个安全软件），只按"探活别等它"绕过去。

### 7.10.31 后端启动提到 Program.Main：与 WPF 启动同时开始（第 132 项）

上一批之后还剩 6~7 秒，其中骨架页只占 1.4 秒。把时间线拆开看，剩下的缝隙是这一段：

```
壳进程创建 → WPF 启动 + MainForm 构造 → Loaded 事件 → InitializeAsync → 才调 Task.Run 起后端
```

也就是说后端一直要等"整个窗口建好、事件跑到 Loaded"才被放出去。上一批的并行只并行到了 `InitializeAsync` 内部，**没并行到窗口启动那一段**。实测那时后端进程要 2.3~4.2 秒才出现，而它自己冷启动只要 1.4 秒——差的那 2 秒就耗在壳自己的启动上。

**改动**

- `Program.Main` 在 `Application.Run` **之前**就完成三件事：定位后端目录（`DesktopBackendLocator.ResolveAppDirectory`）、建 `BackendLauncher`、`Task.Run` 发起 `EnsureBackendAsync`。这样后端与整个 WPF 启动过程同时进行。
- `MainForm` 新增内部构造 `MainForm(BackendLauncher?, Task<string>?)` 接收这份进行中的任务；无参构造保留（走原路径，自己发起）。`InitializeAsync` 里 `_backendTask ?? Task.Run(...)`：有现成的就用现成的。
- `Application.Run` 外面包 `try/finally`，`finally` 里 `launcher.Dispose()`——窗口没建起来就退出的情况下，后端不能留在后台占着 5180。正常关闭路径上 `MainForm` 已经 Dispose 过，`BackendLauncher.Dispose` 是幂等的。
- 进度文案在 `Program` 那边传的是丢弃版（`new Progress<string>(_ => { })`）：那条文案随后会被骨架页整页盖掉，没必要为它跨线程往一个还不存在的控件上写。

**实测（Release，非单文件，安装形态布局，3 次）**

| 指标 | 第 131 项（Loaded 才起后端） | 第 132 项（Program.Main 起） |
|---|---|---|
| 窗口可见 | 0.8~1.9 s | 0.85~1.31 s |
| 骨架页可见 | 1.4 s | 1.31~1.49 s |
| 后端进程出现 | 2.3~4.2 s | **1.31~2.59 s** |
| **真实页首帧** | **6.0~7.1 s（中位 6.5）** | **3.51~4.85 s（中位 4.03）** |
| 复用已在跑的后端 | 2.19 s | **1.76 s** |

冷启动省下约 2.5 秒。从最初那版（串行、无骨架、Debug）的 10.8 秒算起，三轮下来是 **10.8 → 8.9 → 6.5 → 4.03 秒**。

复用路径也顺带快了一点（2.19 → 1.76 秒）：这条路径上后端早就绪，省的是"等窗口建好才去探端口"那一段。

**没改的地方（有意）**

后端已经就绪时（复用场景），代码仍然先顶骨架页再立刻换成真实页——多一次导航。考虑过加 `if (!backendTask.IsCompleted)` 跳过骨架，但那样会有一帧白屏在骨架和真实页之间，观感上不如多一次导航。这一条保持原样。

**未验证（据实）**：① 只量了 Release 非单文件形态，Debug 形态没重测（Debug 更慢，趋势一致）；② "关窗口选是 → 后端被杀"和"选否 → 留托盘"两条正常关闭路径没有自动化验证（需要点对话框），本批只验了 `reuse-probe.ps1` 覆盖的"外部起的后端关壳不被带走"；③ 真实页 4 秒里剩下的主要是 WebView2 内核初始化（约 2.5~3 秒）加页面首帧加载（约 1 秒），再往下压得动内核，本批没碰。

### 7.10.32 Debug 形态、关闭四路径、4 秒归属（第 133 项）

上一批留了三条"未验证"，这一批都跑掉了，其中第三条把我上一批的说法推翻了。

**① Debug 形态重测（第 132 项代码的 Debug 构建）**

Debug 文件刚 build 完的头几轮会被系统整轮扫描，头两轮出现过 27.7 / 11.1 秒，不算数。稳态三轮：

| 形态 | 骨架页 | `/health` 200 | 真实页首帧 |
|---|---|---|---|
| Release（非单文件） | 1.25~1.82 s | 2.95~3.47 s | **3.57~3.86 s** |
| Debug | 1.76~2.18 s | 4.26~4.55 s | **4.26~5.42 s** |

Debug 比 Release 慢 0.7~1.5 秒，"更慢、趋势一致"成立。差距集中在"骨架→健康"这一段（Debug 的后端进程是未优化的 Debug 构建）。

**② 关闭窗口的四条路径（以前全是"要人点对话框，没法自动化"）**

做法：`PostMessage(hMain, WM_CLOSE)` 触发真正的 FormClosing，再找出 `#32770` 对话框，给它发 `WM_COMMAND` 加控件 ID（`IDYES=6 / IDNO=7 / IDCANCEL=2`）。

两个踩过的坑，都是"差点得出错误结论"的那种：

- **UIAutomation 枚举按钮拿到 0 个**。WinForms 的 `MessageBox` 是 Win32 老式对话框，`FindAll(Descendants, ControlType=Button)` 一个都返回不出来，第一版脚本因此直接"没找到含「是」的按钮"中止。改发 `WM_COMMAND` 才通。
- **只看 `#32770` 会误报**。第一版 `close-external-probe.ps1` 只按窗口类判断，结果在"复用外部后端、本来不该弹框"的场景里报出"弹了对话框"。加了「标题含 CrawlerFramework 且所属进程是该壳」两个条件后，同一场景变成 False。**当时如果就那样写进报告，会凭空造出一个 bug。**

四条路径实测：

| 场景 | 期望 | 实测 |
|---|---|---|
| 壳自己拉的后端，关闭选「是」 | 壳退出、后端被杀 | 壳进程消失、后端 0 个 ✓ |
| 同上，选「否」 | 窗口隐藏、服务继续 | 壳存活、窗口不可见、后端存活 ✓ |
| 同上，选「取消」 | 什么都不做 | 壳存活、窗口可见、后端存活 ✓ |
| 复用外部后端时关闭 | **不弹框**、壳退出、外部后端不动 | 无对话框、壳退出、外部后端存活 ✓ |

**③ 那 4 秒到底花在哪：上一批的归因是错的**

上一批我写的是"内核初始化 2.5~3 秒 + 页面首帧加载 1 秒"。实测分段（Release 稳态）推翻了它：

| 阶段 | 实测 |
|---|---|
| 进程创建 → 内核就绪（骨架页可见那一刻） | **1.25~1.82 s** |
| 骨架 → 后端 `/health` 200 | **1.13~2.22 s** |
| `/health` 200 → 真实页首帧 | **0.39~0.62 s** |

- 内核初始化只占 1.3~1.8 秒（而且这 1.3 秒里还包含壳进程启动与 WPF 初始化，内核本身更少）。
- 页面首帧加载只要 0.4~0.6 秒，不是 1 秒。
- **最大的一块是"等后端就绪" 1.1~2.2 秒。**

所以"再往下压就得动内核"这句话不成立——该动的是后端。后端冷启动本身 1.4~1.6 秒（非单文件、已预热），这段里有 ASP.NET Core 的 DI 装配、EF、若干 HostedService 和启动期"能力自检"（存储 / LLM / 动态渲染 / 插件）。

**下一批的候选方向**（本批没做）：把启动期能力自检改成后台惰性执行、或让页面在后端就绪前就先导航过去由自身轮询补数据，都能把这 1~2 秒削掉，且不用碰 WebView2 内核。

**未验证（据实）**：① Debug 的样本受系统扫描干扰明显，头两轮 27.7 / 11.1 秒仍留在原始数据里，稳态只取了后三轮；② 关闭对话框用的是 `WM_COMMAND`，等价于点按钮，但没有模拟真实鼠标点击的坐标路径；③ 托盘图标双击恢复窗口这条没验（只验了"否"之后窗口确实隐藏、服务确实还在）。

### 7.10.33 启动期能力自检后台化（第 134 项）

上一批把"等后端就绪 1.1~2.2 秒"定位成剩余 4 秒里最大的一块。这一批动的是其中唯一一处同步阻塞 I/O：`Program.cs` 里那句

```csharp
var capabilityReport = app.Services.GetRequiredService<CapabilityProbe>().Probe(forceRefresh: true);
```

它原本写在 `app.RunAsync()` **之前**，而 `Probe` 把四项检查（存储 / LLM / 动态渲染 / 插件）全部放在同一把 `lock (this.gate)` 内同步跑完——存储项要真写一次探针文件、动态渲染项要扫一遍 Playwright 浏览器目录。也就是说端口在干等着不监听，桌面壳就在 5180 上等一个还没起来的 `/health`。

**改法**

- `Program.cs`：先 `capabilityProbe.BeginWarmUp()` 立旗，再 `Task.Run` 后台跑 `Probe(forceRefresh: true)`，日志输出（四条明细 + 一行汇总）跟着搬进后台任务；后台任务整体包 `try/catch`，失败只记一条 warning，不带走进程。
- `CapabilityProbe`：新增 `volatile bool pending` 与 `BeginWarmUp()`；`Probe(forceRefresh: false)` 在 `pending` 为真时**不进锁**、直接返回 `CapabilityReport.Probing`（`Checks` 只有一条「能力自检：后台探测中」，`Status` 因此仍是 `healthy`）；计算段用 `try/finally` 撤旗，中途抛异常也会撤，否则 `/health` 会永久停在占位报告上。
- 占位报告必须是 `healthy`：桌面壳的 `IsBackendHealthyAsync` 只认 `status=healthy`，占位若报 `degraded`，壳会白等满 120 秒超时。`starting` 同理仍不认，所以没走"新增一个 probing 状态"这条路。

两个细节值得记：

- **旗必须先立再放任务**。`Task.Run` 与后续 `/health` 的先后是不确定的，若探活抢在后台任务进锁之前进来，它会就地算一遍，改动等于白做。
- **`pending` 必须能在锁外读**。如果只放在 `lock` 里判断，探活还是会排在那把锁后面等整轮算完——启动那 1 秒只是从"RunAsync 之前"搬到了"第一次探活"，一点没省。

**怎么证明它真生效（A/B 对照）**

只看真实启动的秒数没有说服力：差值在噪声里。所以做了一个注入实验——临时给 `Probe` 加一个由环境变量 `CRAWLER_PROBE_SLEEP_MS` 控制的 `Thread.Sleep`（取证完即删，未进提交），把自检人为拉长 1500 ms，然后比"端口首次 200"的时刻：

| 组 | 自检形态 | 端口首次 200 | 那一刻 `/health` 里的 capabilities |
|---|---|---|---|
| A | 后台（本批） | **2757 / 2755 ms** | `status=healthy`，只有 1 项「能力自检」 |
| B | 同步（改回旧写法） | **4175 / 5186 / 6405 ms** | `status=healthy`，四项已齐全 |

结论很清楚：注入的 1500 ms 在 A 组**被完全吸收**（端口不等它，首次 200 稳定在 2.75 秒，而那一刻自检还没算完，拿到的是占位报告）；在 B 组**被原样加到监听时间上**（首次 200 时四项早已齐全，说明是"算完才开始监听"）。同一台机器、同一份发布、唯一变量是自检同步还是异步。

**真实收益：量不出来（据实）**

去掉注入后重测三轮，**首次 200 时四项已经齐全**（3344 / 2806 / 3331 ms）——说明真实的自检本来就只花几十毫秒量级（写一个探针文件 + 扫一次浏览器目录），它被挪到后台省下的时间落在测量噪声里。最终形态四轮真实启动（Release、安装形态、不设 `CRAWLER_DESKTOP_APPDIR`）：

| 轮次 | 骨架页 | `/health` 200 | 真实页首帧 |
|---|---|---|---|
| 1（新 exe 首跑，离群） | 2.11 s | 10.28 s | 10.28 s |
| 2 | 1.79 s | 3.85 s | **4.42 s** |
| 3 | 1.15 s | 3.55 s | **3.55 s** |
| 4 | 1.21 s | 3.45 s | **3.83 s** |

与第 133 批基线（3.57~3.86 s）在同一区间，**没有可测的改善**。这一项的价值不在"又快了零点几秒"，而在两点：一是端口监听不再被一段同步 I/O 挡着（自检若哪天变慢——比如浏览器目录变大、探针落到网络盘——不会再线性拖慢启动）；二是 `/health` 在自检期间不再阻塞等锁，容器/C 端探活也不会被一次体检拖住。

**未验证（据实）**

① 收益本身没有可测数字，理由是自检太快（见上），不是"测法不对"，但也没做对照实验去量化"自检实际耗多少毫秒"（日志无时间戳，无法从日志切分）；② 注入实验只做了 1500 ms 一档，没做 300 / 5000 ms 的多档曲线；③ 占位期间若能力真有问题，`/health` 会短暂报 `healthy`（几秒内自动纠正），这个"误报窗口"没有做故障注入验证；④ 能力真降级时 `status` 变 `degraded`、而壳只认 `healthy` —— 这是既有行为，本批没改也没验；⑤ 只测了 Release 安装形态，Debug 形态未重测。
### 7.10.34 壳的两条探测规则下沉 + 11 个用例（第 135 项）

第 130~134 项五批全在改桌面壳的启动链，而壳是 `net9.0-windows` 的界面程序集——测试项目引用不了它，这五批的正确性**完全靠手测**，CI 一点都看不到。这一批先把其中最容易判错、判错代价最大的两条规则搬进有测试的库里。

**下沉了什么**

`CrawlerCore.Hosting.BackendProbe`（新增）：

- `IsPortListeningAsync(port, timeout, ct)`——纯 TCP 预检。超时不当作异常，而是结论：探的是本机回环，连上或 RST 拒绝都在毫秒级返回，拖到超时说明这个端口在静默丢包（本机 5000 就是这样），那本来也等于“没人听”。
- `IsBackendHealthyAsync(port, httpClient, ct)`——只认 `/health` **顶层** `status = healthy`。

壳里的两个静态方法改成薄封装（保留 250 ms 上限与进程级 `HttpClient`），`HealthPath` 常量改为引用库里的那份。行为不变。

**顺带钉住一条容易被骗的语义**

旧实现是全文搜关键字：

```csharp
return body.Contains("\"status\":\"healthy\"", StringComparison.OrdinalIgnoreCase);
```

而 `/health` 的 `capabilities` 数组**每一项也带 `status`**。全文搜等于把嵌套值当整体结论——一旦哪天后端给某项填上 `healthy`（或 detail 文案里出现这个词），壳就会把 `starting` / `degraded` 的后端认成已就绪，然后在页面上撞一堆接口错误。现在改成 `JsonDocument` 读顶层字段，非对象、缺字段、非 JSON 一律 false。

据实说明：当前 `CapabilityStatus` 的枚举值是 `Ok / Unavailable / ...`，**不含 `healthy`，所以线上没被触发过**。这是语义收紧与回归保护，不是修一个已发生的线上 bug。

**11 个用例，跑 2 秒**

假后端是本机 `TcpListener` 手写的一次性 HTTP 响应（不依赖 Kestrel、不占固定端口）：

| 用例 | 钉住的行为 |
|---|---|
| `IsPortListeningAsync_ReturnsTrue_WhenSomeoneListens` | 有人监听 → true |
| `IsPortListeningAsync_ReturnsFalse_WhenNobodyListens` | 没人监听 → false，不抛 |
| `IsBackendHealthyAsync_ReturnsTrue_OnHealthyStatus` | `healthy` → true |
| `IsBackendHealthyAsync_ReturnsFalse_OnStartingStatus` | **`starting` → false**（建表期间不能当就绪） |
| `IsBackendHealthyAsync_ReturnsFalse_OnDegradedStatus` | `degraded` → false |
| `IsBackendHealthyAsync_ReturnsFalse_WhenOnlyNestedStatusIsHealthy` | 只有嵌套 healthy、顶层 starting → false |
| `IsBackendHealthyAsync_ReturnsFalse_OnNonSuccessStatus` | 503 即使 body 写 healthy → false |
| `IsBackendHealthyAsync_ReturnsFalse_OnNonJsonBody` | HTML 错误页 → false |
| `IsBackendHealthyAsync_ReturnsFalse_WhenStatusMissing` | 缺顶层 status → false |
| `IsBackendHealthyAsync_ReturnsFalse_WhenNothingListens` | 端口没人听 → false |
| `IsBackendHealthyAsync_IsCaseInsensitiveOnStatus` | `Healthy` → true（沿用旧语义） |

**变异验证：这些用例真能挡住回归**

把 `HasHealthyStatus` 临时改回全文搜关键字，重跑：

```
[xUnit.net] BackendProbeTests.IsBackendHealthyAsync_ReturnsFalse_WhenOnlyNestedStatusIsHealthy [FAIL]
失败!  - 失败: 1，通过: 10，总计: 11
```

立刻变红，说明用例不是摆设。改回后 11/11 全绿。

**真机回归（Release、安装形态、不设 `CRAWLER_DESKTOP_APPDIR`）**

| 路径 | 第 1 轮 | 第 2 轮 | 第 3 轮 | 结论 |
|---|---|---|---|---|
| 壳自拉后端 → 真实页首帧 | 8.73 s（新 exe 首跑） | 3.79 s | **3.60 s** | 与第 133/134 批同区间，探测改动没拖慢 |
| 复用已在跑的后端 → 真实页首帧 | **1.91 s** | **2.25 s** | — | 复用生效（`壳是否重复拉起后端: False`） |
| 关壳后外部后端 | 存活 | 存活 | — | 既有语义未变 |

**未验证（据实）**

① 下沉的只有两条探测规则，`EnsureBackendAsync` 的编排（候选循环、端口被占报错、120 秒超时、进程提前退出）**仍然没有测试**，还是靠真机；② “端口被占用但响应者不是本产品后端”这条报错路径没做成用例（要模拟一个 200 但不是 healthy 的假服务，可以做，本批没做）；③ 本机 5000 端口那种“静默丢包”没有用例——它在别的机器上未必成立，做成用例会变成环境依赖；④ 250 ms 超时上限只在“没人监听”路径上间接覆盖，真正“连得慢”的场景没构造。

### 7.10.35 编排逻辑下沉：四条分支全部可驱动（第 136 项）

上一批留了四条"未验证"，这一批把 `EnsureBackendAsync` 的编排也搬进有测试的库里，四条全部钉住。

**为什么要搬**

`EnsureBackendAsync` 原来长在 `CrawlerDesktop`（`net9.0-windows` 界面程序集），测试项目引用不了。要验它的四条分支，只能靠真机撞：手动占一个端口、或者真的坐着等 120 秒超时。搬进 `CrawlerCore.Hosting.BackendConnector` 后，五件事全成了注入点——端口预检、健康判定、拉起后端、**时钟**、**轮询延迟**。120 秒用假时钟在 30 毫秒内走完。

壳侧只剩接线：候选端口来自 `DesktopBackendLocator`，探测来自 `BackendProbe`，拉起由 `StartBackendForPort` 完成，`Process` 用 `ProcessHandle` 收成"还在不在、退出码多少"。**顺序有意保持原样**：先复用（此时不需要 exe 存在），只有确实要拉起时才去 `LocateBackendExe`——这条顺序本身有用例钉住（复用成功时 `startBackend` 调用次数为 0）。

**新增 8 个编排用例**

| 用例 | 钉住的行为 |
|---|---|
| `ReusesHealthyCandidate` | 候选里有一个健康就复用，不再拉起 |
| `ReusesFirstHealthyCandidateInOrder` | 多个健康时按候选顺序取靠前的 |
| `DoesNotProbeHttp_WhenPortPrecheckFails` | **预检 false 时一次 HTTP 都不发** |
| `Throws_WhenPreferredPortTakenByForeigner` | 偏好端口被占 → 报"已被占用"，不硬启 |
| `ThrowsTimeout_WhenBackendNeverBecomesHealthy` | 拉起后一直不就绪 → 超时，且**假时钟走完 120 秒只用 30 ms** |
| `Throws_WhenBackendExitsEarly` | 拉起后自己退了 → 报出退出码 |
| `ReportsStartedByShell_WhenItLaunchesOne` | 区分"复用"与"本壳拉起的"（决定关壳时带不带走） |
| `ReportsProgress_BeforeLaunching` | 进度文案在拉起之前报出去 |

**四条未验证的验证结果**

**① 编排逻辑仍无测试** → 现在有 8 个用例，四条分支各自可达；超时那条做了轮次断言（120 s ÷ 700 ms ≈ 171 轮，实际落在 170~173），既证明循环在推进假时钟，也证明没有死循环。

**② 端口被占用但响应者不是本产品后端** → 单测 + 真机双证。真机做法：用 `TcpListener` 起一个假服务占住 5180，回 `200` + `{"status":"starting"}`（"有人听"但"不是本产品且未就绪"），然后开壳，用 UIAutomation 读窗口内文本（截图会被全屏窗口挡掉，读不到 WPF 覆盖层）。实测窗口里显示：

```
没能连上本地服务。

端口 5180 已被占用，但响应的不是 CrawlerFramework 后端。
请先关掉占用该端口的程序，再重开桌面窗口。
```

状态栏是"启动失败"，**并且 `是否有后端进程被拉起：False`**——没有硬启，这正是这条规则要防的。

**③ 静默丢包端口** → 拆成两半验：
- *机制层*（与机器无关）：`DoesNotProbeHttp_WhenPortPrecheckFails` 钉住"预检 false 就一次 HTTP 都不发"。换任何机器都成立，因为它断言的是"没发请求"，不是"某个端口很慢"。
- *真机层*：本机 5000 端口实测仍是丢包而非 RST——

| 探测方式 | 三次实测 |
|---|---|
| TCP 预检（250 ms 上限） | 292 / 264 / 258 ms → 几乎每次撞满上限，说明 SYN 无应答 |
| 不预检、直接发 HTTP（壳同款 3 s 超时） | **3618 / 3575 / 2029 ms** |

顺带发现一个比原记录更广的事实：**这台机器上连"没人监听的 5180"都是丢包**（TCP 预检 260 ms，不是毫秒级 RST）。所以 250 ms 上限不是给 5000 一个端口开的特例，而是每个候选端口都会走满——两个候选 500 ms，换成不预检就是 4~7 秒。第 131 项省下的那 5 秒，机制在这里被量化了。

**④ 250 ms 上限、"连得慢"的场景** → 用"塞满监听队列"真实构造：`TcpListener.Start(backlog: 1)` 后发起 8 个不读不关的连接，队列立刻满（实测 1 个就够），后续 connect 排不进去。三次实测 probe 返回 `false`、耗时 **252 / 265 / 252 ms**。断言已从"耗时上界"提升为"队列塞满时必须返回 false 且耗时落在 200~2000 ms"。

**真机回归（Release、安装形态、不设 `CRAWLER_DESKTOP_APPDIR`）**

| 路径 | 结果 |
|---|---|
| 壳自拉后端 → 真实页首帧 | **3.996 / 3.818 s**（与 133–135 批同区间，编排改写没拖慢） |
| 复用已在跑的后端 → 真实页首帧 | **2.410 s**，`壳是否重复拉起后端: False` |
| 关壳后外部后端 | 存活（既有语义未变） |

**未验证（据实）**

① 真机只演了"偏好端口被别的程序占着"这一条，`TimeoutException` 与"进程提前退出"两条只有单测、没有真机（要在真机上造这两条得让后端卡住或中途崩溃）；② 静默丢包的量测依赖本机当前网络栈行为，换了机器可能变成 RST——所以用例只钉"不发 HTTP"，不钉"某端口很慢"；③ 候选顺序取自真实配置文件的那条路径（配置里显式写一个 5180 以外的端口）依旧只有第 131 项的近似验证，本批没重做。

### 7.10.36 打 v1.4.1：真实数据下把两个口径验实（第 137 项）

132–136 五批全部验完却都还没进包，这一批把它们打成 `v1.4.1` 发出去；顺带把「两个口径」在**有真实数据**时验了一遍。

**先纠正一处我自己的记错**

上一轮我说"下一批把两个口径理顺"，其实这两个问题在第 123/124 项就已经改完了——`index.cshtml` 里 `#totalUrls` 只由 `statistics.totalUrls` 写（第 552 行），`#processedCount` 只由本轮已处理数写（第 648、708 行），`/api/Monitor/statistics` 也早已默认走瘦投影。思维导图里那条"两个口径没改"的记录停在更早的批次，我照它说话，说错了。

所以这一批不是改代码，是**补真实数据下的取证**——之前只在空数据态看过，空态下两个数字都是 0，抢写与不抢写看不出区别。

**造一轮真数据**

`/api/config` 把种子指到本机三个页面（`/Home/Index`、`/Config`、`/ErrorStats`），`allowedDomains=127.0.0.1`、`maxPages=40`、`depth=2`，反爬检测临时关掉（抓 loopback 会被启发式判成反爬）。跑两轮，落库 7 条，其中 5 条是 40~64 KB 的真 HTML。

**取证一：两个数字同时存在且互不覆盖**

用 CDP 直接读页面元素的文本，不是看图猜：

| 时刻 | `#totalUrls` | `#processedCount` | `#errorCount` |
|---|---|---|---|
| 上一轮结束后 | **7** | **5** | 1 |
| 第二轮抓取中（实时推） | **7** | **10** | 2 |
| 第二轮结束后 | **7** | **10** | 2 |

这是最硬的证据：抓取中 `processedCount` 涨到 10、`totalUrls` 停在 7，**两个数并存**。如果它们还共用同一个元素，屏幕上只可能剩一个（后写的覆盖前写的）。

顺带把两个口径的真实关系看清了：`totalUrls=7` 是**落库成功**的页数，`processedCount=10` 是本轮调度器**尝试处理**的次数（含重试/去重）。所以会出现"处理了 10 条、总数只有 7 条"，不是丢数据。

**取证二：瘦投影在真实数据下省了多少**

同样 5 条本机页面（正文合计 219 KB）：

| 请求 | 字节数 | 正文 |
|---|---|---|
| `GET /api/Monitor/statistics`（默认） | **2,851 B** | `content: null` |
| `GET /api/Monitor/statistics?includeContent=true` | **162,452 B** | 带全文 |

差 **57 倍**。第 123 项当时是估"满 10 条 185 KB"，这次是实测。

**取证三：四套皮肤在真实数据态长什么样**

之前四套只在空数据态看过，用户明确说过"真正该考的是有数据时"。这次四套各拍一张完成态（`home-{cyan,comic,paper,ember}-done.png`），外加一张抓取中的（`home-cyan-running.png`，趋势图有上升段）。

**顺带暴露的观感问题（本批没改，据实记录）**

1. **`totalUrls` 落后于 `processedCount` 时看着反直觉**：屏幕上「已抓取总数 7」旁边写着「本轮已处理 10」，第一眼像"处理了 10 条却只存了 7 条"。`title` 上已有口径说明，但一眼看不出。可选修法：把「已抓取总数」的副标改成「已落库 7 条」这类更明确的话。
2. **抓取结束后按钮仍可点「停止抓取」，状态却已显示"空闲"**：页面状态与按钮可用性不同步。
3. **进度条在"空闲"时可能是 100% 满色**：看不出是"做完了"还是"卡住了"。
4. **「最近活动」在页面后开时永远是"暂无活动"**：「已抓取网址」能从 `statistics.recentUrls` 铺历史，活动日志没有回溯来源，只有 SignalR 实时推来的行。
5. **暗色（`cyan`）皮肤下表格正文偏暗**：5 行网址读起来比 `paper` 吃力。
6. **趋势图两条线共用一根 Y 轴**：内存 6~23 MB 与"已抓页面数" 5~7 在一个轴上，后者被压在底部变成一条贴底的直线，几乎读不出变化。

**发版**

版本号策略不变：仓库里没有版本号文件，`crawlerframework.iss` 用 `/DMyAppVersion=` 从 tag 传入，所以只改两处面向用户的话——`release.yml` 的 notes 加「1.4.1 新增」段、`deploy/installer/使用说明.txt` 加第 9 节。

本机仍然**没有 Inno Setup**（装它要进 C 盘，与"机器上 C 盘只放系统"冲突），所以安装包只能由 CI 打。推 tag `v1.4.1` 后由 `.github/workflows/release.yml` 完成：publish → ISCC → 校验和 → **真装一遍冒烟** → 建 release 传资产。

**未验证（据实）**

① 安装包**没在本机装过**——没有 Inno Setup，所以"装完能跑"只能由 CI 的冒烟步骤保证，本机的全部实测都跑在 `D:\Work\_run131\pub_nosf\`（同一份发布产物，但不是安装器装出来的）；② 2,851 B 与 162,452 B 是**本机 5 条页面**的数字，换成别的大小分布会变，比值不是常数；③ 观感问题 1–6 是看图与读 DOM 得出的判断，**没有一条做了像素级或对比度测量**；④ 四套皮肤只拍了首页，`ErrorStats` / `Config` 在真实数据态下的观感没拍。
### 7.10.37 真实数据态才暴露的三件事：文案口径、活动无追溯、两条线抢一根轴（第 138 项）

上一批发 `v1.4.1` 时在真实数据态下记了 6 条观感问题（7.10.36 末尾），没改。这一批收掉其中
真正影响"读数"的 3 条：①「已抓取总数」这个叫法看着像"处理过多少条"，与旁边的「本轮已处理」
放在一起读会读反；②页面后开时「最近活动」永远是空的；③趋势图内存（MB）和"已落库页面数"
共用一根 Y 轴，后者被压成贴底直线。剩下 3 条（停止按钮与空闲不同步、空闲进度条满色、cyan
下表格正文偏暗）留给下一批，理由在末尾。

**① 文案：`已抓取总数` → `已落库页面`**

只改标签和 `title` 不够——真正的问题是**口径没有单一来源**。这一批把活动文案也一起统一：
「最近活动」里每条行的措辞现在由前端一个 `activityText(kind, o)` 生成，实时推来的和回溯历史
用同一份措辞，不会出现"同一种事件两种说法"。

| 字段 | 口径 | 实测同时存在的值 |
|---|---|---|
| `已落库页面`（`#totalUrls`） | 存储里**成功落库**的页面数 | 7 |
| `本轮已处理`（`#processedCount`） | 调度器这一轮**尝试处理**的次数（含重试/去重） | 5 |

两个数在屏幕上并存且不覆盖（同一屏出现 7 与 5），这是口径分离的硬证据。

**② 「最近活动」补上回溯：`ActivityJournal` 环形缓冲**

SignalR 只推"从现在起"发生的事，页面后开就什么都没有。新增
`CrawlerCore\Monitoring\ActivityJournal.cs`：

- `ActivityEntry(At, Kind, Url, Detail, Message, ContentLength, Count)` —— 字段做成**结构化**的，
  不是成品中文句子。文案只有一份、在前端渲染，于是历史行与实时行必然同一措辞。
- `ActivityJournal(capacity)`：`DefaultCapacity = 200`、`MinCapacity = 1`，`lock` 保护，
  满了覆盖最老的一条，`Recent(top)` 返回**时间升序（最老在前）**，`top <= 0` 回空。
- 为什么要可测：这笔账是"进程内、有上限、会绕回"的状态，正好属于 135/136 两批下沉的那类
  `CrawlerCore` 逻辑——壳侧无单测覆盖（见 7.10.33），所以这段必须是纯库代码才好验。

`CrawlerEventBroadcaster` 构造加第 4 参 `ActivityJournal journal`，四路事件各写一条：
`completed`（带 `ContentLength` 与 `DiscoveredUrls`）、`error`（`Detail` 取
`ErrorClassifier.Classify(0, msg)`，与广播的 `errorType` 复用同一变量）、`discovered`
（`Url = SourceUrl`、`Count = AddedUrls`）、`status`（`Detail = 上一状态`、`Count = 当前状态`）。

新端点 `GET /api/Monitor/activity/recent?top=60`：`Math.Clamp(top, 1, Capacity)`，返回
`{entries, available, capacity, total}`；Journal 未注册时 `available=false` + `Note`，异常走
`ErrorResponses.Fail`。前端 `loadActivityHistory()` 只在 `#activityLog` 还没有 `.log-entry` 时
铺历史（否则实时行在前、历史在后，时序就反了），末尾追加一条 `.log-note` 脚注
「以上 N 条是本进程启动以来的回顾（最多保留 M 条）」——**让人知道这是有上限的回顾，不是全量审计日志**。

实测：全新浏览器 profile（不带登录态、不带缓存）打开页面，拿到 **13 条历史 + 脚注**，
`logLines=14`（13 历史 + 1 脚注）。kind 分布 completed 5 / discovered 5 / status 3。

**顺手修掉一处"0 B"**

`CrawlCompletedEventArgs.ContentLength = parseResult.Content?.Length ?? 0`
（`CrawlerEngine.Workers.cs:499`）：正文不在内存里时就是 0，历史行于是全写成
「完成：… · 0 B · 发现 N 个链接」。**0 B 不是"这页是空的"，是"这个事件没带大小"**。改成
`len > 0` 才显示大小段——判不出就不说，比说错强。

**③ 趋势图拆双轴**

内存 6~23 MB、已落库页面 5~7，量纲差一个数量级，共轴时后者是一条贴底直线。给页面数单独一根
右轴（`yAxisID:'y1'`、`position:'right'`、`beginAtZero`、`grid.drawOnChartArea:false` 避免两根
网格糊成一片、`precision:0`），两根轴各自从 0 起。

实测 DOM：`axisLeftMax=16`（内存轴）、`axisRightMax=7`（页面轴）、`axisRightTicks=8`（0~7 八档）。

**双轴带来的新问题（当场修掉）**

第一版让页面数线也 `fill:true`。结果它贴着右轴顶时，填色把**整块绘图区**糊成一片粉橙色，
把内存线压在下面——观感比原来单轴更差。改成 `fill:false`：**计数用线，不用面积**（面积填充
暗示"累计量"，与"现在存了几页"不是一个意思）。同时把两根轴的 `title` 去掉，左/右轴各指什么
改由面板副标说明——轴标题竖排在边缘，占的是数据区的宽度。

**单测**

`CrawlerCore.Tests\Monitoring\ActivityJournalTests.cs`，11 条：空态、升序、只取最新、满容量
丢最老、`top` 超界 clamp、`top<=0` 回空、容量下限 clamp 到 1、`Record(null!)` 被忽略、
四线程并发不丢条、环形绕回后最新一条正确。全量 **1265 通过 / 0 失败**（1254 → 1265）。

有一条最初写错了：我断言"并发后时间戳单调不减"。环形缓冲按**写入顺序**存，并发下时间戳必然
乱序——是断言错了，不是实现错了。改成"最新一条紧跟下一次写入 + 50 条互不重复"。

**未验证（据实）**

① 四套皮肤**只在 1280×960、dpr 1** 下拍过完成态，窄屏与高分屏没看；② 打印样式这一批没碰，
双轴图在纸上什么样没验（第 129 项已知 canvas 内容不受打印 CSS 影响）；③ 活动历史只验到
"本进程内"，**重启进程后历史清空**是设计如此，但"用户是否期望跨重启保留"没确认；
④ 13 条是本机造数据（3 个种子页、`maxPages=40`）产生的量，真实站点跑久了会不会把 200 条
写满、写满后滚动观感如何，没验；⑤ 剩下 3 条观感问题未改，见下。

**这一批没动的 3 条（留给下一批）**

1. 抓取结束后按钮仍可点「停止抓取」而状态已显示"空闲"——页面状态与按钮可用性不同步。
2. 空闲时进度条可能 100% 满色，看不出"做完了"还是"卡住了"。
3. `cyan` 下表格正文偏暗（对比度未测，只凭肉眼）。

这三条都属"状态机与视觉反馈的一致性"，适合一批一起改，与上面三条"读数"问题不是一类。
### 7.10.38 一条 404 日志被当成 bug：级别按"谁的责任"定，不按"结果好坏"定（第 139 项）

上一批收尾时用户贴来一段日志：

```
fail: CrawlerFramework.CrawlerDownloader.AdvancedDownloader[0]
      Download failed for http://127.0.0.1:5180/ErrorStats (attempt 1)
      ...DownloadException: HTTP error: NotFound
```

这段日志里其实叠着两件事，一件是我的错、一件是产品的错。

**第一件（我的错）：路径写错，不是爬虫的问题**

`ErrorStats` 是 `HomeController` 里的**一个 action**（`HomeController.cs:90`），不是控制器名。
默认路由是 `{controller=Home}/{action=Index}`，所以正确地址是 `/Home/ErrorStats`，根路径
`/ErrorStats` 根本没有控制器能匹配。实测：

| 路径 | 状态码 | 响应体 |
|---|---|---|
| `/ErrorStats` | **404** | **0 B** |
| `/Home/ErrorStats` | 200 | 44,708 B |
| `/Config`（`ConfigController`，走约定路由） | 200 | 65,577 B |

对得上的细节：上一批截图里表格中的 `43.66 KB` 正好 = 44,708 / 1024，那是 `/Home/ErrorStats`；
`errorCount=1` 的唯一一条就是被我写错的 `/ErrorStats`——它自己没抓到，但爬虫从首页的
「错误统计 →」链接发现了正确地址，下一层抓到了，所以面板上看着"两个都在"。

`seed-config.ps1:21` 的种子已改成 `/Home/ErrorStats`。

**顺带：这段日志反过来证明第 85 项的修复在生效**

日志里只有 `attempt 1`，没有 `attempt 2` / `attempt 3`。第 85 项之前，404 会在下载器内部被
重试两次（三倍流量换同一个 404）；`AdvancedDownloader.cs` 那道"抛异常路径上的状态码可重试判定"
把它拦在了第一次。单独跑一轮验证：`runtime.http = 1`、`recent` 里只有一条 404、没有落库。

**第二件（产品的错）：失败记成了错误级，看着像我们自己坏了**

站点回 404 是它在正常回答"这里没有这个页面"，重定向链不成立是站点配错了循环——这两种都不是
"我们的请求没走通"。但 `catch` 里先无条件 `LogError`、再判断能不能重试，顺序决定了这类结论
必然被打成 `fail:`。在默认日志级别（`Information`）下，`fail:` 是唯一会让人坐起来看的颜色，
于是"种子写错了一个路径"看起来像"爬虫崩了"。

改法：`catch` 里先判一次责任，再决定级别。

```csharp
if (this.IsDeterminedFailure(ex))   // 站点已给出确定结论
    logger.LogWarning(ex, "Download failed for {Url} (attempt {Attempt}): 站点已给出确定结论，不再重试", ...);
else
    logger.LogError(ex, "Download failed for {Url} (attempt {Attempt})", ...);
```

`IsDeterminedFailure` 的判据必须与重试判据**同源**，所以它直接复用 `HttpStatusPolicy.IsRetryable`，
不给 404 写硬编码特例：

- `RedirectChainException` → 确定失败；
- `DownloadException { StatusCode: int sc }` 且 `sc > 0` 且 `!IsRetryable(sc, 本轮白名单)` → 确定失败；
- 其余（网络抖动、TLS、超时、反爬、状态码 0）→ 仍是错误级。

同源这件事不是洁癖：用户把 404 列进 `retryableStatusCodes` 时，它就该真的重试，级别也得跟着回到
`fail:`——否则会出现"一边在重试、一边在日志里说不再重试"的自相矛盾。这一条单独写了用例钉住。

**单测**：`CrawlerCore.Tests\Downloader\DownloadFailureLogLevelTests.cs`，3 条，用一个只记录
级别的 `RecordingLogger` 断言：

| 用例 | 期望 |
|---|---|
| 404（默认黑名单判据） | 有 `Warning`、无 `Error`；服务端只被打 **1** 次 |
| 500（可重试） | 有 `Error`、无该条 `Warning`；被打 3 次 |
| 404 + 白名单 `["404"]` | 有 `Error`（回到可重试）；被打 3 次 |

全量 **1268 通过 / 0 失败**（1265 → 1268）。

**真机取证**

后端 `Logging.File.Enabled=false`（只写控制台），所以把 `Start-Process` 的 stdout 重定向到
`D:\Work\_run139\backend-console.log` 再抓。种子只留 `/ErrorStats` 跑一轮：

```
warn: CrawlerFramework.CrawlerDownloader.AdvancedDownloader[0]
      Download failed for http://127.0.0.1:5180/ErrorStats (attempt 1): 站点已给出确定结论，不再重试
info: HTTP 404 for .../ErrorStats is not retryable under the current policy, skip in-downloader retries
```

级别统计：`fail: 0` / `warn: 11` / `crit: 0` / `info: 93`。改动前这条是 `fail:`，现在是 `warn:`。

**未验证（据实）**

① 真机只造了 404 一种确定性失败；`405/410/422` 走的是同一条判据，但没有各自跑一遍；
② "其余仍是 `fail:`" 这一点由单测（500 用例）与代码路径保证，**真机这一轮没有产生任何非确定性
失败**（`fail: 0`），所以"真机上错误级还在"没被实测；
③ 文件日志（`Logging.File`）这轮没打开，取证走的是 stdout 重定向——两者用同一个 `ILogger`，
但文件 sink 的格式与级别过滤没验；
④ 这一轮 `processed=7` 仍不是干净实验：后端从 `crawler_data` 恢复了历史 `url_states` 队列，
7 条里混着上一批的 URL。
### 7.10.39 让界面说的每句话都是真的：按钮、进度条、队列数、正文亮度（第 140 项）

7.10.37 末尾留了三条"状态机与视觉反馈不一致"的问题，这一批收掉。收的过程中又挖出第四条：
`队列中 0` 从来没人写。四条都属同一件事——**界面在说假话**。

**① 按钮状态不同步**

抓取结束后状态写着「空闲」，「停止抓取」却还亮着、还点得动。点下去服务端只能回一句"没在跑"，
用户看到的却是"点了没反应"。

原来四个按钮是无 `id` 的裸 `onclick`，没有任何可用性逻辑。现在：

- 加 `#btnStart` / `#btnPause` / `#btnResume` / `#btnStop`；
- 一张 `controlAvailability` 矩阵，键是状态名、值是四动作的布尔：

| 状态 | 开始 | 暂停 | 继续 | 停止 |
|---|---|---|---|---|
| Idle / Stopped / Completed / Error | ✅ | — | — | — |
| Running | — | ✅ | — | ✅ |
| Paused | — | — | ✅ | ✅ |
| Stopping | — | — | — | — |

- 运行时**不开「开始抓取」**：`control/start` 的语义是"开新一轮"，运行中点它会把正在跑的这轮
  静默换掉。
- 禁用时用 `title` 说明原因（"这一轮已经结束，没有可停的"），别让人猜。
- 点击瞬间先按住自己：`stopCrawler` 立刻置成 `Stopping` 视觉防连点，失败再退回原状态。

**② 进度条分不清"跑完"和"卡住"**

原算法 `processed / (processed + discovered)`：队列抓空时 `discovered = 0`，于是**刚跑完就是 100%
满色**，与"卡在 100% 不动"长得一模一样。

改成三态，由 `data-state` 驱动：

| 状态 | 宽度 | 样子 |
|---|---|---|
| `running` | 真实百分比 | 原发光渐变 |
| `paused` | 停在原处 | 琥珀渐变，别看着还在前进 |
| `done` | 100% | **降饱和 + 细斜纹 + 不发光** |
| `idle` | 0% | 空槽 |

图例右侧加一格状态字（「38%」/「已暂停在 38%」/「本轮已结束」/「尚未开始」）。
四套皮肤各保留自己的结构信号：comic 是灰绿斜纹 + 2px 黑描边、paper 是木纹斜纹、ember 是深琥珀
工业斜纹，只把"结果态"从"进行态"里分出来，不强行统一成一条青色斜纹。

**③ 正文偏暗**

`cyan` 下表格正文原来硬编码 `#b9c5d6`，两张表的主要内容是 URL 与状态值，属于要逐字看的，读着发灰。
提到 `#dbe4f0`。`ember` 单独给暖色 `#cdbba6`——冷灰落在暖琥珀底上显脏。

**④ 顺手挖出来的：「队列中 0」是写死的**

`#queuedCount` 全项目只有一处出现：HTML 里那个 `<b id="queuedCount">0</b>`。**没有任何 JS 写过它**，
所以那一格永远是 0，而 `statistics` 里本来就有 `QueueLength`。接上了。

**真机取证**（CDP 读 DOM，不是看图猜）

抓取中（`requestDelay=3s` 拖慢以捕捉运行态）：

```json
{"status":"运行中","buttons":{"start":{"disabled":true,"title":"正在跑这一轮；要重开先停止"},
 "pause":{"disabled":false},"resume":{"disabled":true,"title":"没有暂停，谈不上继续"},"stop":{"disabled":false}},
 "progress":{"state":"running","width":"38%"},"progressLabel":"38%","processed":"3","queued":"2"}
```

结束态（四套皮肤读数一致）：

```json
{"status":"空闲","buttons":{"start":{"disabled":false},"pause":{"disabled":true},"resume":{"disabled":true},
 "stop":{"disabled":true,"title":"这一轮已经结束，没有可停的"}},
 "progress":{"state":"done","width":"100%"},"progressLabel":"本轮已结束","processed":"5","queued":"0"}
```

`queued":"2"` 这条同时证明第 ④ 条：抓取队列里真有 2 条，以前这里恒显示 0。

**禁用的按钮要"灰得住"**：第一版只靠 `opacity:.45`，`comic` 那种实心黄/粉/蓝按钮淡了之后仍像能点，
补了 `filter: grayscale(.65)`。重新截图确认（`state-comic-done2.png`）。

**这一批没有单测**

改的全是 `index.cshtml` 里的前端 JS 与 `console.css`，本项目没有前端测试设施，所以只有真机 CDP
读数与截图。这是这批最大的短板，写在下面。

**未验证（据实）**

① 前端无自动化测试，四条改动全靠"跑一轮 + 读 DOM + 看图"，**没有回归网**；
② 只验了 `Idle` 与 `Running` 两个状态，**`Paused` 与 `Stopping` 没真跑过**——`paused` 的琥珀进度条
与"已暂停在 N%"这行字只有代码推断；
③ 状态推送失败（SignalR 断线）时按钮会停在乐观状态，**断线重连后的可用性恢复没验**；
④ `ember` 的 `done` 与 `running` 都是琥珀斜纹，只差明度，**区分度弱于其他三套**（看图判断，未量化）；
⑤ 1280×960、dpr 1 单一视口，窄屏与高分屏仍未看；
⑥ 抓取中截图里出现同 URL 两行（一行「未知 / N/A」、一行正常）——这是既有的"抓到即插行、metadata 后补"
的观感，本批没动。
### 7.10.40 前端判定收进可测件，连接断了界面自己说出来（第 141 项）

**为什么动这个**

第 140 项那四条改动（四按钮矩阵、进度条四态、队列数接线、正文色）全写在 `index.cshtml` 内联
`<script>` 里，验证方式只有"跑一轮 + 读 DOM + 看图"。这是当时自己写下的最大短板：改了判定逻辑，
没有任何东西能自动告诉你"还对不对"。这批就把判定抽出来，做成 node 能直接测的纯函数。

**抽到哪里、测什么**

新增 `CrawlerMonitor/wwwroot/js/console-state.js`（UMD：浏览器挂 `window.ConsoleState`，node 里
`require` 同一份文件）。里面只有判定，没有 DOM：

| 导出 | 作用 |
| --- | --- |
| `STATUS_NAMES` / `statusName(v)` | 唯一的枚举映射（`Idle=0 … Error=6`），以前页面里另存一份 `statusNames` |
| `availability(status, link)` | 状态 × 连接态 → 四个动作开关 |
| `disabledHint(status, action, link)` | 禁用原因文案（可用时为空串） |
| `progress(status, processed, queued)` | `{state, percent, label}`，`state ∈ idle/running/paused/done` |

页面侧同步瘦身：删掉内联 `controlAvailability` 矩阵与 `disabledHint`，`applyControlAvailability` /
`applyProgressState` 只剩"取矩阵 → 写 DOM"。`/json/list` 里 `typeof controlAvailability` 现在是
`undefined`（有断言盯着）。

新增 `tests/frontend/console-state.test.mjs`，18 条，跑法：

```bash
node --test tests/frontend/console-state.test.mjs
```

覆盖：七种状态 × 连接三态、`start` 在 Running/Paused 必须关（`control/start`＝开新一轮，会把在跑的
那轮静默换掉）、未知状态退回 `Idle` 而不是全禁、数字枚举、`Stopping` 全禁、`done` 只在本轮跑过时
出现、计数为负/`undefined`/字符串时不产生 `NaN` 与超 100 的宽度。全部通过（18/18）。

**真机断言：把"看图"换成断言**

`D:\Work\_run141\assert-states.ps1` 是一个长驻 CDP 会话（140 项的 `state-probe.ps1` 每次起新浏览器，
只能看某一刻，驱动不了 pause/resume/stop）。它在一个页面里走完
`Idle → Running → Paused → Resume → Stopping → Done`，每步读 DOM 断言。四套皮肤各 20 条，全过：

- 页面加载了 `ConsoleState`、`statusName(2)` 是 `Paused`、内联矩阵已消失（三条接线断言）
- `Idle` 只有 `开始抓取` 可点，`停止` 的 title 是「这一轮已经结束，没有可停的」
- `Running`：`start.disabled=true` 且 title 是「正在跑这一轮；要重开先停止」，`pause`/`stop` 可点
- `Paused`：`resume`/`stop` 可点，进度条 `data-state="paused"`，文案「已暂停在 76%」
- `Stopping`：点真实的停止按钮后 **10–12 ms** 内四个按钮同时按住，`stop.title` 是「正在停止，等它落地」
- `Done`：只有 `start` 可点，进度条 `100%` + `data-state="done"` + 文案「本轮已结束」（不带数字）

**顺手验掉的 141 之前那批未验证项**

| 项目 | 结果 |
| --- | --- |
| `Paused` 真机 | 通过：继续/停止可点、暂停与开始禁用、进度条 paused、文案带百分比 |
| `Stopping` 真机 | 通过：点按钮 10 ms 内全禁；服务端随后推 `Stopping → Idle`（用 `updateStatusDisplay` 钩子记录到序列 `["Stopping","Idle"]`，采样 UI 抢不到是因为它活得比采样间隔短） |
| `ember` 的 done/running 区分度 | 量化了：同一块区域（填充条前 35% 宽）平均亮度 **running 131.41 / done 68.59，差 62.82**；`background-image` 由亮琥珀 `rgb(245,158,11)` 变暗棕 `rgb(124,90,42)`，`box-shadow` 由 `rgba(245,158,11,.45) 0 0 12px` 变 `none` |
| 窄屏 | 800×600：`scrollWidth 790 < 800`、无横向滚动条、四个按钮与进度条均未越界、前 6 张卡片两两重叠对数 **0** |

**挖出来的真缺陷：连接断了，页面不说**

验"断线重连后按钮恢复"时发现三件事：

1. `HubConnectionBuilder` **没有 `withAutomaticReconnect`**。后端重启一次（装更新、崩溃、托盘里重启
   服务），页面就永久失联，界面停在断开前那一帧 —— 按钮照样能点，点下去只在 console 里抛错。
2. `connection.on(...)` 六个处理器**注册在 `await connection.start()` 之后**。只要有自动重连，每重连
   一次就再注册一遍，同一条抓取日志会被写三、四遍。
3. 断开这件事**在界面上完全没有痕迹**：主状态字还写着"运行中"，指示灯还是绿的。

修法：

- `.withAutomaticReconnect([0, 2000, 5000, 10000, 15000, 30000])`（有限档位，耗尽后进 `onclose`，5 秒
  后再 `start` 一轮）
- 六个处理器移到 `start` 之前，只注册一次
- 新增 `#linkState` 徽标（`已连接` / `重连中` / `已断开`）+ `setLinkState(kind)`；`availability` 与
  `disabledHint` 都加了 `link` 参数：非 `online` 时四个按钮一律按住、title 换成「与服务端的连接已断开，
  正在重连…」
- 断线时主状态字补后缀「· 连接已断」、指示灯压暗（`.status-linkdown`）；重连后 `statusLabel` 写回真值
- `onreconnected` 主动 `RequestCurrentStatus` 拉一次全量状态，并补刷一次 `/api/Monitor/Statistics`

真机数字（`reconnect-probe.ps1`，10 条断言全过）：杀掉后端进程后 **0.7 / 1.4 s** 界面自己切到"重连中"
（SignalR 传输层立刻感知，不用等 30 s 的 server timeout）；后端重启 **2.9 / 3.3 s** 后自动连回、按钮按
真实状态恢复、主状态字从"运行中"回到"空闲"、控制指令仍可用。

**未验证（据实）**

① `node --test tests/frontend` 传目录在本机报 `MODULE_NOT_FOUND`，只能给到文件路径；这些 JS 测试**没有
接进 CI**（`.github/workflows` 里没加 step），也没接进 `dotnet test`；
② CDP 断言脚本在 `D:\Work\_run141\`，**不在仓库里**，换台机器要重新准备 chromium 与脚本；
③ 4K / 高分屏仍未验（`--force-device-scale-factor` 在本机静默失败，只能验布局不能验 dpr）；
④ 桌面壳 WebView2 里没跑这批断言（同内核，仍未截图）；
⑤ 断线感知 0.7 s 是**杀进程**这个场景（TCP 立刻 RST）；网线被拔、路由黑洞这类"静默断"要等 keepalive
超时，没构造；
⑥ `onclose` 耗尽后 5 秒再 `start` 的那条路径没真跑到（每次都连回来了）；
⑦ 抓取中同 URL 两行（「未知 / N/A」+ 正常行）这个既有观感仍未动；`ErrorStats` / `Config` 在真实数据
态下的观感仍未逐个拍。
### 7.10.41 前端回归网接进 CI，同 URL 两行合并，桌面壳里真跑了一遍断言（第 142 项）

**这版要解决的三件事**

1. 141 项把判定抽进 `console-state.js` 之后，那 18 条测试只在"本机手动 `node --test`"时跑，CI 不管；
   真机断言脚本也散在 `D:\Work\_run141\`，换台机器就没了。
2. 「已抓取网址」表里同一个页面会占两行：先到的那条只有 url（其余三格「未知 / N/A」），后到的那条才带
   content-type / 大小 —— 因为 `updateUrlList` 每收到一条 `CrawlCompleted` 就无脑插一行。
3. 141 报告自己写下"桌面壳 WebView2 里没跑这批断言（同内核，仍未截图）"，这批把它验掉。

**改法**

- 新增 `mergeUrlRow(prev, next)`（纯函数，进 `console-state.js`）：新字段取到就更新、`contentLength <= 0`
  不覆盖已有值、`success` 可以被后来的 `false` 覆盖、没有 `url` 不生成行。页面 `updateUrlList` 改成
  `tr[data-url]` 查找 + `dataset.row` 存原始值 + 一个 `fill()` 统一写四格，只有新 url 才 `insertBefore` 到最前。
- `.github/workflows/dotnet.yml` 末尾加 `Setup Node`(22) + `Test frontend logic`(`node --test`)。
- `Tools/e2e/` 七个文件入仓：`cdp-lib.ps1`（找浏览器：参数 → `CRAWLER_E2E_CHROME` → Playwright / Chrome /
  Edge 常见位置；提供 `Start-E2eBrowser` / `Connect-CdpSession` / `Send-Cdp` / `Invoke-CdpEval` /
  `Open-E2ePage` / `Save-CdpScreenshot` / `Test-E2eAssertion` / `Write-E2eSummary`，profile 默认落
  `%TEMP%\crawler-e2e`，**不含任何本机用户名路径**）、`assert-states.ps1`、`reconnect-probe.ps1`
  （kill / silent / exhaust 三模式）、`viewport-probe.ps1`、`url-table-probe.ps1`、`shell-probe.ps1`
  （连桌面壳的 CDP，自己不启动浏览器）、`README.md`。

**141 项那七条"未验证"现在的账**

| # | 141 项留下的未验证 | 本批结果 |
|---|---|---|
| ① | `node --test <目录>` 报错、JS 测试没进 CI | **根因**是 node 把目录当模块入口。`node --test`（仓库根）与 `node --test "tests/frontend/*.test.mjs"` 都跑得通，**22 条全过**；CI 已加 step |
| ② | 断言脚本不在仓库里 | 已入仓 7 个文件，零本机路径，脱敏 478 文件 0 命中 |
| ③ | 4K / 高分屏没验 | 走 CDP `Emulation.setDeviceMetricsOverride`：dpr 1.5 截 2145×2124、dpr 2 截 2860×2782、窄屏 800×600 的 `scrollWidth` 790（无横向滚动、按钮与卡片重叠 0） |
| ④ | 桌面壳 WebView2 里没跑 | **验了**：`WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS=--remote-debugging-port=9222` 起壳，`shell-probe.ps1` **6/6 通过**并截了图 |
| ⑤ | 静默断没构造 | `NtSuspendProcess` 把后端挂住（socket 不断、只是不响应）：**29.8 s** 后界面自己说「连接已断」 |
| ⑥ | `onclose` 耗尽后 5 秒再连没跑到 | **跑到了**：`-Mode exhaust` 杀掉后端且不重启，72 s 后徽标落 `offline` / `Disconnected`，起回后端 **1.4 s** 连回 |
| ⑦ | 同 URL 两行 | **已修**：合并后表 5 行、重复 0、空壳 0；壳内截图同样干净 |

**真机数字**（证据在 `D:\Work\_run142\e2e\`）

- `assert-states.ps1` 21/21；`url-table-probe.ps1` 3/3；`viewport-probe.ps1` dpr 1.5 / 2 / 1 各 5/5；
- `reconnect-probe.ps1 -Mode kill` 9/9（0.7 / 1.4 s 感知）、`-Mode silent` 9/9（29.8 s）、`-Mode exhaust` 11/11；
- `shell-probe.ps1` 6/6：壳里加载的确实是同一份 `console-state.js`、没有旧的内联矩阵、徽标 `online`、
  按钮矩阵与状态字一致（空闲时 start 可点 / stop 灰）、进度条落在四态之内、截图 183,698 B 说明渲染没塌。

**两个坑，记一下**

1. 桌面壳开 CDP 的关键不是壳本身，是**那个环境变量要真的被子进程继承**：
   `$env:WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS = '--remote-debugging-port=9222'` 之后同一 session 里
   `Start-Process <ShellExe>`，WebView2 才会把它透传给内核。之前"走 CDP 没试通"，是变量设在了另一个进程里。
2. `ErrorActionPreference='Continue'` 在 pwsh 里不能当独立语句写，会被当成命令名，得写 `$ErrorActionPreference`。

**未验证（据实）**

① ~~CI 是否真绿~~ **已补验**：推送后查 Actions，run `53125949245`（head `9631aa7`）结论 `success`，
   新增的 `Setup Node` 与 `Test frontend logic` 两个 step 均 success —— 前端回归网在 CI 上真的跑起来了；
② 静默断 29.8 s 这个数字是 SignalR 默认 server timeout（30 s）的体现，改 keepalive / timeout 配置它就会变，
   换个部署形态不要拿这个数当基准；
③ exhaust 恢复 1.4 s 里含 `onclose` 那条 5 秒定时器，本批只量到"连回用了多久"，没单独量"定时器到点"那一刻；
④ dpr 只在 chromium 上验，壳里 `devicePixelRatio=1`（本机 100% 缩放），高分屏机器上壳内的观感没验；
⑤ `mergeUrlRow` 的"`success` 可被后来 `false` 覆盖"只在 5 条单测里构造过，真机没抓到一个"先成功后失败"的 URL。

### 7.10.42 把剩下四条「未验证」验掉，顺手做成能复跑的脚本（第 143 项）

142 项的报告末尾留了四条"据实未验证"。这一批不写新功能，只做一件事：把它们逐条验掉，并且凡是能复跑的
都做成 `Tools/e2e/` 里的脚本 —— 不然下一批又只能"上次我在本机看过"。

**四条的结果**

| # | 142 项留下的未验证 | 本批做法 | 结果 |
|---|---|---|---|
| ① | 29.8 s 是不是 `serverTimeout`（30 s）打的 | 同一个挂起场景，另建一条 `withServerTimeout(8000)` 的连接，看它多久判定断开 | **7.7 / 7.8 s**（两次）。默认 30 s 那次是 29.8 s —— 因果成立，不是巧合 |
| ② | `onclose` 那条"5 秒再连"没单独量 | 注入徽标钩子，杀掉后端不重启，看 `#linkState` 落 `offline` 的时刻与之后的重试节拍 | 首次落 `offline` 在 **62.1 s**（正好 0+2+5+10+15+30）；之后 **5 / 5 / 5 / 5 / 5 / 5 / 5 s**，七次一次不差 |
| ③ | 壳内 `devicePixelRatio` 高分屏没验 | 系统 DPI 实测 **96（100%）**，真系统缩放本机做不出来；改走 CDP `Emulation.setDeviceMetricsOverride`，dsf 1 / 1.5 / 2 各截一张，读 PNG 真实像素 | 1.5 → **2160×1928**、2 → **2880×2570**，`scrollWidth` 都没超过 `innerWidth`，无横向溢出；1.5 截图里文字与网格线仍锐利 |
| ④ | "先成功后失败"只在单测构造过 | 在真页面真 DOM 上连打两条 `CrawlCompleted`（先成功带 12345 B，后失败不带长度与类型） | 同一 URL **仍是 1 行**；状态改判「失败」；`text/html` 与 `12.06 KB` 都被保留，没被后来的空值抹掉 |

**入仓的三个脚本**（都是参数化的，默认产物落 `%TEMP%\crawler-e2e\out`，无任何本机路径）

- `merge-and-timeout.ps1` —— ④ + ①：真页面合并行为、以及 `serverTimeout` 与感知时间的因果；
- `reconnect-cadence.ps1` —— ②：重连节拍，看档位与耗尽后的 5 秒定时器；
- `shell-dpr.ps1` —— ③：壳内 DPR，顺带断言"清掉模拟后恢复本机 dpr"。

三个脚本本批都真跑过：`merge-and-timeout` 6/6、`shell-dpr` 6/6、`reconnect-cadence` 2/2。

**三个坑，都吃过**

1. **WebSocket 钩子抓不到重连**：SignalR 每次重连先走 HTTP `negotiate`，`negotiate` 失败就根本不建 WebSocket。
   第一次按 WebSocket 计数去断言，结果 100 秒里只数到 1 条，三条断言全 FAIL。正确的观测点是链接徽标
   `#linkState` 的 `data-state` 变化。
2. **`param([string]$Base)` 与局部 `$base` 是同一个变量**：PowerShell 变量名不分大小写，把 PSCustomObject 赋给
   声明成 `[string]` 的变量会被静默转成字符串，于是 `$r.Shot` 全是 null。改名成 `$m1` 才对。
3. **`[int]$Dsf` 把 1.5 悄悄变成 2**：函数参数写死 int 类型，传 1.5 会被四舍五入到 2，测出来的"1.5 的截图是
   2880 宽"就是这么来的。改成 `[double]` 才拿到 2160。

**未验证（据实）**

① **真·系统缩放**（Windows 150% / 200%）本机验不了：这台机器系统 DPI 只有 96（100%），改缩放要注销或换机。
   本批验的是 CDP 模拟 `deviceScaleFactor`，它能证明"壳内 CSS 层在高 DPR 下不乱"，**不能**证明"系统缩放
   200% 时 WebView2 自己的栅格化质量"；
② `serverTimeout` 的因果只在"8 s vs 默认 30 s"两点上成立，中间值（如 15 s）没测；
③ 5 秒定时器只观察到"每 5 秒一次"，没验它在页面隐藏（最小化到托盘）时是否被浏览器节流 ——
   chromium 对后台标签会降频，壳内最小化时的行为没测；
④ ①②③ 三条都在本机 chromium-1148 / WebView2 上跑，换浏览器大版本没复验。**（更正：本机并没有 chromium-1148，
   实际跑的是 MS Edge 159.0.4402.78，见 7.10.43）**

### 7.10.43 四条「验不了 / 没验」逐条落地：DPI 身份、超时三点、托盘节律、内核口径（第 144 项）

**先更正 143 的一项口径错误。** 143 写"三条都在本机 chromium-1148 / WebView2 上跑"，但 `Resolve-E2eChrome`
实际选中的是 **MS Edge `159.0.4402.78`**（`--no-sandbox --disable-gpu --disable-sync --headless=new` 起的那个），
本机磁盘上已经没有 Playwright 的 chromium 目录（`%LOCALAPPDATA%\ms-playwright` 不存在）。
所以 143 那些"chromium"数字的真实出处是 Edge 159，不是 chromium-1148。

**四条的结果**

| # | 143 项留下的未验证 | 本批做法 | 结果 |
|---|---|---|---|
| ① | 真·系统缩放（150% / 200%）没验 | 系统 DPI 只有 96，改缩放要注销 —— 本机确实做不出来。改验**决定"缩放后糊不糊"的那个东西**：进程 / 窗口的 DPI 感知级别 | 壳进程 `GetProcessDpiAwareness = 2`（PerMonitor），窗口上下文 `AreDpiAwarenessContextsEqual(ctx, -4) = True`，即 **PerMonitorV2（ctx=34）**。这意味着系统缩放时窗口按逻辑像素重排、由系统按实际 DPI 栅格化，不走"96 DPI 位图整体拉伸"那条路 |
| ② | `serverTimeout` 只在 8 s / 30 s 两点成立，中间值没测 | 把 `merge-and-timeout.ps1` 升级成 `-TimeoutMatrix`，8 / 15 / 25 三个点各挂起一次后端 | **7.7 / 14.7 / 24.7 s**（期望 8 / 15 / 25）。三点基本线性，误差就是 0.2 s 的轮询粒度 |
| ③ | 页面最小化到托盘时，那个"5 秒再试"是否被降频没测 | 注入徽标钩子 → `ShowWindow(SW_MINIMIZE)` → 确认 `visibilityState=hidden` → 杀后端 → 观察 **420 秒**（跨过 chromium「隐藏 5 分钟后 1 次/分钟」的阈值） | **59 次间隔全是 6 秒，一次都没变 60 秒** —— WebView2 不把最小化当"可降频的隐藏页"。另：隐藏态下"5 秒"实际是 **6 秒**（隐藏页定时器被放宽到 1 秒粒度），首次落 `offline` 从 62.1 s 变成 **65.8 s** |
| ④ | 换浏览器大版本没复验 | 查两个形态各自的内核版本 | Edge `159.0.4402.78`，壳内 WebView2 的 `Browser.getVersion` 也是 `Edg/159.0.4402.78` —— **本机只有一个内核版本，这条本机验不了**。已验的是"headless Edge"与"WebView2 窗口"两种形态 |

**补测：托盘里把服务重新拉起来要多久**

最小化 → 杀后端 → 等 70 秒落 `offline` → 起后端：**8.7 秒**连回（`online / 已连接`），其中约 1–2 秒是后端冷启动。
窗口恢复后 2 秒仍是 `online`。也就是"托盘里重启服务，回来大概 9 秒"。

**入仓的两个脚本 + 一处升级**

- `shell-dpi-identity.ps1` —— ①：读内核版本、进程 DPI 感知、窗口 DPI 上下文、本机 DPI；
- `minimized-cadence.ps1` —— ③：最小化后的重连节拍（`-ObserveSeconds` 可调到 420 跨阈值）；
- `merge-and-timeout.ps1` 升级：`-TimeoutMatrix 8000,15000,25000`，默认三点，另外支持 `-ChromePath` 指内核。

本批真跑：`shell-dpi-identity` 3/3、`minimized-cadence` 3/3（100 s 与 420 s 各一遍）、
`merge-and-timeout` 8/8（含三点）。

**两个坑**

1. **`GetThreadDpiAwarenessContext()` 查的不是壳。** 第一次这么写，读回来的是本脚本那个 PowerShell 线程的上下文
   （Unaware），于是判成"壳不是 PerMonitorV2"，断言 FAIL。正确 API 是 `GetWindowDpiAwarenessContext(hwnd)` ——
   必须按窗口查。这条和 143 那个"观测点选错"是同一类错误：**测的东西得是对面那个进程的状态**。
2. **`ApplicationHighDpiMode` 是 WinForms 的属性，写在 WPF 壳的 csproj 里不起作用。** 壳之所以是 PerMonitorV2，
   是 .NET 9 WPF 默认清单给的，不是这行配置给的那一行。留着它不报错，但会让人以为"配置管了这件事"。

**未验证（据实）**

① **真·系统缩放下的观感**本机仍然没验：96 DPI 的机器上做不出 150%/200%，需要换机或注销后改缩放再登录。
   本批能说的是「进程是 PerMonitorV2，走的是系统级重排而不是位图拉伸」，**不是**「我看过 200% 下的样子」；
② **跨显示器拖动**没验：本机只有一块 1920×1080 @100%，没有第二块不同 DPI 的屏；
③ 降频这条只测到 7 分钟（已跨过 5 分钟阈值），15 分钟以上的长挂没测；
④ 换内核大版本仍没验：本机 Edge 与 WebView2 是同一个版本号，能凑出的"两个内核"不存在。

### 7.10.44 「字段抽取多一张白纸」的真因找到了，四套皮肤的纸上高度也一并对齐（第 145 项）

129 项留下的那条「Config 页『字段抽取』打印多出一张白纸、原因未定位」，本批查清了：
**不是页签本身不可分页，是它的父容器 `.tab-content.panel` 被 print 段判成了"不可分割"。**

print 段先给容器统一设 `break-inside: avoid`（短卡片靠它不被撕成两半），随后再把几个选择器放回 `auto`：

```css
.card, .panel, .stat-item, .chart-box, .table-wrap, .doc-list, .doc-p { break-inside: avoid; }
/* 后面"放回 auto"那一组 */
.card, .table-wrap, .table-responsive { break-inside: auto !important; }
```

**放回 `auto` 的那组漏了 `.panel`。** 于是 129 项给 `.tab-pane { break-inside: auto }` 的补丁注定无效：
子容器允许断页，父容器不许断，整块照样被当成一个不可分割单元。Config 的页签容器正是
`.tab-content.panel.config-panel` —— 页头 + 页签 + 678px 的表单加起来 980px，超过纸张可用高度，
整块被推到第 2 页，**第 1 页只剩标题和页签**。8 个页签里只有「字段抽取」这么高，所以只有它暴露。

**逐页取证（真 PDF，不是 print 媒体截图）**

用 `Page.printToPDF` 对 8 个页签各出一份 PDF，再解出每页的内容流与文本操作数：

| 文件 | 页数 | 第 1 页 | 第 2 页 |
|---|---|---|---|
| 修前 `parsing.pdf`（184501 B） | **2** | 内容流 6086 B、Tj 45、矩形 7 ← **白纸** | 内容流 35477 B、Tj 59、矩形 34 |
| 只修 `.panel` 后（184768 B） | 2 | 内容流 37091 B、Tj 45、矩形 40 ← 内容回来了 | 内容流 3604 B、Tj 59 ← 只剩尾巴 |
| 再收内边距后（184084 B） | **1** | 内容流 40413 B、**Tj 104**、矩形 38 | — |

注意 Tj 这一列：修前 45 + 59 = 104，修后单页也是 104 —— **内容一条没丢，也没有重复**，
只是从"两页"合成了"一页"。

**三处改动（都在 `@media print` 段里）**

1. **`.panel` 补进 `break-inside: auto` 组** —— 这是白纸的直接原因。
2. **配置页容器收紧内边距**：`.config-panel { padding: 6px 16px }`（屏幕上是 20px），
   末尾那段说明的 `margin-top` 从 8px 收到 2px。修完 `.panel` 后仍溢出 15px，这一条把它压回一页。
   屏幕上 20px 的内边距在纸上是纯浪费的空白。
3. **纸上边框一律 1px**（`html[data-skin] body …`）：comic 皮肤把 `.card` 设成 3px、`.alert / .btn /
   .nav-tabs / .form-check-input` 设成 2px，配置页里这些框加起来比 cyan 高 24px，
   「字段抽取」因此在 comic 下**溢出 32px、又变回 2 页**（其余三套溢出 8px，仍是 1 页）。
   只改宽度不改 `border-style`，原本没有框线的元素（例如 cyan 的 `.alert`）不会凭空多出框。
   选择器为什么写成 `html[data-skin] body …`：各皮肤用的是 `[data-skin="comic"] .card`（权重 0,2,0），
   写 `html[data-skin] .card` 是 0,1,1 压不住，带上 `body` 才到 0,2,2。

**四套皮肤逐套验（这是本批最有价值的一段）**

| 皮肤 | 修前 | 修后 |
|---|---|---|
| cyan / paper / ember | 1 页 | 1 页 |
| **comic** | **2 页**（底边 997px） | **1 页**（底边 973px） |

只验一套皮肤就会漏掉 comic —— 它是唯一一个"边框更粗"的皮肤，而纸张高度对边框宽度是敏感的。

**回归网（两件，都入仓）**

- `tests/frontend/print-css.test.mjs`（5 条，已接进 `node --test`，CI 会跑）：把 `@media print` 段
  按花括号配平切出来，按"**最后一条生效的声明**"判 `.panel` / `.card` / `.table-wrap` 的 `break-inside`、
  判 `tbody tr` 不许撕行、判配置页内边距上限、判交互元素打印时隐藏。
  **做过反向验证**：把 `.panel` 临时改回 `avoid`，恰好这条 FAIL（`expected 'auto !important'` /
  `actual 'avoid !important'`），另外 4 条仍 PASS —— 说明它测的是真东西，不是恒真断言。
- `Tools/e2e/config-print-pages.ps1`：8 个页签逐个点击 → 各出一份真 PDF → 数 `/Type /Page`，
  断言"每个页签都可见"且"只占 1 页"。本批真跑 **16/16 PASS**。

**回归**

- Config 8 个页签：全部 1 页（`basic` 314px … `parsing` 678px）；
- 首页 `/`：2 页（164478 B），与 126 项的 `home.pdf`（2 页）一致；
- `/Home/ErrorStats`：2 页（136185 B），与 126 项的 `err.pdf`（2 页）一致 —— 放开 `.panel` 跨页没把别的页面打坏。

**未验证（据实）**

① **没有真手按 Ctrl+P**：本批走的是 CDP `Page.printToPDF`，与打印管线同源，但不是真机按键路径；
② **纸张是 Letter**：`@page` 只给了 `margin: 12mm`，没给 `size`，所以纸张可用高约 979px。
   **A4 下的分页位置没验**（A4 更窄更高：高 297mm 比 Letter 的 279mm 多 18mm，会更宽松，但仍属未验）；
   **（更正：第 146 项已把 `@page` 固定成 `size: A4` 并实测了 A4 下的分页，见 7.10.45）**；
③ **只验了"规则表为空"这一种内容态**（表格只有表头 31px）。填 10 条规则后表格变高，
   会自然跨页 —— 那是内容驱动，不是缺陷，但"多高之后会翻页"没测；
④ 其余 7 个页签只验了**页数**，逐页目视观感只看了 `basic` 与 `parsing` 两张；
⑤ comic 皮肤在纸上的余量只有约 6px（底边 973 vs 可用约 979），再多一行内容就会换页。
   这是页面高度与内容的自然关系，不是本批引入的问题。
   **（第 146 项把纸张切成 A4 后，同一份内容余量变成 69px，这个紧绷不再存在，见 7.10.45）**

### 7.10.45 打印纸张改成 A4（原来是浏览器默认的 Letter），纸上另有三处观感缺口一并补（第 146 项）

`@media print` 里的 `@page` 一直只给了 `margin: 12mm`、**没给 `size`**。不给 `size` 时纸张由浏览器决定，
Chromium/Edge 的默认是 **Letter（215.9×279.4mm）**；而国内打印纸上基本都是 **A4（210×297mm）**。
两种纸的可用高度差 **67px**（Letter ≈ 965px、A4 ≈ 1032px）—— 同一份配置页在两种纸上的分页位置不一样，
用户拿 A4 打出来，和我们在屏幕/PDF 上核过的排版不是一回事。

**改法**：`@page { size: A4; margin: 12mm; }`。要 Letter 的话把这一行换成 `size: letter`。

**A4 下的实测**

| 对象 | 页数 | 说明 |
|---|---|---|
| 纸张尺寸（从 PDF 的 `/MediaBox` 读） | — | **595.0 × 841.9 pt = 209.9 × 297.0 mm** ← A4，改前是 Letter 的 215.9 × 279.4 |
| Config 8 个页签 | 全部 **1 页** | `basic` 104508 B … `parsing` 183902 B；断言 16/16 PASS |
| 「字段抽取」四套皮肤 | 全部 **1 页** | cyan 183902 / comic 172143 / paper 181171 / ember 184116 B |
| 「字段抽取」填 10 条规则 | **2 页**（239261 B） | 内容驱动，不是缺陷 —— 空表时 31px，10 行时表格撑到跨页 |
| 首页 `/` | 2 页（164376 B） | A4 下仍 2 页 |
| `/Home/ErrorStats` | 2 页（136329 B） | A4 下仍 2 页 |

第 145 项为了让 comic 塞进 Letter 把余量压到只剩 6px；换成 A4 后同一份内容余量是 **69px**（963 vs 1032），
那 6px 的紧绷不再存在 —— 但第 145 项那几处收边距的改动**保留**：它们省的是纸上真正的空白，不是纯粹为了塞页。

**纸上另外三处观感缺口（都是"屏幕上没问题、纸上难看"）**

1. **`.card-header` 没有换色**。print 段的换色清单是 `h1, h2, h3, p, span, li, label, td, th, a` —— 而卡片头是
   `div.card-header`，一路沿用皮肤的浅灰蓝。实测「重试策略」那一行在纸上几乎看不见。现在跟表头一样处理：
   浅灰底 + `#111` 字 + 一条下框线。
2. **`.form-text` 偏淡**。它用的是 bootstrap 的 `#6c757d`，同样不在清单里。纸上加深到 `#333`。
3. **规则表最后一列的「删」按钮印在纸上**。纸上点不了，还白占 6% 宽度 —— 表头与单元格一起藏掉，
   宽度还给 CSS 选择器列（10 条规则那份 PDF 从 259422 B 降到 239261 B）。

**回归网从 5 条加到 8 条**（`tests/frontend/print-css.test.mjs`，`node --test`，CI 会跑）

新增三条：`@page` 的 `size` 必须是 `A4`（**删掉 size 会退回 Letter，这条立刻变红**）、`.card-header` 纸上必须是深色字、
`#parsing table` 的首尾列 `display: none`。

**未验证（据实）**

① **仍然没有真手按 Ctrl+P**：走的是 CDP `Page.printToPDF`，与打印管线同源，但不是真机按键路径；
② **A4 只验到 PDF 的页面尺寸，没走真打印机**：纸盒、驱动缩放（"适应页面"/"实际大小"）这类设置会改变最终效果，
   本机没有打印机可打；
③ **用 Letter 纸的人现在会被缩放**：`size: A4` 时浏览器会按 A4 排版，落到 Letter 纸上多半是"适应页面"缩小 6%；
   这个方向是有意的（国内绝大多数是 A4），但"Letter 用户的观感"本机没验；
④ 10 条规则时第 2 页上究竟分到几行，只看了 PDF 总页数与字节数，没逐页目视；
⑤ 其余 7 个页签在 A4 下只验了页数 + `antibot` / `proxy` / `storage` 三张 print 媒体截图，
   `basic` / `domains` / `performance` / `seeds` 的纸上观感仍未逐张看过。

### 7.10.46 真实抓取数据态第一次上考场：错误统计页两本账在同一屏上互相打脸（第 147 项）

前 146 项里，四套皮肤的截图全是在**空数据态**下拍的。空数据态什么都能看得过去 —— 表格是空的、环形图是空的、
卡片全是 0，没有数字要对齐，也没有哪种颜色要在密集排布里证明自己不刺眼。这一项把真数据造出来再看一遍。

**怎么造的真数据**：本机起一个靶场（`Tools/e2e/arena.py`），40 个一级页各带 3 个子页（深度 2，共 161 页），
页面大小从 300 B 到 38 KB 混着来；再挂上六种坏端点：404、500、429、声称 gzip 其实发明文、拖 9 秒不发头、
发出半截正文后卡住。种子再补两个：一个指向没监听的端口（连接被拒），一个指向 `.invalid` 域名（解析失败）。
`timeoutSeconds=3`，反爬检测关掉（抓 loopback 会被启发式误判）。

结果：**163 页落库、7 条死信、23 条重投在队列里**。

**第一次看到的场面（这才是重点）**

同一个错误统计页上，三处互相打脸：

| 位置 | 说的是 | 真相 |
|---|---|---|
| 错误概览 | 错误总数 **0**、错误率 **0.00%** | 本轮死了 7 条 |
| 错误类型分布 | 整块 340px 面板**一片空白**，环里只有一个 0 | 死信里 5 种类型 |
| 最近错误 | **暂无错误记录 — 这一栏只在真的抓失败时才有内容** | 下面死信账本写着 7 条 |

而同一屏再往下 500px，「本进程死信账本」老老实实写着 **7**。也就是说：页面自己知道错了 7 次，
但上半屏用三个地方告诉用户"一切正常"。这不是皮肤问题，是页面在真数据态下说的是假话。

**根因**：这个页面同时有两本账，而上半屏只读其中一本。

- **落库历史**：`/api/monitor/errors/statistics` 的扁平字段（totalErrors…）与 `/errors/distribution`。
- **本进程死信**：同一个响应里的 `runtime` 段。HTTP 4xx/5xx、传输失败、熔断跳过从来不落库。

后端代码里对此有注释（`MonitorController` 第 1415 行附近：下载失败、解析失败这类终局失败根本不会落库），
死信账本那一块也是后来专门加的 —— 但**概览、分布图、最近错误表三处没跟上**，仍然只读落库历史。
空数据态下两本账都是 0，看不出区别；真跑起来，两本账就分家了。

**改法（四处，都在 `ErrorStats.cshtml`）**

1. **环形图合并运行期死信**。新增 `runtimeToDistribution()`，把 `runtime` 段的 network/dns/connect/tls/
   antiBot/rateLimited/timeoutHeader/timeoutBody/http/parse/storage/unknown 转成分布项，与落库分布**按类型合并**；
   `runtime` 的 `timeout` 是两阶段之和，所以只补"分不出阶段"的差额，避免同一份失败数两遍。
   图例里来自本轮的项挂「·本轮」后缀，标题旁写「落库历史 X · 本轮死信 Y」—— **两个口径不合并成一个数**。
2. **最近错误表并入死信**，行序是本轮在前、历史在后，并新增「来源」列（本轮 / 历史），表头 6 列变 7 列
   （空态行 colspan 同步改）。
3. **空态自己说明理由**：环里是 0 时写明「本轮与落库历史都没有失败」，若重投队列还有东西，
   写成「本轮 0 条终局失败，另有 N 条在重投队列里等结果」—— 一块 340px 的空白本身就是可疑的。
4. **概览加口径小字**「只算落库历史；本轮真的抓失败在下面死信账本」。

**修后实测（真实数据态，163 页 / 死信 7）**

| 皮肤 | 图例项 | 环心 | 最近错误行 | 截图 |
|---|---|---|---|---|
| cyan | 3 | 7 | 7（全「本轮」） | 210446 B |
| comic | 3 | 7 | 7 | 160461 B |
| paper | 3 | 7 | 7 | 178039 B |
| ember | 3 | 7 | 7 | 429811 B |

环形图三段的标签是「网络·本轮 / 未知·本轮 / 超时·读正文·本轮」，白缝清楚；最近错误表 7 行分别是
坏 gzip（`Unknown` 500）、连接被拒（`Network`，"域名熔断中，未发起请求"）、读正文卡住（`TimeoutBody` 408）、
DNS 失败、500、404、429。

**9 类齐全再验一遍**：真实抓取在本机造不出 storage / config / concurrency 三类，用注入把 16 个分布项
（9 大类 + DnsError/ConnectError/TlsError/RateLimited/TimeoutHeader/TimeoutBody）填满 —— 图例折 4 行、
13 段环形、白缝不糊、图例与环形图配色一致。**这一屏是注入数据，不是真实抓取**，只为验渲染。

**顺带抓到一个真缺陷：细分类型的标签在暗色皮肤下是隐身的**

真实数据态第一次渲染出来时，最近错误表里「超时·读正文」那一格是**透明底 + 深色字**，
cyan 皮肤下几乎看不见。原因：`.error-type-*` 是"一个类型一条规则"写死的，后端后来把失败拆细
（DnsError / ConnectError / TlsError / TimeoutHeader / TimeoutBody / RateLimited），类的名字变成
`error-type-timeoutbody`，没有对应规则 → 背景色丢失，只剩 `color: var(--et-ink)` 的深色文字。
补了三条别名规则并回大类配色（细分超时→`--et-timeout`、三种"没连上"→`--et-network`、429→`--et-antibot`），
与环形图的 `ERROR_TYPE_EXTRA_VARS` 保持一致。空数据态永远暴露不了这一条。

**高分屏**：`Emulation.setDeviceMetricsOverride(1920×1080, dpr 2)` 下 comic 网点纸的点距随 dpr 变细，
不显脏；文字与 1px 描边仍锐利。真 4K 物理屏本机没有（DPI 96），只能验到 dpr 2。

**回归网 +5 条**（`tests/frontend/errorstats-runtime-merge.test.mjs`，CI 会跑）

锁的是：`runtimeToDistribution` 存在且被调用、两个渲染函数都解一层 `.runtime`、
最近错误表把死信拼进来并标来源、表头 7 列且空态 colspan 对齐、空态说明含"重投队列"、
六个细分类型标签都有配色规则。其中"解一层 `.runtime`"这条是真的踩过：第一版传了整份 statistics，
合并结果全 0，而页面上死信账本照样显示 7 —— 看起来像合并没写，其实是解包位置错了。

**未修 / 未验证（据实）**

1. **「域名熔断中，未发起请求」被记成 `Network`**，页面上计成"其它网络错误 5"。真相不是网络故障，
   是本地熔断把同域剩下的 URL 一起判死了（这一轮 e404/e429/e500/refused/dns 五条全是这条 message）。
   类型该单独成桶（如 `CircuitOpen`），并明确"未发起请求"。**本批只把它如实显示出来，没有改记账** ——
   这要动 `FailureLedger` 与调度器，属另一项。
2. 真实抓取里 `RateLimited` 只出现过一次（e429），之后同域就被熔断，所以"429 单独桶"在真实链路里
   仍然只验到一条；`DnsError` 在死信里从未出现过（那条也被熔断截走了）。
3. 打印只看了 `Emulation.setEmulatedMedia('print')` 下的截图，**没出真 PDF**（本机 `printToPDF` 会挂死，
   canvas 在真打印时本来也不重绘）。纸上环形图的实际深色观感仍未验。
4. 靶场跑在本机 loopback 上，DNS 失败用的是 `.invalid` 保留域名，与真实外网环境（代理、TLS、CF）不同。
5. 四套皮肤的"密集数字"只到 163 行表格 + 10 卡片 + 16 图例项这一档；上千行时的虚拟滚动/分页观感没验。

### 7.10.47 熔断跳过单列成桶：让"没发出去的请求"不再冒充网络故障

7.10.46 的报告里留了五条未验证，第一条就是"「域名熔断中，未发起请求」被记成 `Network`，页面上计成
『其它网络错误 5』"。这一项就是把它结掉，顺带在验证过程中撞出第二层问题。

**为什么它必须单独成桶。** 熔断跳过这个失败样本里，站点根本没被访问过 —— TCP 连接没建、DNS 没查、
TLS 没握手。把它记成"网络错误"，等于让排障的人去查一个从未参与这件事的东西：查本机 DNS 缓存、
查代理、查网卡，全是白费。真正该看的是"哪个域名刚才把熔断打穿了、阈值是多少"。
第 147 项那轮真实抓取 7 条死信里 5 条都是这种，全部堆在同一格"其它网络错误"里。

**改动一：类型、记账、界面三层一起加。**

- `CrawlErrorSummary` 加 `CircuitOpen = "CircuitOpen"` 常量、`IsCircuitOpenMessage()` 文案识别
  （认「域名熔断中」/「未发起请求」/`circuit open`/`circuit breaker`）、`AllTypes` 加项；
  `Classify()` 里这条判据放在"拿不到响应"分支的**最前**面 —— 放在后面会被 DNS/连接/超时那些规则抢走。
- `AdvancedDownloader` 熔断预检那条 `return new DownloadResult` 的 `ErrorType` 从 `Network` 改成
  `ErrorClassifier.CircuitOpen`。
- `MonitorController` 的 `runtime` 段加 `circuitOpen` 与 `circuitOpenFinal` 两个数、`note` 补解释，
  扁平字段加 `circuitOpenErrors`（落库侧恒为 0，留着让合并口径认这个类型）。
- `ErrorStats.cshtml` 与 `console.css`：中文标签「熔断跳过」、`--et-circuited` 四皮肤配色、
  `runtimeToDistribution()` 把它推进环形图、死信账本加一格「熔断跳过（没发请求）」。
  皮肤的色数注释从「9 色」改成「10 色」—— 这句话以前就一直少写一格，正好一并纠正。

**改动二：真机撞出来的更大问题 —— 熔断跳过会把真实原因吃掉。**

验 7.10.46 遗留的"`DnsError` 在真实链路从未出现过"时，只放一条 `http://dns-fail.invalid/x` 作种子。
预期是死信里出现一条 `DnsError`，结果拿到的是 `CircuitOpen`：第一次失败进 deferred（重投三次），
这期间同域的失败把熔断打开，**最后一次尝试在预检就被拦下、一次请求都没发**，于是死信类型变成了
"熔断跳过"。也就是说：7.10.46 里那 7 条"熔断中，未发起请求"的死信，它们当初到底是 DNS 挂了、
连接被拒、还是超时，**全被最后一跳覆盖了**，账本上一个字都没留下。

修法（`RunFailureLedger`）：

- 归一化类型是 `CircuitOpen` 时先单独累计 `circuitOpenFinal`，再从 `deferred` 里逆序找这个 URL
  **上一次真实发起过请求**的失败样本；找到就把类型与文案换回那次的，消息写成
  「（最后一次被熔断拦下、未发起请求；真实失败：<原文案>）」。找不到（第一次就被拦）就照实记熔断跳过 ——
  那是一句真话，只是信息少些，比编一个原因强。
- 页面 `note` 在 `circuitOpenFinal > 0` 时补一句"另有 N 条的最后一跳被熔断拦下了（真实原因按上一次请求记）"。
  不写这句，读者会以为「DNS 失败」那一格的数据凭空多了一条。

**改动三：状态码不许跟着搬。**

同一次真机上看到：死信表里一条 `DnsError` 旁边写着 **500**。真相是下载器在异常路径上把
`StatusCode` 兜底填成了 500，而 DNS 失败根本没有响应可得。搬过来就成了"域名解析失败 + 状态码 500"，
比不写还糟 —— 看着像站点返了 500，其实站点从未被访问。新增 `HasRealHttpStatus()`：
只有确实拿到过响应的类型（反爬 403、限流 429、普通 4xx/5xx、解析失败、空壳页、未知）才搬状态码，
其余一律按"没有"处理，页面显示 `—`。

**验证（真机，不是推断）。**

第一条：单种子 `dns-fail.invalid`，用补丁后的二进制重跑。

| 口径 | 修前（7.10.46 的二进制） | 修后 |
| --- | --- | --- |
| `dns` | 0 | **1** |
| `circuitOpen` | 1 | **0** |
| `circuitOpenFinal` | 无此字段 | **1** |
| 死信行状态码 | 500 | **0（页面显示 —）** |
| 死信消息 | 「域名熔断中，未发起请求」 | 「（最后一次被熔断拦下、未发起请求；真实失败：不知道这样的主机。 (dns-fail.invalid:80)）」 |

第二条：靶场十个种子重跑一轮（163 页）。死信 9 条 = 熔断跳过 6 + 域名解析失败 1 + 网络 1 + 超时读正文 1；
`circuitOpenFinal = 8` 比 `circuitOpen = 6` 大 2，那 2 条正是被还原回真实原因的两条 —— 两个数对得上，
不是各说各话。页面断言脚本 11 项全过（期望值从接口取，不硬编码）：死信合计、熔断跳过格、其它网络错误格、
图例含「熔断跳过」、熔断段取 `--et-circuited`（cyan 下 `rgb(96, 165, 250)`）、六行中文标签"熔断跳过"、
来源列「本轮」、消息里仍有「未发起请求」、注入 `ContentInsufficient` 后图例是中文「空壳页（无正文）」
而不是英文枚举名。

**顺便结掉的 7.10.46 遗留。**

- **`DnsError` 在真实链路出现** ✓ 见上表。
- **`RateLimited` 只出现过一条** ✓ 上一轮真实抓取已拿到一条真实 429，本轮的 9 条死信里它不在，
  但 7.10.46 那轮 `rateLimited=1` 是真实链路跑出来的，仍然是"只验到一条"，这一点没变。
- **「上千行表格」这个说法不成立** ✓ 实测：渲染层不设限（注入 200 行就渲染 200 行，不截断、不虚拟滚动），
  限制在数据源 —— `RunFailureLedger.MaxRecentSamples = 50`，落库历史另有上限。也就是真实上限是
  50 条本轮 + 历史若干，而不是"上千行"。同时补了 70 行的密集态观感截图（cyan/comic/paper + print）。
- **图例断言写死了「不许出现网络·本轮」** ✓ 这条是我自己上一轮的坏断言：本轮真有网络错误时它必然出现，
  写死 `-1` 只会逼人去改数据。改成"图例里有没有『网络·本轮』必须与接口 `network` 是否为 0 一致"。

**未验证（据实）。**

1. **真 4K 物理屏**：本机 DPI 96、`--force-device-scale-factor` 静默失败，只能靠 CDP
   `Emulation.setDeviceMetricsOverride` 模拟 dpr=2。布局验了，"物理像素下 comic 网点显不显脏"没验。
2. **真 PDF**：`Page.printToPDF` 与 `chrome --print-to-pdf` 在本机都会挂死（两分钟无返回、进程挂住），
   只能用 `Emulation.setEmulatedMedia('print')` 截图代替。分页位置、纸张边距、canvas 在纸上的实际观感没验。
3. **真实外网链路**（代理、TLS、Cloudflare）没有靶场，所有失败注入都是本机 loopback + `.invalid` 域名。
4. **`circuitOpenFinal` 的还原依赖 `deferred` 队列**（`MaxDeferredSamples = 20`）。批量抓取时同域失败很多条，
   某个 URL 上一次真实失败可能已被挤出队列 —— 那种情况下会退回记「熔断跳过」。这条边界没有构造用例。
5. **Entity 项目新增公开成员时，本机遇到过一次增量编译不识别**（`CrawlerCore` 报 CS0117，
   单独编 `CrawlerEntity` 却 0 错，`--no-incremental` 也报）。最后把判定放进 `CrawlerCore` 内部静态方法才通。
   原因没查清，属本机工具链现象，记在这里免得下次又踩。

### 7.11 条件请求：304 让"没变"不再重下载

定时重抓整站时，绝大多数页面是没变的。以前每轮都重下全文、重解析、重写一份内容文件——字节、CPU、磁盘写三笔全付，只为了得到和上次一模一样的内容。

现在重抓会先问服务端：

```json
"Basic": {
  "conditionalRequests": true
}
```

前提是**上次抓成功了，并且存下了校验器**（`ETag` 或 `Last-Modified`）。命中时服务端回 `304 Not Modified`，这条 URL 就只做三件事：刷新"最后确认时间"、计数、结束出队；**不下载正文、不解析、不重写内容文件**。

```powershell
# 每轮的确认次数在统计快照里（文件后端：<fileSystemPath>/metadata/statistics.json）
(Get-Content .\crawler_data\metadata\statistics.json -Raw | ConvertFrom-Json).NotModifiedCount
```

**为什么 304 必须单独接住**：`HttpResponseMessage.IsSuccessStatusCode` 对 304 返回 **false**（它属于 3xx）。不单独判断就会被当成下载失败，重试策略看到的是"服务端给了个 3xx"，重试三轮后把这条 URL 判成永久失败。实测一个"永远回 304"的站点在修前打了 **10 次**请求并以 `URL failed permanently after 3 retries` 收场，修后 **1 次**、成功跳过。

**什么情况下不发条件头**（比"能发"更重要）——上一次满足任一条件就退化为全量抓：

1. 上次没成功（失败页要重抓）；
2. 上次状态码不在 2xx；
3. 上次内容被截断（`maxContentBytes` 上限）：只存了前半段的页一旦被 304 锁住，永远没有补全机会；
4. 上次正文被判为"壳"（`ContentQuality.ShellOnly`）：这种页正是最需要重抓渲染的；
5. 上次没拿到任何校验器。

**请求头优先级**：调用方 `CrawlRequest.AdditionalHeaders` > 下载器内置默认值。挂上 `AdditionalHeaders` 的头会先 `Remove` 再写入，不会出现 `Accept-Encoding: gzip, gzip` 这种多值。三个头不允许覆盖：

| 头 | 为什么 |
|---|---|
| `Range` / `If-Range` | 续传语义。覆盖会把"从断点追加"变成"从偏移 0 追加"，拼出来的文件看着完整、内容错位 |
| `Host` | 连 A 报到 B，等于让服务端把请求路由到另一个虚拟主机——"看着通、其实打错站" |

被忽略时记 `Warning`（不静默），其他头照常发出。

> **边界**：① 默认开，但只在上述五个前提都满足时才发，首次抓站与失败页不受影响；② 304 的页在 `SuccessCount` 里，`NotModifiedCount` 是它的**子集**——想知道"这轮真正抓到多少新内容"用 `success - notModified`；③ 304 不触发 `OnCrawlCompleted`（那事件代表"抓到了一页内容"，混进 304 会让按事件数统计的消费方虚高）；④ 只存了"最后确认时间"（`ProcessedAt`），内容本身是哪一轮抓的没有单独字段——想看"内容版本时间"只能看内容文件的 mtime；⑤ 只在 `GET` 上发条件头，`POST/PUT` 语义不同；⑥ 调用方显式设置了 `If-None-Match`/`If-Modified-Since` 时引擎不覆盖（自定义增量场景）。

### 7.12 robots.txt：一个域名只下一次

`Basic.respectRobotsTxt = true`（默认）时，爬虫会先取每个域名的 `/robots.txt`。这份文件以前是**每个 worker 各下一次**：缓存用普通 `Dictionary` + `ContainsKey`，第一个请求还在路上时，第二个 worker 查不到就自己又发一遍。

现在同一域名只发一次请求：

- 缓存换成 `ConcurrentDictionary<string, Lazy<Task<RobotsTxt>>>`，并发到达的调用共享同一个 `Task` —— 20 个并发线程、200ms 的 robots 响应实测只产生 **1** 次请求。
- 缓存键是 `scheme://host:port`（`http://a.com:8080` 与 `http://a.com` 是两份）。
- **失败也缓存**：`/robots.txt` 超时或返回 5xx 时，本轮按"无规则 = 全部允许"处理，并且这个结论会被记住 —— 不会每个页面都重试一次、各等一次 `timeoutSeconds`。
- 每次 `InitializeAsync`（新一轮运行）都会清空缓存，站点改了规则下一轮会重新拉。运行中途想换规则只能重启。

**修前/修后实测**（假站 `/robots.txt` 延迟 2.5s，20 个种子，2 个 worker）：

| 场景 | 修前 robots 请求 | 修后 robots 请求 | 页面结果 |
|---|---|---|---|
| robots 返回 200 | 2 | 1 | 都是 20/20 成功 |
| robots 返回 500 | 2 | 1 | 都是 20/20 成功（按无规则允许） |

> **边界**：① 不解析 `Crawl-delay` —— 站点声明的抓取间隔目前无效，限速仍只看 `Basic.requestDelay` 与每域并发；② 不解析 `Sitemap:`；③ 失败结论在本轮内一直有效（含"域名这次彻底挂了"的情况）；④ 缓存没有 TTL；⑤ 取不到 robots 仍是"允许"，没改成 fail-closed。

### 7.13 robots.txt 的 Crawl-delay：站点要求的节奏会生效

有些站点在 `robots.txt` 里写了 `Crawl-delay: 2`（两次请求至少隔 2 秒）。这条指令以前被完整忽略，`requestDelay = 0` 时爬虫会以机器极限速度连续请求同一个站。

现在会读它，并且**与配置取较大者**：

```json
"Basic": {
  "requestDelay": "00:00:00",
  "respectCrawlDelay": true
}
```

- 站点写 `Crawl-delay: 2`、配置写 0 → 实际按 **2 秒/域名**。
- 配置写 10 秒、站点写 2 秒 → 仍按 **10 秒**（站点声明不能把用户的保守设置放宽）。
- 关掉 `respectCrawlDelay` 就完全不看这条指令（默认开）。

**实测**（假站 `/robots.txt` 返回 `Crawl-delay: 2`，10 个页面，1 个 worker，`requestDelay=0`）：

| | 10 页总跨度 | 页间间隔 | 日志 |
|---|---|---|---|
| 修前 | **468 ms** | 25 ~ 122 ms | 无 |
| 修后 | **19.3 s** | 2003 ~ 2250 ms | `robots.txt 声明 Crawl-delay=2s，域名 127.0.0.1 的最小请求间隔按 2s 生效（配置值 0s）` |

> **边界**：① 触发 robots 加载的那一页本身不受约束（它就是去拉 robots 的那次请求）；② 生效值仍受既有区间 `[100ms, 10s]` 限制，站点写 30 秒会按 10 秒执行；③ 每个域名只调整一次，robots 中途换规则不会重设；④ 计时从"出队"起算而不是"请求发出"，首轮实测间隔约 1.83 秒（比声明值略快），之后稳定在 2.2 秒；⑤ 仍然不解析 `Sitemap:`。

### 7.14 `Retry-After`：站点说"等 4 秒再来"，现在真的等 4 秒

429 与 503 上常见的 `Retry-After` 头以前被完整忽略：域名冷却只按 `AntiBot.blockBackoff` 自己算，下载器内部重试只按本地退避算。站点说等 4 秒、配置算出来 2 秒，我们 2 秒就回去，再吃一次 429。

现在两种写法都认（`Retry-After: 4` 与 `Retry-After: Wed, 21 Oct 2015 07:28:00 GMT`），并且落到两处：

| 位置 | 原来的间隔 | 现在的间隔 |
|---|---|---|
| 429 的域名冷却 | `baseCooldownSeconds × multiplier^(n-1)` | `max(配置算出, 站点要求)`，再按 `maxCooldownSeconds` 封顶 |
| 可重试状态码（503 等）的下载器重试 | 本地退避推荐值（实测 4.5s） | `max(本地推荐, 站点要求)`，本地封顶 60s |

不需要配置开关：这是"把接错线的代码接回来"，不是可选项。站点声明的上限由既有的 `maxCooldownSeconds` 兜住。

**实测**（假站 5416，单页，1 worker，`requestDelay=0`，`baseCooldownSeconds=2`）：

*场景 A —— `/p/1` 首次必返回 `429 + Retry-After: 4`，之后间隔不足 4 秒仍返回 429*

| | 命中序列 | 页间间隔 | 日志 |
|---|---|---|---|
| 修前 | 429 → 429 → 200 | 3.04 s / 4.14 s | `2 秒内不再请求该域名` → `4 秒内不再请求该域名` |
| 修后 | 429 → 200 | **5.18 s** | `站点在 Retry-After 里要求等待 4.0s，域名 127.0.0.1 的冷却按 4.0s 执行（配置算出 2.0s）` |

修前 3.04 秒回来时站点还在要求 4 秒内别再敲，于是白挨第二个 429，连续命中计数 +1，冷却才涨到 4 秒。

*场景 B —— `/p/1` 首次返回 `503 + Retry-After: 6`，之后一律 200*

| | 命中序列 | 间隔 | 日志 |
|---|---|---|---|
| 修前 | 503 → 200 | 6.11 s | `Retrying (attempt 2) after 4500ms delay` |
| 修后 | 503 → 200 | 7.63 s | `站点在 Retry-After 里要求等待 6.0s…按该值执行（本地退避只给了 4.5s）` |

> **边界**：① 站点要求超过 `maxCooldownSeconds` 时按上限执行（站点要 3600 秒、上限 600 秒 → 我们 600 秒后就回来，日志会写明"这是已知偏差"）；② 下载器内部重试最多遵守 60 秒，因为那段等待占着 worker，超出部分交给域名级冷却；③ 多个 `Retry-After` 头只取第一个能解析的值；④ 503 仍只做单 URL 重试，不会整域冷却（只有 429 / 反爬拦截会）。

### 7.15 线程池：`maxConcurrentTasks` 现在是真上限，缩到 1 之后也能长回来

自适应线程池原先有三个边界问题，凑在一起会让"最大并发任务数"这个配置在最常见的场景里不生效：

| 问题 | 原来的行为 |
|---|---|
| 上限不是配置 | 扩容上限写死 `Environment.ProcessorCount * 4`，`maxConcurrentTasks` 只决定**初始**线程数 → 配 2 也能涨到 4/8/16 |
| 扩容判据踩不到 | 要求"队列 > 50"，而队列被 worker 实时消费：60 页、2 个 worker 在第一个 5 秒采样点就掉到 50 以下；批量小、来得晚的种子更是永远够不着 |
| 缩容不看在途 | 队列见底就砍线程，哪怕还有页面在下载；历史全 0 时自适应还会把高阈值压成 0 |

现在伸缩判据抽到 `CrawlerCore.Services.WorkerPoolTuner`（纯函数，16 条单测钉住），引擎只执行决策：

- **配置即上限**：启动时 `maxWorkerCount = 要求的并发数`，自适应只在 `[1, 配置]` 之间动。日志会打一行 `工作线程池上限：N（本次要求的并发数；自适应扩容不会越过该值）`。
- **扩容看"每个 worker 名下的积压"**（`>= 4`），队列绝对长度只作补充条件。
- **缩容要求"在途请求为 0"**，且仍保留连续 2 次偏低才动手的滞回。
- **阈值下限放到收敛之后**，不再出现"低阈值 > 高阈值"。

**实测 A —— 缩到 1 之后来 12 页晚到种子**（假站每页 1.2s，`maxConcurrentTasks=2`，先跑 3 页快站页面等 13 秒让池子自己缩容）：

| | 线程池日志 | 假站最大并发 | 12 页耗时 |
|---|---|---|---|
| 修前 | 只缩不扩 | 1 | 17.16 s |
| 修后 | `Increased worker count to 2 due to backlog (11 queued, 1 in flight): 积压 11 条 / 1 个 worker（每个 11 条）` | 2 | 10.52 s |

**实测 B —— 配 2 个并发、60 页慢站，看会不会越界**（每页 1.2s，`appsettings.json` 里 `perDomainMaxConcurrency=8`）：

| | 线程池日志 | 假站最大并发 | 60 页耗时 |
|---|---|---|---|
| 修前 | `Increased worker count to 4 due to high queue length (52)` | **4** | 34.78 s |
| 修后 | 无扩容 | **2** | 39.35 s |

修后慢 4.6 秒是应该付的代价：配 2 就是 2，不再是"配 2 实际跑 4"。

> **边界**：① 扩容以 5 秒采样为粒度，12 页的小批量只有一次扩容机会，更小的批次可能在扩容生效前就抓完；② 库调用方 `StartAsync()` 用默认值 5 时，池子就不再涨到机器上限 —— 需要更大并发请显式传参；③ 顺带发现（**未修**）：`POST /api/Monitor/control/start` 请求体里的 `perDomainMaxConcurrency` 不生效，引擎的每域名门控读的是 `appsettings.json`；④ 缩容的"在途为 0"条件靠单测覆盖，E2E 里那一拍太短、不稳定复现。


### 7.16 请求体不再静默失效：白名单 / 每域名并发 / 页数上限可以按轮下发

`POST /api/Monitor/control/start` 的请求体以前有 18 个字段**传了等于没传**：`System.Text.Json` 忽略未知成员、引擎不读，服务端既不报错也不告警。最典型的是 `perDomainMaxConcurrency`——它压根不是 DTO 字段（只存在于 `appsettings.json` 的 `Basic` 段），前端写进 body 就是被静默丢掉，见 7.15 边界 ③。

这一版做了两件事：**能下发的下发，不能下发的说清楚**。

**① 三根旋钮改成按轮生效**（不用改 `appsettings.json`、不用重启）

| 字段 | 以前 | 现在 |
| --- | --- | --- |
| `allowedDomains` / `blockedPatterns` | 只在进程启动时经 `DomainConfigCache` 载入一次 | 每次 start 都按本轮配置重置过滤规则；**空数组 = 沿用现有规则**（不是清空白名单） |
| `perDomainMaxConcurrency` | 不是 DTO 字段，写进 body 也被丢弃 | 真字段，`0` = 沿用 `appsettings.json` 现值，`>0` 立即改写域名门控的默认上限（钳位 1–64） |
| `maxPages` | 有字段、引擎零判据 | 调度器入队口的计数闸门：**本轮最多接受 N 条新 URL**；重复 URL 不占名额，重试不受限 |

```jsonc
// POST /api/Monitor/control/start
{
  "maxConcurrentTasks": 8,
  "perDomainMaxConcurrency": 1,   // 想把某个站点压力压死时最有用
  "maxPages": 4,                  // 试跑限量
  "allowedDomains": ["127.0.0.1"] // 只抓这个域名
}
```

**② 响应里多一张双表，明确告诉你哪些字段没生效**

```json
{
  "message": "Crawler started successfully",
  "warnings": [],
  "configAudit": {
    "applied": ["MaxConcurrentTasks", "MaxDepth", "MaxPages", "RequestDelay", "RespectRobotsTxt",
                "RespectCrawlDelay", "ConditionalRequests", "AllowedDomains", "BlockedPatterns",
                "PerDomainMaxConcurrency", "DataCleaningSettings", "PluginsDirectory"],
    "ignored": ["TimeoutSeconds", "FollowRedirects", "StorageType", "ConnectionString", "OutputDirectory",
                "SeedUrls", "MemoryLimitMB", "MaxQueueSize", "EnableCompression", "RetryPolicy",
                "ProxySettings", "CacheSettings", "MonitoringSettings", "EnableJavascript",
                "JavascriptWaitForSelectors", "JavascriptTimeoutSeconds", "IncludeRawData",
                "EnableAntiBotDetection"],
    "note": "ignored 里的字段只从 appsettings.json 读取…"
  }
}
```

`ignored` 里的 18 项不是"以后会做"，而是**现在就得改 `appsettings.json`**：`TimeoutSeconds` 读的是 `DownloadsConfig.Timeout`，`IncludeRawData` 读的是 `DownloadsConfig.IncludeRawData`，同名不同源。想看清单直接看 `CrawlerEntity/Models/RunConfigAudit.cs`（全部用 `nameof` 引用属性名，DTO 改名编译期就断）。

**实测**（假站 7 页、每页 300ms；种子 = 1 条 `localhost` 白名单外页面 + 6 条 `127.0.0.1` 页面；body 见上；`appsettings.json` 故意留 `perDomainMaxConcurrency=6`）

| 判据 | 修前 | 修后 |
| --- | --- | --- |
| 站点被访问页数 | **7** | **4** |
| 站点峰值并发 | **6** | **1** |
| 命中域名 | `127.0.0.1` + **`localhost`** | 只有 `127.0.0.1` |
| `totalProcessed` | 7 | 4 |

修后日志（四条判据原文）：

```
URL 过滤规则已按本轮配置重置：白名单 1 个域名，黑名单 0 条模式
每域名并发上限已设为 1（只影响未单独设置过的域名）
本轮页数上限：4（按被接受进队列的 URL 计）
已达到本轮页数上限 4，不再接受新 URL：http://127.0.0.1:5490/p5
本轮生效 12 项（…）；18 项只认 appsettings：…
```

> **边界**：① 只接线了这 3 个，剩下 15 个仍只认 `appsettings.json`；② `perDomainMaxConcurrency=0` 表示"沿用现值"，但 UI 若回填当前值再提交就会把 `appsettings.json` 的值覆盖掉，要不要改成可空待定；③ `maxPages` 只管"接受进队列"，已被接受的不清退、重试不计入；④ 重置白名单不清退队列里已有的越界 URL；⑤ `configAudit` 是静态清单，不代表"你填的这个值一定改变了本轮行为"。
>
> **另一个顺带发现（本轮未修）**：域名原子门控的冷却间隔取自 DI 时读到的 `Basic:RequestDelay`，**请求体里的 `requestDelay` 到不了那里**——它只在站点 robots.txt 声明了 `Crawl-delay` 且 `respectCrawlDelay=true` 时参与"取大"。所以第一次跑 E2E 时出现了"配置写并发 6、行为上永远串行 500ms/页"的现象：限速先把并发上限锁死了。`configAudit.note` 里已写明这是条件生效。



### 7.17 `requestDelay` 现在真的限速：以前只在站点声明 `Crawl-delay` 时才生效

`requestDelay` 在请求体里一直是个"看起来配了"的字段：它唯一的消费者是 robots 的 `Crawl-delay` 处理，而那段代码第一行就是"站点没声明就直接返回"。所以**站点 robots.txt 里没有 `Crawl-delay` 时，请求体写 100ms 还是 800ms，行为完全一样**——背靠背地打同一个站。域名门控真正读的间隔来自 `appsettings.json` 的 `Basic:requestDelay`，请求体到不了那里。

现在请求体的 `requestDelay` 会下发到域名门控的默认最小间隔上：

| | 以前 | 现在 |
| --- | --- | --- |
| 站点声明了 `Crawl-delay` | 与配置值取大（原本就对） | 不变：取大 |
| 站点**没**声明 `Crawl-delay` | **完全没限速** | 按请求体的 `requestDelay` 限速（每域名） |
| 运行期把间隔调小 | — | **忽略**：只收紧不放松 |
| `requestDelay: 0` | — | 视为"没填"，沿用现值；真正关限速要改 `appsettings.json` |

"只收紧不放松"是有意的：限速是安全方向的约束，运行期随手放宽（尤其放到 0）是这类系统最典型的事故路径。想放宽请改 `appsettings.json`——那是有留痕的动作。

**实测**（假站 6 页、服务端 0ms、`robots.txt` 故意不写 `Crawl-delay`、body 恒为 `requestDelay=800ms`）

| 二进制 | `appsettings` 的 `requestDelay` | 6 页首末跨度 | 页间间隔均值 | 峰值并发 |
| --- | --- | --- | --- | --- |
| 修前 | 0 | 0.183 s | **0.037 s** | 2 |
| 修后 | 0 | 4.263 s | **0.853 s** | 1 |
| 修后（只收紧对照） | 2 s | 9.989 s | **1.998 s** | 1 |

修后日志：

```
本轮请求间隔按 00:00:00.8000000 生效（来自请求体 requestDelay）
本轮请求间隔按 00:00:02 生效：请求体要 00:00:00.8000000，不高于现值 00:00:02——运行期只收紧不放松
```

> **边界**：① 均值 853ms 比 800ms 高约 50ms，原因是门控被挡下后按 200ms 粒度重排队（`DomainGateRequeueMilliseconds`），间隔本身带 ±0.2s 抖动，`min 0.618 / max 0.99` 就是它；② 想临时跑快只能改 `appsettings.json` 或减并发，不能用 body 把 `requestDelay` 写小；③ 站点声明 `Crawl-delay` 时的"取大"逻辑与计时口径不变；④ 请求体里仍有 14 个字段只认 `appsettings.json`，其中 `timeoutSeconds` / `followRedirects` / `seedUrls` 最值得下一步接线。



### 7.18 `timeoutSeconds` 与 `seedUrls` 接线：一个被 `HttpClient` 锁死，一个根本没人读

这两个字段的毛病不一样：`timeoutSeconds` **有代码在读**（DI 建 `HttpClient` 时用的是 `appsettings.json` 的值），所以"我配了、看起来也对"；`seedUrls` 则是**全仓库无人读**，只调 `control/start` 的调用方会拿到"启动成功、零页被抓"。

| 字段 | 以前 | 现在 |
| --- | --- | --- |
| `timeoutSeconds` | 只认 `appsettings.json`；请求体写了等于没写（`HttpClient.Timeout` 发出首个请求后不可改） | 每轮下发到下载器：**等响应头超过预算就放弃**，客户端自身的 timeout 仍兜底，两者先到点的生效 |
| `seedUrls` | 无人读；必须再调一次 `control/add-seeds` | `control/start` 成功后自动入队，日志写明"本轮随启动入队 N 条" |
| `followRedirects` | 无运行时消费点（`AllowAutoRedirect` 写死为 true） | **仍未接线**（要自己实现跳转链跟随与上限），继续只认 `appsettings.json` |

```powershell
# 一条请求就能起跑：种子随启动入队，不用再补 add-seeds
$body = '{"maxConcurrentTasks":2,"timeoutSeconds":5,"seedUrls":["https://a.example/","https://a.example/p2"]}'
Invoke-RestMethod -Method Post -Uri http://127.0.0.1:5000/api/Monitor/control/start -Body $body -ContentType 'application/json'
```

失败时日志与返回结果都带明确标记（不再让调用方从中文文案里猜）：

```
本轮请求超时：2s（响应头等待与正文单次读的上限；客户端自身 timeout 仍兜底，先到点的生效）
请求超时：2s 内没有收到响应头（本轮 timeoutSeconds；客户端自身的 timeout 仍会兜底，两者先到点的生效）
```

**实测**（假站：3 个快页 + 1 个睡 5 秒才给响应头的 `/slow`；body `timeoutSeconds=2`、`seedUrls` 3 条、**不调** `add-seeds`；`appsettings` 的 `requestDelay` 压 0）

| 二进制 | 阶段一：只调 start，收到种子页 | 阶段二：`add-seeds` 送 `/slow` | 客户端日志 |
| --- | --- | --- | --- |
| 修前 | **0 条**（`totalProcessed=0`） | `END after=5.02s`，等满 5 秒，`totalProcessed` 0→1 | 无"超时"字样 |
| 修后 | **3 条**（`totalProcessed=3`） | **`CLIENT-GONE after=2.01s`**（站点侧探测到对端关闭），慢页未入库 | 2.32 s 处出现"请求超时" |

> **边界**：① 超时仍算"可重试"失败，重试会**重新计一轮预算**，本次观察窗口内只看到 1 次请求，多轮总耗时未实测；② `AdvancedDownloader.Timeout`（正文单次读空闲上限）现在与预算同值，"响应头快、正文慢慢流"的站会更早失败；③ 请求体只能让请求**更早**放弃，不能放大到超过 `appsettings.json` 的 `HttpClient.Timeout`；④ `seedUrls` 是"随启动入队"，`maxPages`、白名单、去重规则照常生效；⑤ `/errors/statistics` 的 `timeoutErrors` 仍为 0——它取存储层落库记录，下载阶段超时根本不入库，这一项没修也不会为了好看去伪造。


### 7.19 `followRedirects` 接线：重定向现在由下载器自己跟，跳数/降级/失败都看得见

以前这个字段改什么都没发生：`AllowAutoRedirect` 写死在 `SimpleHttpClientManager`（下载器主用）、`ProxyManager`（robots 抓取 / 健康探测）和 DI 的 `CrawlerClient` 三处。跟随是 `HttpClientHandler` 的内部行为，跳了几次、跳到哪个主机、有没有被降级成明文，全都没有日志。

现在：

- `followRedirects: true`（默认）——下载器自己跟，最多 **5 跳**；相对 `Location` 按**当前这一跳**解析；只允许 `http`/`https`；`https → http` 的明文降级**直接拒绝**；跨主机记一条 `LogInformation`；`301/302/303` 的 POST→GET 记日志。整条链共用**一个**超时预算（`timeoutSeconds` 不会被跳数放大）。
- `followRedirects: false`——遇到 3xx 直接按**确定失败**处理：结果带 `ErrorType=Redirect` 与 `Location`，不进重试队列、不进浏览器兜底。

```jsonc
POST /api/Monitor/control/start
{
  "followRedirects": false,
  "seedUrls": ["http://127.0.0.1:8412/r1"]
}
```

响应里的 `configAudit` 现在是「本轮生效 **15** 项 / **15** 项只认 appsettings」，`FollowRedirects` 已从"只认 appsettings"里挪出来。

实测（本地假站，`/r1` 301 → `/final1`，`/loop` 302 指向自己）：

- `followRedirects:false`：修前站点被请求 `/r1` + `/final1`、入库 1 条 `200`；修后站点**只收到 `/r1`**，日志「未跟随重定向（followRedirects=false）：… 返回 301 → /final1」，入库 0 条。
- `followRedirects:true` + `/loop`：修前站点被请求 **102 次**；修后 **6 次**（首发 1 + 5 跳），日志「重定向次数超过 5 次」，引擎按 `HTTP 302` 记确定失败。

已知边界：跨主机重定向**不会**重新过 `allowedDomains` 白名单（与旧行为一致，只记日志）；`/api/Monitor/urls` 里看到的仍是起始地址，最终地址只进日志与 trace；5 跳是常量，暂不可配。


### 7.20 `proxySettings` 接线：代理的开/关/池/策略现在真的由请求体决定

`POST /api/Monitor/control/start` 的 body 里一直有 `proxySettings`，但此前它只到控制器为止：`AdvancedDownloader` 构造函数读的是 **DI 启动时那份 `appsettings`**，请求体换不进新实例；`ApplyProxyOptions` 全仓只有测试在调；`RotationStrategy` 没有消费点。

更关键的是旧语义 `this.useProxies = enabled || this.useProxies` —— **代理开过就再也关不掉**，body 里写 `enabled:false` 等于没写。

**现在**

```json
{
  "seedUrls": ["https://example.com/"],
  "proxySettings": {
    "enabled": true,
    "proxyUrls": ["http://127.0.0.1:8080", "http://127.0.0.1:8081"],
    "rotationStrategy": "roundRobin"
  }
}
```

- `enabled: true` → 换池（`ReplaceProxies`）并下发策略，日志「本轮代理：启用 N 个地址，策略 X，代理不可用时拒绝直连」。
- `enabled: false` → 真关（**粘滞已修**），日志「本轮请求体关闭了代理…后续请求直接出网，真实出口 IP 不再被隐藏」。
- **不写 `proxySettings`**（或 `enabled` 缺省）→ 池子与策略都不动。注意这是本轮唯一的语义变更：`ProxySettings.Enabled` 由 `bool`（默认 `false`）改为 `bool?`（默认 `null`）。过去"省略 = 关闭"，现在"省略 = 沿用"；`appsettings` 里显式写值不受影响。
- `rotationStrategy` 支持 `roundRobin` / `random` / `byLatency` / `sticky`（请求体枚举）→ 显式 `switch` 映射到代理池的 6 个 `ProxySelectionStrategy`。**不做数值强转**：`byLatency` 在两侧的序号分别是 2 和 4，强转会静默错位。
- **代理不可用时拒绝直连**：不会因为代理挂了就偷偷直连出去暴露真实出口 IP。

**配置审计**

`start` 响应的 `configAudit` 现在是三段：

```json
{ "applied": [ ... 16 项 ... ],
  "ignored": [ ... 14 项 ... ],
  "partiallyApplied": ["ProxySettings.ProxyTestIntervalMinutes"],
  "note": "..." }
```

`ProxySettings` 从"只认 appsettings"移入 `applied`；`ProxyTestIntervalMinutes` 单独放 `partiallyApplied`，因为它由后台巡检 `ProxyHealthHostedService` 每轮从 `appsettings` 读，**按轮下发会让用户改一个值就重建一条后台计时器**，本轮明确不做。

**实测（同一进程 `on → off` 两轮 + 一组代理不通）**

| 组 | 修前 | 修后 |
| --- | --- | --- |
| on（`enabled=true`，种子 `/seed1`） | 代理日志只有 `LISTEN`，**零条 `PROXIED`**；`ProxySettings` 被列进"15 项只认 appsettings" | 代理日志出现 `PROXIED GET http://…/seed1`；`configAudit` 16/14/partial=1；日志确认启用 1 个地址、`RoundRobin` |
| off（同进程第二轮，`enabled=false`，`/seed2`） | 无从关闭（一直直连） | 代理日志**不再增长**，`/seed2` 直连入库，日志确认关闭 —— 粘滞已修 |
| 代理不通（`enabled=true` + 死端口） | 站点照常收到请求、入库 1 条 `200`、`totalErrors=0`（**假绿**：代理没被使用，直连出网） | 站点**零请求**、入库 **0 条**、日志 `Switching proxy due to Network error` |

**边界（如实）**

① `proxyTestIntervalMinutes` 不认请求体（只进 `partiallyApplied`）。② **headless 兜底不走代理池**：页面被判 shell-only 时 Playwright 那条请求直连，站点日志会多出一条；本轮没动（要给 Playwright 传 `Proxy` 启动参数，属另一项）。③ 代理不通时的失败**不进 `/errors/statistics`**（统计取自落库记录，下载阶段失败不入库，与 `timeoutErrors` 同一个洞，未伪造计数）。④ 4 个策略只验"下发正确"，端到端只跑了 `RoundRobin`；单地址池里任何策略结果都相同，**多地址下的策略差异没有真跑**。

单测 753 → **762**。


### 7.21 `enableJavascript` 三件套接线：能不能渲染、等哪个节点、最多等几秒，现在都由请求体决定

这三个字段以前在 `configAudit.ignored` 里：改请求体完全无效，真正决定渲染行为的是 DI 启动时那份 `HeadlessOptions`。

**现在**

```json
{
  "seedUrls": ["https://spa.example.com/"],
  "enableJavascript": true,
  "javascriptWaitForSelectors": ["#app-ready", ".content"],
  "javascriptTimeoutSeconds": 5
}
```

- `enableJavascript: true` → 允许兜底渲染（日志「本轮 JS 渲染：允许（导航上限 5s，等待 2 个选择器）」）。
- `enableJavascript: false` → **本轮不起浏览器**：判定为壳页后直接返回直连结果，标 `ContentQuality=ShellOnly`，日志「本轮关闭 JS 渲染（enableJavascript=false）」。这样 SPA 空壳不会被算成成功（`shellOnlyPages` 会 +1、`errorRate` 反映出来）。
- **不写这个字段** → 沿用 appsettings 的策略。注意这是语义变更：`EnableJavascript` 由 `bool`（默认 `false`）改为 `bool?`（默认 `null`）。旧默认值一旦接线就等于"所有调用方默认失去渲染"，所以改成"没表态 = 沿用"。
- `javascriptWaitForSelectors` → 渲染时逐条等这些 CSS 选择器；**等不到只记 debug 继续取当前 DOM**（缺一个节点不代表整页没抓到，好坏仍由可见文字量判断）。
- `javascriptTimeoutSeconds` → 同时收紧**导航上限**和**外壳 deadline**。两道闸一起收，否则请求体给 2 秒仍会等满外层 45 秒。

**实测（本地假站，壳页 `visible text 0 chars`）**

| 组 | 修前 | 修后 |
| --- | --- | --- |
| `enableJavascript=false` + 壳页 | 字段被忽略：站点收到 **2 次**请求（直连 + 兜底），日志 `falling back to headless`，`shellOnlyPages=0`、`isSuccess=true` —— 空壳当成功 | 只收到 **1 次**；日志「本轮关闭 JS 渲染」「Page kept as shell-only (JS rendering disabled by request…)」；`shellOnlyPages=1`、`errorRate=100` |
| `javascriptTimeoutSeconds=2` + 2 个选择器 | 无渲染设置日志，兜底按 45 秒等 | 日志「导航上限 2s，等待 2 个选择器」；兜底 `Headless fallback timed out after 2002ms (limit 2s)` |
| `configAudit` | `applied=16 ignored=14 partial=1` | `applied=19 ignored=11 partial=1` |

**边界（如实）**

① 本机未安装 Playwright 浏览器，**"渲染成功"这条路径没有真跑**：验的是设置下发与上限到点，不是"等到了选择器、DOM 出来了"。
② `enableJavascript=true` 不改变行为（沿用原逻辑），只有 `false` 与子字段改变行为，区别只在日志。
③ 导航上限不改 `NetworkIdleTimeout`（仍 5s）；请求体给 2 秒时最坏 2 秒（外壳先到点），不会叠加。
④ 多个选择器是逐个等待，累加上限没有单独封顶，实际被外壳 deadline 兜住。

单测 762 → **773**。


### 7.22 `includeRawData` / `enableCompression` 接线：留不留原始字节、要不要压缩，由请求体说了算

以前这两个字段写在 body 里都不生效：`includeRawData` 的真实开关是 DI 时的 `DownloadsConfig.IncludeRawData`；`enableCompression` 在下载层没有消费者，`Accept-Encoding: gzip, deflate, br` 是写死的一行。

**现在**

```json
{
  "seedUrls": ["https://example.com/"],
  "includeRawData": true,
  "enableCompression": false
}
```

| 字段 | 取值 | 效果 |
| --- | --- | --- |
| `includeRawData` | `true` | 保留原始字节：`≤1MB` 的页面内联进 `RawData`，超过 1MB 写 blobs；日志打 warning（blobs 随页数线性增长） |
| | `false` | 只留解码后的 `Content` 与指纹 |
| | 不写 | **沿用**当前值（`appsettings` 里配的） |
| `enableCompression` | `true` | 请求声明 `Accept-Encoding: gzip, deflate, br` |
| | `false` | 请求声明 **`identity`**（不是"不发这个头"：handler 没开自动解压，静默收到压缩体会解错） |
| | 不写 | **沿用**当前值（出厂为开启） |

两个字段的 C# 类型由 `bool` 改成 `bool?`，这是本项唯一的语义变更：**"没表态"不再等于"关掉"**。否则一次 `control/start` 就会把运维在 `appsettings` 里打开的原始字节保留顺手关掉。

**配置审计**：`configAudit` 现在是 **21 applied / 9 ignored / 1 partiallyApplied**。仍只认 `appsettings` 的 9 项：`StorageType`、`ConnectionString`、`OutputDirectory`、`MemoryLimitMB`、`MaxQueueSize`、`RetryPolicy`、`CacheSettings`、`MonitoringSettings`、`EnableAntiBotDetection`。

**实测（同一进程 A→B 两阶段，1.79MB 页面，假站记录请求头）**

| 组 | 修前 | 修后 |
| --- | --- | --- |
| A：`includeRawData=true`、`enableCompression=false` | 站点收到 `Accept-Encoding=gzip, deflate, br`；`configAudit` 19/11；两项都在"只认 appsettings" | 站点收到 **`Accept-Encoding=identity`**；`configAudit` **21/9**；日志「本轮原始字节：保留」「本轮压缩协商：声明 identity」 |
| B：不写 `includeRawData`、`enableCompression=true` | `gzip, deflate, br` | `gzip, deflate, br`（没表态 → 沿用） |

**边界（如实）**

① `bool → bool?` 是语义变更：靠"省略即 false"的调用方要显式写 `false`。② `includeRawData` 的**落盘效果没有在 E2E 上验证通过**：单测钉住了 `DownloadResult.RawData` 的字节数，但 E2E 里 blobs 目录（`%LOCALAPPDATA%\CrawlerFramework\blobs`）修前修后都没有新增块，`crawler_data` 文件数也没差异 —— 开关确实到了下载器（日志可证），但 `>1MB` 落盘那一支这一轮**没拿到证据**。③ 小页面本来就看不到磁盘差异（≤1MB 内联进结果，存储只留 `Content`）。④ `enableCompression` 只改请求头声明，不改解压逻辑。

单测 773 → **784**。


### 7.23 `retryPolicy` 接线：重试次数改由本轮请求体决定

**问题**：`AdvancedDownloader.DownloadWithRetryAsync` 的重试循环读的是 `this.config.RetryPolicy.MaxRetries` —— `this.config` 是 DI 启动时注入的那一份，请求体进不来。所以 `control/start` 里写 `"retryPolicy": { "maxRetries": 0 }` 想让它"只打一次"，服务端照打 4 次（首请求 + 3 次默认重试），日志和界面都不提"这条没生效"。

**接线方式**

```csharp
// 引擎侧（CrawlerEngine.Lifecycle，位于 IDownloadPolicySink 块之后）
if (this.downloader is IRetryPolicySink retrySink)
{
    var requested = config.RetryPolicy?.MaxRetries;
    retrySink.ApplyRetryPolicy(new RunRetryOptions(requested));
}

// 下载器侧
var maxRetries = this.runMaxRetries ?? this.config.RetryPolicy.MaxRetries ?? 3;
while (retryCount <= maxRetries) { ... }
```

只接 `maxRetries` 一个字段。`initialDelay` / `backoffMultiplier` / `maxDelay` / `retryableStatusCodes` 在下载器里**没有消费者**（退避由 `AdaptiveRetryStrategy` 按域名算，可重试状态码由 `HttpStatusPolicy` 判），硬接进来会造出四个"改了不生效"的开关，所以它们留在 `partiallyApplied`。

**`MaxRetries` 由 `int` 改 `int?`，且不给初值**

`System.Text.Json` 反序列化时对缺失属性保留 C# 初值。若写成 `int? MaxRetries { get; set; } = 3;`，`null` 永远不出现，"没写"和"写 3"仍然分不开 —— 一个在 `appsettings` 里把重试配成 5 次的部署，会被一次不写该字段的 `control/start` 静默改回 3。所以属性不带初值，缺省的 3 次由下载器兜底。

三种取值的行为：

| 请求体 | 行为 | 日志 |
| --- | --- | --- |
| `"maxRetries": 1` | 最多重试 1 次（单页最多 2 次请求） | info「本轮重试：最多重试 1 次」 |
| `"maxRetries": 0` | 不重试，单页只打 1 次 | info「…最多请求 1 次」 |
| 不写 / `null` | 沿用 `appsettings` 或 `Program.cs` 的值 | debug「沿用配置值」 |
| 负数 | 按 0 处理 | warning |

负数按 0 而不是原样传：循环条件是 `retryCount <= maxRetries`，传 -1 会**一次都不打**，那不叫"不重试"，叫"不请求"。

**审计表**：`RetryPolicy` 移入 `applied`（22 项），`ignored` 8 项，`partiallyApplied` 5 项。

**实测**（假站 `/fail` 恒 500，判据 = 站点收到几次请求，统一 15 秒观测窗口）

| 组 | 请求体 | 修前 | 修后 |
| --- | --- | --- | --- |
| A | `maxRetries = 1` | 3 | **2** |
| B | `maxRetries = 0` | 3 | **1** |

修前 A 与 B 相同 → 请求体写了等于没写；修后 A = B + 1 → 正好是"1 次首请求 + N 次重试"。

夹具上有两个坑值得记：500 的响应体不能太短（否则被判 shell-only、触发直连的 headless 兜底，多打一次）；观测窗口要短于引擎的失败 requeue 间隔（实测约 23 秒）。


### 7.24 退避三参数接线：`initialDelay` / `backoffMultiplier` / `maxDelay` 现在真的生效

**问题**：`retryPolicy` 里这三个字段一直摆在配置里（1s / 2.0 / 5min），但**没有任何代码读过**。重试等待来自 `ErrorHandlingService.GetRecommendedDelay` 里写死的一段：

```csharp
基数 = 按错误类型取（网络 2s / 超时 5s / 反爬 10s / 并发 1s / 其余 3s）
延迟 = 基数 × 1.5^retryCount        // 乘数写死 1.5
上限 = 60 秒                          // 上限写死
```

所以 `initialDelay` 调成 1 秒完全没有效果，改 appsettings 也一样。注意区分：`AdaptiveRetryStrategy` 只回答"要不要重试"（`ShouldRetryAsync`），**不产生等待时长**。

**接线方式**

```csharp
// 引擎侧（CrawlerEngine.Lifecycle）
var backoff = policy is null ? null
    : new RetryBackoff(policy.InitialDelay, policy.BackoffMultiplier, policy.MaxDelay);
retrySink.ApplyRetryPolicy(new RunRetryOptions(policy?.MaxRetries, backoff));

// 下载器重试循环
delay = this.errorHandlingService.GetRecommendedDelay(lastException, retryCount, this.runBackoff);

// ErrorHandlingService：缺省值必须等于历史实现
var baseDelay = backoff?.InitialDelay ?? defaultBaseDelay;   // 按错误类型
var multiplier = backoff?.Multiplier ?? 1.5;
var cap = backoff?.MaxDelay ?? TimeSpan.FromSeconds(60);
```

`initialDelay` / `backoffMultiplier` / `maxDelay` 三个字段都由 `TimeSpan?` / `double?` 承载，**且不给初值** —— 理由与 7.23 的 `MaxRetries` 相同：`System.Text.Json` 对缺失属性保留 C# 初值，留着 `= 1s / 2.0 / 5min` 就等于把"没表态"变成"写死"，一次升级就会把所有部署的退避节奏改掉。

**逐字段回落**：请求体 → DI 那份 config → 历史实现。三个都没着落时传 `null`，走原来那段代码。

**两个反向值就地纠正**：乘数 < 1 会让"退避"变成"越重试越急"，按 1 处理并打 warning；上限 < 0 按 0 处理。

**实测**（假站 `/fail` 恒 500，判据是下载器日志里的 `Retrying ... after Nms delay`）

| 组 | 请求体 | 修前 | 修后 |
| --- | --- | --- | --- |
| A | `initialDelay="00:00:01"`, `backoffMultiplier=2.0` | 3000 / 4500 / 3375 ms | **2000 / 4000 / 8000 ms** |
| B（护栏） | 不写退避 | 3000 / 4500 / 6750 ms | **3000 / 4500 / 6750 ms** |

A 组修后严格 `1s × 2^n`，日志打「本轮退避：基数 1s、乘数 2、上限 60s」；B 组两边一个毫秒都没差，且都没有这行日志 —— 没表态就完全走历史实现。`configAudit` 两组均为 `22 / 8 / 2`。

判据为什么不用站点时间戳间隔：实测间隔里还混着域名门控等待，A 组站点间隔 3.77s 对不上任何理论值，用它当判据会把结论带偏。

**仍未接**：`retryableStatusCodes`。配置是白名单语义（`["5xx","429","408"]`），现有判据是 `HttpStatusPolicy` 的黑名单（400/404/405/410/413/422 不重试），两者在 403、451 上结论相反，要同时改下载器、headless 兜底、引擎 worker 三处调用点。


### 7.25 `redirectPolicy`：跨主机跳转能拦了，跳数上限能改了

**问题**：跳转链以前只判协议和 https→http 降级。换了主机只写一条 `重定向跨主机` 日志就继续发 —— `allowedDomains` 拦得住"爬出站外的新链接"，拦不住"站内页 302 到站外"。跳数上限 5 也写死在代码里。

**用法**

```json
{
  "seedUrls": ["https://example.com/"],
  "redirectPolicy": {
    "crossHostRedirects": "same-host",
    "allowedRedirectHosts": ["*.example.com", "cdn.example.net"],
    "maxRedirects": 3
  }
}
```

| `crossHostRedirects` | 行为 |
| --- | --- |
| `follow`（默认） | 跨主机照跟，只记日志 —— 升级前后行为完全一致 |
| `same-host` | 换主机即**确定失败**（`ErrorType=Redirect`，不重试、不落浏览器兜底） |
| `allow-list` | 只跟白名单主机；白名单为空等于拒绝所有跨主机 |

`allowedRedirectHosts` 支持 `cdn.example.com` 与 `*.example.com`（标签边界匹配：`*.example.com` 不命中 `evil-example.com`），只在 `allow-list` 下参与判定。`maxRedirects` 小于 1 按 1 处理。

**写错策略名会往严的方向走**：`samehostt` 这类无法识别的值按 `same-host` 处理并打 `LogError`。这个策略唯一的用途就是限制，静默退回 `follow` 等于用户以为上了锁、其实门没开。

**实测**（假站同端口监听 `127.0.0.1` / `127.0.0.2`，判据 = 站点收到的请求行）

| 组 | 请求体 | 修前 | 修后 |
| --- | --- | --- | --- |
| A 护栏 | 不写 `redirectPolicy` | 两跳照跟 | 两跳照跟（一个字节没差） |
| B 核心 | `same-host` | 两跳照跟（字段被忽略） | 只有第一跳，日志"拒绝跨主机重定向" |
| C | `maxRedirects=2` + 自环 | 6 次请求（5 跳上限） | 3 次请求（2 跳） |
| D 正控 | `allow-list` + `127.0.0.2` | — | 两跳放行 |

**接线时踩到的坑**：引擎手里的下载器是 `HeadlessFallbackDownloader` 这层壳。壳没实现 `IRedirectPolicySink` 时，引擎那句 `is IRedirectPolicySink` 直接不成立，整块策略被**静默跳过** —— 第一版修后跑出来与修前完全一致，日志里一行策略都没有。现在壳补上转发，引擎侧也会在"下载器不接收策略、而请求体确实写了"时打 Warning。

`configAudit` 变为 `23 / 8 / 3`：`RedirectPolicy` 进 applied，`RedirectPolicy.AllowedRedirectHosts` 进 partiallyApplied（策略不是 `allow-list` 时它不参与判定）。

**注意**：`same-host` 是严格主机相等，不看端口也不看子域 —— `example.com` 跳 `www.example.com` 会被拒，要容忍子域请用 `allow-list` + `*.example.com`。

### 7.26 反爬检测开关（`enableAntiBotDetection`）

`control/start` 的 `enableAntiBotDetection` 以前是一个没有电线的开关：下载器判据读的是 DI 启动时那份配置，请求体里的值没有任何下发通道，写 `true` 不会开始检测、写 `false` 也关不掉已配好的检测，两种情况都没有日志。

现在是字段级三态：

| 请求体 | 行为 |
| --- | --- |
| `true` | 本轮开启；`AntiBotDetectionService` 没注入时打警告并跳过 |
| `false` | 本轮关闭（显式关，优先于配置） |
| 不写 | 沿用配置值，不覆盖 |

为什么必须是"三态"而不是 `bool`：`false` 和"没写"在 JSON 里都是 falsy，如果下发层收 `bool`，每次 `control/start` 都会顺手把运维配好的检测关掉。

**开启后会做什么**：抓取成功且内容体非空时跑检测（内置判据含 JS 挑战页特征词），命中即判失败：`ErrorType=AntiBot`、`StatusCode=403`，并且**不落无头浏览器兜底**（换个客户端去撞同一堵墙只会再被拦一次）。

**关于 appsettings 的 `crawlerConfig:AntiBot:enableDetection`**：这个键在 Monitor 里**不生效**。宿主调的是 `AddAdvancedCrawler()`（不带 configure 回调），容器里的 `AdvancedCrawlConfiguration` 是出厂默认对象，appsettings 的这份值进不去。启动时如果两边不一致会打一条警告，把事实说清楚；本轮没有把它接上，因为仓库默认值是 `true`，接上等于让所有按默认配置启动的实例升级后立刻开始检测 —— 那是一个需要单独决定的默认行为变更。要按轮次控制，请用请求体。

**实测**（假站返回含 `Checking your browser` 的正文页，判据 = 站点收到的请求行 + `/api/Monitor/urls`）

| 请求体 | 修前 | 修后 |
| --- | --- | --- |
| `true` | 200 / 569 字符，判定成功（检测没跑） | 403 `AntiBot`，`JavaScript challenge detected`，站点只收 1 次请求 |
| `false` | 200 / 569 | 200 / 569，日志「本轮反爬检测：关闭」 |
| 不写 | 200 / 569 | 200 / 569，无检测日志（沿用出厂默认 `false`） |

`configAudit` 变为 `24 / 7 / 3`：`EnableAntiBotDetection` 从"只认 appsettings"挪进 applied。

**顺带修掉的一个记账错误**：反爬拦截属于"可自动恢复"，会先走一次重试；以前重试预算用尽后落到统一失败处理时，反爬异常没被带出去，结果被记成 `ErrorType=Other`，兜底层认不出来就去起了浏览器。现在拦截结论一路带到终局（403 + `AntiBot`），日志里会出现 `skip headless fallback`。

**遗留**：`/api/Monitor/errors/statistics` 的 `antiBotErrors` 仍会是 `0` —— 那个数只统计落库记录，反爬失败不落库。未落库的终局失败改由 7.27 的 `runtime` 段单独列出。

### 7.27 终局失败的 `runtime` 段（`/errors/statistics`）

`/api/Monitor/errors/statistics` 顶部那组数字（`totalProcessed` / `antiBotErrors` / `timeoutErrors` …）来自存储层，只统计**落库**的记录。而下载失败、解析失败这类终局失败根本不落库，于是"日志里明明有、页面上一直是 0"。

现在多了一段 `runtime`，两者**并列展示、不相加**：

```json
{
  "antiBotErrors": 0,
  "runtime": {
    "ledger": "runtime-deadletter",
    "since": "2026-12-25T07:25:31+08:00",
    "total": 1, "antiBot": 1, "network": 0, "timeout": 0, "http": 0, "parse": 0, "unknown": 0,
    "recent": [{ "url": "http://…/plain", "statusCode": 403, "errorType": "AntiBot", "message": "JavaScript challenge detected" }],
    "note": "本进程本轮进了死信的终局失败（不落库，故不在上面的历史计数里）"
  }
}
```

- **记什么**：进了死信的终局失败，一条 URL 只记一次；每轮 `control/start` 清零。
- **不记什么**：还在重投队列里的失败不记（记了会把"反爬 N 条"变成"重试了 N 次"）。
- **为什么不相加**：上面是"已落库记录的累计"（跨进程），下面是"本进程这一轮的死信"。口径不同，混成一个数就对不上账。
- **类型归一化**：有明确 `ErrorType` 且属于分类表（Network / AntiBot / Timeout / Http / Parse / Unknown / ContentInsufficient）时直接采用；明确但不在表里的归 `Unknown`，**不按状态码硬猜**（否则 `ErrorType=Redirect` + 302 会被推成 Parse）。

**顺带修的悬空条目**：反爬拦截原本按 `retryable: True` 重投，而同一支代码已经给整个域名上了冷却，重投回来的请求在冷却窗口里干等——15 秒窗口内站点只收到 1 次请求，URL 既不成功也不记失败。现在反爬拦截直接进死信，日志里会看到 `URL failed permanently (non-retryable)`。

**边界**：账本在内存里，进程重启清零；目前只覆盖"下载失败进死信"和"解析失败"两类；`429` 仍按可重试处理（它同样会被域名冷却挡住，语义待单独决定）；`download exception` 那条重投路径暂不记账。

### 7.28 失败可见性：`runtime` 段的 `deferred`（重投中）与 `RateLimited`

下载失败分两类：**终局**（进了死信，`runtime.total` 那一栏）和**重投中**（`FailAsync` 判定可重试、已放回队列）。以前只有第一类看得见，第二类既不成功也不失败，接口上是个空档。现在 `GET /api/Monitor/errors/statistics` 的 `runtime` 段给出三栏：

| 字段 | 含义 |
| --- | --- |
| `deferredTotal` | 本轮截至目前「已重投、尚未终局」的失败**次数**（不是 URL 数：同一 URL 重投 3 次就是 3） |
| `deferredByType` | 按错误类型分组的同一批次数，键是分类表里的正规拼写 |
| `deferredRecent` | 最近 20 条现场：`url` / `statusCode` / `errorType` / `message` / `at` |

同时：

- `runtime.rateLimited`：429 的固定计数。`ErrorType=RateLimited` 由下载器写死，已加进 `CrawlErrorSummary.AllTypes`，不再被归成 `Unknown`。
- 语义上 `total`（终局）与 `deferred`（重投中）互斥，同一 URL 只有终局那一刻才进 `total`。

**429 的行为没变**：仍然可重试、仍然先给整域冷却（`Retry-After` 参与冷却时长），冷却结束再重投；`deferred` 只是把这段期间的状态显示出来。

**顺带修掉的一处重复重投**：下载器抛异常时，引擎原先会在 catch 里自己放回队列一次，随后 `ProcessRequestAsync` 的 `scheduler.FailAsync` 又会放一次，同一 URL 被排两遍。现在只保留调度器那一处决策。注意：普通的连接失败不会走到这里（下载器自己就转成了 HTTP 500 失败结果），只有下载器真的抛出（被释放后调用、插件下载器抛出等）才触发。

**已知边界**：`deferred` 只在内存，进程重启即丢；没有过期时间，只在每轮 `StartAsync` 时清零。

### 7.29 解析失败：重投只投一次，且重投中在 `runtime.deferred` 里看得见

解析失败分两种入口：解析器返回空结果、解析器抛异常。两者最后都落到 `scheduler.FailAsync`。变化有三点：

- **抛异常那条不再自己重投**。原来 `ParseContentAsync` 的 catch 里会 `RetryCount++` + `AddUrlAsync` 一次，`FailAsync` 再投一次 —— 同一条 URL 排两遍。现在只有 `FailAsync` 一处决策。
- **`retryable` 不再恒为 true**。旧代码 `FailAsync(request, "parse returned no result")` 走默认参数，解析失败无论自适应策略怎么判都会被重投；现在把「策略允许重投吗」的答案随失败现场一起返回，然后一次性传给 `FailAsync`。
- **解析重投中进 `deferred` 一栏**。以前解析失败重投中的 URL 既不成功也不失败，页面上看不见；现在 `runtime.deferredByType.Parse` 会显示它，`deferredRecent` 里带 `parse exception: <异常类型>`。

锚点：`/api/Monitor/errors/statistics` → `runtime.deferredTotal` / `deferredByType` / `deferredRecent`（字段定义见 7.28）。

**语义保持**：`IErrorHandlingService.HandleParseException` 返回兜底结果时仍算解析成功；解析失败仍不落库，只在 `runtime` 段可见，终局时算 `Parse`、`statusCode` 记 0。

**已知边界**：域名熔断打开时解析失败会直接进死信（既有语义）；存储阶段（`StoreResultAsync`）的失败仍由外层异常兜住，不分类、不进账本。

### 7.30 存储失败：`runtime.storage` + `historyAvailable`（存储坏了也看得见）

存储阶段（`StoreResultAsync`）失败以前会冒到最外层异常处理：`FailAsync` 用默认参数、不进失败账本、统计里只能落到 `Unknown`。现在与下载/解析同形：

- 按 `Storage` 分类，`FailAsync` 单点决策（可重投上报），按返回值分别进 `runtime` 的死信栏或 `deferred` 栏；
- `runtime` 段新增固定字段 `storage`；
- 解析失败/下载失败的现场不受影响（各自仍记 `Parse` / 原状态码）。

**同时修掉一处"失败自己看不见自己"的缺陷**：`GET /api/Monitor/errors/statistics` 原本依赖存储读，存储一坏就整体 500 —— 于是"存储失败"这件事反而完全不可见。现在历史计数降级为零并标注：

| 字段 | 含义 |
| --- | --- |
| `historyAvailable` | `false` 表示存储历史读不出来（磁盘/权限类故障），上面的 `totalProcessed` / `totalErrors` / 各 `*Errors` 全部按 0 返回 |
| `historyNote` | 降级原因说明，`historyAvailable=true` 时为 `null` |

`runtime` 段（`deferredTotal` / `deferredByType` / `deferredRecent` / `recent`）是内存口径，不依赖存储，因此存储坏掉时它仍然可用 —— 这正是它的价值所在。

**判读提示**：看到 `historyAvailable=false` 时不要相信上面的 0，要结合 `runtime` 与 `historyNote` 一起看。

**已知边界**：存储失败在本节统一按可重投上报（重试预算用尽才进死信）；按异常类型区分永久/瞬时已由 7.31 处理；磁盘满时日志文件本身也可能写不进去（仍在）。

### 7.31 存储失败按异常类型分「可重试 / 永久」

7.30 把存储失败接进账本时一律按可重投上报，这对权限类错误明显过头：同一个 ACL 下重试一百次也是同样的 `Access denied`，代价是一个页面把目标站点打了 4 次、`deferred` 栏灌进 3 条噪声才进死信。现在按异常类型先判一次。

判定表（`CrawlerCore/Retry/StorageFailurePolicy.cs`）：

| 异常 | 判定 |
| --- | --- |
| `UnauthorizedAccessException` / `DirectoryNotFoundException` / `PathTooLongException` / `NotSupportedException` | 永久（直接进死信） |
| `IOException` 且 `HResult == 0x80070070`（磁盘满） | 永久，原因标注 `permanent: disk full` |
| `IOException`（其余）/ `TimeoutException` | 瞬时（可重投，次数由调度器预算控制） |
| 其他未知异常 | 瞬时（宁可多试一次由预算兜住，不丢页） |

失败原因会带上判定标注，账本与日志里能直接看出为什么没重试：

- `storage exception: UnauthorizedAccessException (permanent)`
- `storage exception: IOException (permanent: disk full)`
- `storage exception: IOException (transient)`

**实测（假站单页 + 存储目录 deny-write ACL，观测 16s，`maxRetries=1`）**

| 观测点 | 修前 | 修后 |
| --- | --- | --- |
| `runtime.deferredTotal` | 3 | 0 |
| `runtime.deferredByType` | `{"Storage":3}` | `{}` |
| 站点 `/` 请求次数 | 4 | 1 |
| 死信原因 | `storage exception: UnauthorizedAccessException` | 同左 + `(permanent)` |

`runtime.total=1`、`runtime.storage=1` 两轮一致：结论仍是死信，变的只是到达死信的路。

**已知边界**：瞬时分支只有单测覆盖，没有 E2E（本机难稳定造出「可写但句柄被占」的 `IOException`）；未知异常按瞬时处理是偏保守的取舍；存储不可用时 `GET /api/Monitor/status` 仍返回 500 + `{"error":"..."}`（首页轮询入口），已由 7.32 处理；磁盘满时日志本身也可能写不进去。

### 7.32 `/status` 的存储降级 + 错误响应不再回显本机路径

存储"初始化时建目录成功"不等于"运行时可读"：目录被改权限、磁盘被摘、句柄耗尽都会让 `COUNT` 抛。原来这一抛就把整个 `/status` 打成 500，body 还是 `{"error":"Access to the path 'D:\...\metadata\url_states' is denied."}` —— 首页轮询入口既拿不到数字，又把本机绝对路径回给了调用方。

现在拆成两件事：

| 字段 | 含义 |
| --- | --- |
| `storageReady` | 存储**初始化**完成没（既有字段，语义不变） |
| `storageAvailable` | 存储**现在读得动**没（新增；和 Ready 是两个问题） |
| `storageNote` | 降级原因，固定说明文案，不含路径与异常原文 |
| `totalProcessed` | 读不出来时为 `null`（不是 0：0 表示"真的没有记录"） |

读失败时 `isRunning` / `dedup` / `maintenance` / `proxy` 照常返回 —— 它们都在内存里，存储坏了也不该跟着消失。

**错误响应脱敏**：三个控制器共 24 处 `error = ex.Message` 改为 `SafeErrorText.Sanitize(ex.Message)`（`CrawlerCore/Diagnostics`）。抹掉 Windows 盘符路径、UNC 路径、Unix 绝对路径（URL 不误伤），压成一行，限长 300。**语义保留**：仍是原始消息文本，只是路径变 `<path>`，业务中文提示不动。

**实测（store 目录 deny-write ACL，Monitor 独立启动、不跑爬虫）**

| 观测点 | 修前 | 修后 |
| --- | --- | --- |
| `GET /status` | **500** | **200**，`storageAvailable=false`、`totalProcessed=null` |
| `GET /status` body 含绝对路径 | 是 | 否 |
| `GET /statistics` | 500 + `... 'D:\...\url_states' is denied.` | 500 + `... '<path> is denied.` |

**已知边界**：只抹路径、不做分级（所有端点同一句话）；正则不保证覆盖所有自造路径形态；响应里没有 `traceId`；`/statistics`、`/urls` 存储坏时仍是 500（只是不再泄露路径），未做降级。

**E2E 注意**：`dotnet test` 不会把新的 `CrawlerCore.dll` 拷进 `CrawlerMonitor\bin`，改完核心库必须 `dotnet build CrawlerFramework.sln` 再起 Monitor，否则测的是旧二进制。


### 7.33 错误响应 traceId + 分级、deferred 生命周期、429「限速等待中」

7.32 把本机路径从错误响应里抹掉了，但抹完还是"一句话"：调用方报"报错了"，运维在日志里按时间戳猜是哪一条；I/O 类消息抹掉路径后仍可能带出目录层级、表名片段。另外两个数字一直缺口径——`deferredTotal` 是累计量，跑完一轮后长期挂在某个数上，看着像"还欠着 N 个"；`rateLimited` 也是累计量，压测时看到一个非零值分不清"在守 Retry-After"还是"卡死了"。

**500 响应现在长这样**（三个控制器 21 处 `catch` 统一收敛到 `ErrorResponses.ServerError`）：

```json
{
  "error": "服务端内部错误，详情见服务端日志（traceId: f8af49d06a14bc294e5e8f1bb63b4a7e）",
  "level": "log",
  "traceId": "f8af49d06a14bc294e5e8f1bb63b4a7e"
}
```

- `level = "user"`：参数/状态类异常（`ArgumentException` 家族、`InvalidOperationException`、`NotSupportedException`、`FormatException`），`error` 是脱敏后的原文，调用方能照着改请求。
- `level = "log"`：其余一律（I/O、权限、超时、数据库、空引用），`error` 换成固定文案，原文只进服务端日志。
- 分级按**异常类型**判定，不按文案关键词；`switch` 的默认分支落 `log`，新异常类型默认不回原文。
- `traceId` 取 `Activity.Current.TraceId`（与请求日志同口径），没有 Activity 时退回 `HttpContext.TraceIdentifier`。日志模板同步带上它：`{Operation} failed (traceId: {TraceId}, exposure: {Exposure})`，所以在面板上看到 id 就能在日志里搜到同一条。
- `ConfigController` / `ExportController` 原有的 `success` 字段照旧返回（`success: false` 在最前）。

**`/api/Monitor/errors/statistics` 的 `runtime` 段新增 6 个字段**：

| 字段 | 含义 |
| --- | --- |
| `deferredTtlSeconds` | TTL 口径，默认 600 秒（`RunFailureLedger.DefaultDeferredTtl`） |
| `deferredLive` | TTL 内、仍在重投窗口里的条数 |
| `deferredStale` | 超过 TTL、视为沉寂的条数 |
| `deferredDropped` | 因内部只留 20 条样本而被挤掉的累计条数 |
| `rateLimitedWaiting` | 冷却中的域名列表，按剩余秒数降序 |
| `rateLimitedWaitingCount` | 上表条数 |

`rateLimitedWaiting` 单条形如：

```json
{
  "domain": "127.0.0.1:8993",
  "url": "http://127.0.0.1:8993/rate",
  "retryAfterSeconds": 5,
  "waitSeconds": 5,
  "untilUtc": "2026-12-25T11:20:36.1415301+08:00",
  "remainingSeconds": 2.1
}
```

`remainingSeconds` 是实时算的（`untilUtc - now`），不是把 `Retry-After` 原样回显。只有 429 会登记；AntiBot 触发的同段冷却不登记，因为它的时长由 `MaxCooldownSeconds` 决定、与 `Retry-After` 无关，混进同一个列表会让"剩余秒数"失去含义。

**`deferredTotal` 的语义没变**：它仍然是"本轮确实发生过多少次推迟重投"，TTL 不会把它抹掉；`deferredLive` / `deferredStale` 回答的是另一个问题"现在还有多少在重投中"。看板判"还欠不欠活"请看 `deferredLive`。

实测（假站 `/rate` 返回 `429 + Retry-After: 5`，seed 一个 URL，观测 8s）：

| 观测项 | 修前 | 修后 |
| --- | --- | --- |
| `runtime` 段 keys | 17 个，无 `deferredTtlSeconds` / `deferredLive` / `deferredStale` / `deferredDropped` / `rateLimitedWaiting` / `rateLimitedWaitingCount` | 23 个，上述 6 个齐全 |
| `deferredTotal` / `deferredByType` | 1 / `{"RateLimited":1}` | 1 / `{"RateLimited":1}` |
| `deferredLive` / `deferredStale` / `deferredDropped` | — | 1 / 0 / 0 |
| `rateLimitedWaitingCount` | — | 1（`127.0.0.1:8993`，`retryAfterSeconds:5`，`remainingSeconds:2.1`） |
| deny-write 下 `/statistics` | `500 {"error":"Access to the path '<path> is denied."}` | `500 {"error":"服务端内部错误，详情见服务端日志（traceId: f8af…）","level":"log","traceId":"f8af…"}` |

已知留白：`level:"user"` 没有 E2E 样本（控制器里没有可被外部请求触发的参数类抛出点），只有 6 条单测覆盖；`deferredDropped` 只在 21 条以上不同 URL 的 429 才会非零，本轮单 seed 只确认了字段存在。


### 7.34 种子入口校验、状态码跟随分级、存储读失败降级成 503

7.33 之后还剩三处"数不撒谎"上的漏洞，本批一起补。**其中第 2 条是行为变化**，升级前请先看。

**1. 非法种子不再"报成功"**

以前 `POST /api/Monitor/control/start` 传 `seedUrls: ["notaurl"]` 会返回：

```json
{ "message": "Crawler started successfully", "warnings": [], "configAudit": { "...": "..." } }
```

而实测那只脏种子既不会被抓、也不报错（`runtime.total=0`、`unknown=0`、站点 0 次请求）——"启动成功"与"什么都没干"同时成立。现在入口就校验：

```json
{
  "error": "seedUrls[0]：不是合法的绝对 URL（需要 http:// 或 https:// 开头）：notaurl",
  "level": "user",
  "traceId": "116d162c5789e3bdeb880fc839037654"
}
```

- 规则：绝对 URL、只允许 `http`/`https`、必须有主机名、非空；空白与重复项在入队前被规整掉。
- 校验在引擎的 `AddSeedUrlsAsync` 里，所以 `control/start` 的请求体种子、`control/add-seeds`、CLI/程序内调用过的是同一道关。
- 校验发生在 `StartAsync(workerCount)` **之前**：被拒时 `isRunning=false`，不会留下"报错了但爬虫在跑、零种子"的半成品。

**2. 状态码跟着分级走（行为变化）**

7.33 加了 `level` 字段但状态码一律 500，于是出现"说这是你的错，却回服务端故障码"：

| 请求 | 7.33 | 现在 |
| --- | --- | --- |
| `GET /api/Monitor/urls/notaurl` | `500` + `{"level":"user"}` | `400` + `{"level":"user"}` |
| `POST /control/start` 非法种子 | `500`（任何异常都 500） | `400` + `{"level":"user"}` |
| 存储/IO 类故障 | `500` + `{"level":"log"}` | `500` + `{"level":"log"}`（不变） |

调用方若按"500 就是服务端故障"分流，现在要同时看 `level`（`user` → 改请求；`log` → 稍后重试并拿 `traceId` 查日志）。

**3. 存储读不动时给 503，不再整体 500**

存储目录被改权限、磁盘被摘、后端超时时，`/statistics`、`/urls`、`/urls/{url}` 以前直接 500（面板会停在上一次的数字）。现在：

```
HTTP/1.1 503
Retry-After: 5

{
  "error": "存储读取失败（磁盘/权限/后端超时）：历史数据暂时不可用，稍后重试",
  "level": "log",
  "traceId": "860f2c72e3ae48b6a60cfe66ebb2ad77",
  "storageAvailable": false,
  "storageState": "Unreadable",
  "retryAfterSeconds": 5
}
```

- 只降级 I/O 与超时（`UnauthorizedAccessException`、`DirectoryNotFoundException`、`PathTooLongException`、`IOException`、`TimeoutException`）；`ArgumentException`、`NullReferenceException` 这类代码缺陷仍走 500，不被降级掩盖。
- 面板的 `showStorageHint` 新增 `Unreadable` 分支：橙色提示 + 固定文案 + `traceId` + "5 秒后自动重试"，不再套用"正在初始化（已 0.0s）"那句话，也不再写 0 冒充"零数据"。
- 正常路径不受影响：可写存储下 `/statistics` 仍 200。

单测 **899 → 916**（+17：种子校验 8 例、存储读失败判定 9 例）。面板提示卡的视觉表现只核对了 `GET /` 返回 200 且脚本含该分支，**未做浏览器目视验证**。


### 7.35 503 只剩一套字段、错误入口合并成 `Fail`、四个读端点纳管

**1. 503 的正文统一了**

以前有两种 503：存储初始化没完（字段是 `storageState` / `storageInitSeconds` / `hint`）和初始化完了但读不动（字段是 `storageAvailable` / `storageState:"Unreadable"` / `traceId`）。同一个状态码两种说法，面板要写两套判断。现在共用一条正文，9 个键恒定存在：

```json
{
  "error": "存储读取失败（磁盘/权限/后端超时）：历史数据暂时不可用，稍后重试",
  "level": "log",
  "traceId": "68b78acd8593e21e873db956e1558b65",
  "storageReady": true,
  "storageAvailable": false,
  "storageState": "Unreadable",
  "storageInitSeconds": null,
  "retryAfterSeconds": 5,
  "hint": "初始化已完成但读不动（权限/磁盘/后端超时）：过一会儿可能自己好，面板按 Retry-After 重试即可；持续失败请看 traceId 对应的日志。"
}
```

差别只在 `storageState`（`Initializing` / `Failed` / `Unreadable`）：初始化阶段 `storageReady:false`、`storageInitSeconds` 有值；读失败时 `storageReady:true`、`storageInitSeconds:null`。`Retry-After` 头与正文 `retryAfterSeconds` 同源。

**2. 错误入口合并为 `Fail`**

`ServerError`（第 75 项）与 `BadRequest`（第 76 项加的别名）做的是同一件事，名字却一个说"服务端错误"一个说"请求错误"，而实际状态码由异常分级决定。现在只有一个入口：

- `ErrorExposure.User` → `400`，`error` 是脱敏后的原文（用户能照着改）
- `ErrorExposure.Log` → `500`，`error` 是固定文案 + `traceId`
- 503（存储暂时不可用）不在这个入口里，走 `StorageGateResponse`

23 处调用点改名为 `Fail`，行为不变（可写存储下 `POST /control/start` 传 `notaurl` 仍是 `400 {"level":"user"}`）。

**3. 四个读存储的端点纳管（含上一批的一处误判）**

7.34 说 `/errors/distribution`、`/errors/recent`"读账本内存、不碰存储"——**这句是错的**：前者调 `GetErrorSummaryAsync`，后者调 `GetRecentAsync(onlyFailures: true)`，都读存储。deny-write 下实测修前全是 500，现在与 `/statistics` 一致：

| 请求（deny-write） | 7.34 | 现在 |
| --- | --- | --- |
| `GET /api/Monitor/errors/distribution` | `500` + `level:"log"` | `503` + `Retry-After: 5` + 上面那条正文 |
| `GET /api/Monitor/errors/recent?count=5` | `500` | `503` 同上 |
| `GET /api/Monitor/statistics` | `503` 但只有 6 个键 | `503` 9 个键 |
| `POST /api/Export/urls` | `500 {"success":false,…}` | `503` 同上 |

`/export` 只降级"读存储"那一步：写临时文件失败、序列化失败属于另一类问题，重试不会变好，仍走 500。

可写存储回归：四个端点全 200（export 返回 2 字节 `[]`）。

单测 **916 → 921**（+5：503 正文的两种工厂、空 traceId、level、常量同源）。**初始化阶段的 503 没有 E2E**：文件存储初始化是毫秒级，本机造不出「初始化中」窗口，该形态只有 2 条单测覆盖。

### 7.36 读写两侧的存储故障判定合并、503 增 `retryable`、错误统计页不再显示假 0

**问题**：同一个"存储坏掉"的现场，项目里有两套判定表，结论相反。

| 异常 | 写侧 `StorageFailurePolicy` | 读侧 `StorageReadFailure` |
| --- | --- | --- |
| 权限被拒 / 目录不存在 / 路径过长 | 永久失败，重试无用 | 503 + `Retry-After: 5`，文案"稍后重试" |
| `DbException`（MySQL/Mongo 断连） | 可重试 | 不在白名单 → **500** |

权限问题永远不会自己好，读侧却让面板每 5 秒重试一次；数据库断连答 500，把排障方向指向"代码有 bug"。另外 `/errors/statistics` 用 `catch (Exception)` 兜住一切异常、统一说成"磁盘/权限类故障稍后重试"，连空引用这种代码缺陷也被伪装成磁盘问题；面板 `ErrorStats` 页则直接 `await .json()` 把 503 正文当统计数读，全部渲染成 `0`——**存储坏了却显示"零错误"**。

**改动**：

1. **一张表**：新增 `CrawlerCore\Diagnostics\StorageFailureClassifier`，三档 —— `Transient`（I/O、超时、`DbException`）、`Deterministic`（权限、路径、磁盘满）、`Defect`（代码缺陷）。`StorageReadFailure.IsReadFailure` 与 `StorageFailurePolicy.IsRetryable` 都改为委托它；写侧对未知异常仍按可重投兜底，行为零变化。
2. **503 增 `retryable`**：正文从 9 键到 10 键；`RetryAfterSeconds` 改可空；`Retry-After` 头**只在可重试时**写。确定性故障不再承诺"5 秒后再来"。
3. **`/errors/statistics` 降级收准**：`catch (Exception)` → `catch (Exception ex) when (StorageReadFailure.IsReadFailure(ex))`，其余冒泡成 500；降级时复用 503 的同一个工厂，200 响应新增 `storageState`、`storageRetryAfterSeconds`。
4. **面板不显示假 0**：`ErrorStats` 页三个 `fetch` 各自判 `response.ok`，降级时数字区显示 `—` 并给出可区分的提示（可重试=橙+倒计时，不可重试=红+"请先处理存储本身"）；首页 `showStorageHint` 同步区分这两种情况。

**实测（目录 `icacls /deny <当前用户>:(OI)(CI)(RX)` 拒读，先启动再拒读）**：

| 请求 | 修前 `b108c22` | 修后 |
| --- | --- | --- |
| `/api/Monitor/errors/distribution` | `503` + `Retry-After: 5`，`retryAfterSeconds:5`，hint"过一会儿可能自己好" | `503` + **无 `Retry-After`**，`retryable:false`，`retryAfterSeconds:null`，"同一配置下重试不会恢复，需要人工处理" |
| `/api/Monitor/errors/statistics` | `200`，`historyAvailable:false`，"磁盘/权限类故障…" | `200`，`historyAvailable:false`，"需要人工处理后再试" + `storageState:"Unreadable"` + `storageRetryAfterSeconds:null` |
| `/statistics`、`/urls` | `200`（读内存索引，不碰磁盘） | `200` |

可写存储回归：四端点全 `200`，`storageState:null`、`storageRetryAfterSeconds:null`（新增键存在但为 null，不是缺键）。

**单测**：新增 `StorageFailureClassifierTests`（18 例），`StorageUnavailablePayloadTests` 5 → 9 例；全量 **921 → 943**，`已通过! - 失败: 0`。

**边界**：`Transient` 分支与"非 I/O 异常冒泡成 500"两条**没有真机样本**（文件存储对单文件读失败已容错，能抛到顶层的只有整目录不可访问 = 确定性故障；`DbException` 需真实数据库）。前端提示的真实渲染未在浏览器里点过，证据是 HTML 内逻辑串可检出 + 后端响应形态。

### 7.37 「读不到」与「没有」分开、读路径不再谎报空列表

**问题**：`FileSystemStorage.EnsureIndexAsync` 用 `Directory.Exists` 当守卫 —— 它对「目录不存在」和「目录存在但账户读不了」返回同一个 `false`。于是「读不到」被当成「真的没有数据」，空索引随后被 `Volatile.Write(ref this.indexReady, 1)` 标记成已构建。三层后果：

1. `/statistics` 报 `totalUrls: 0`。在这个系统里 `0` 的意思是「库里确实没有记录」，不是「我不知道」。
2. 权限修好后仍返回 `0`，**必须重启进程**才自愈（`indexReady` 已是 1，`EnsureIndexAsync` 直接返回）。
3. 同一份数据，`/status` 第 74 项已改成读不出来给 `totalProcessed: null`，`/statistics` 却给 `0` —— 一个诚实一个撒谎。

同样的错在单条读上也有一份：`ReadResultByUrlAsync` 用 `File.Exists` 预判 + `catch (Exception) return null`，把「索引比磁盘新、内容已清理」（正常）与「权限拒读」（故障）压成同一个 `null`。

**改动**：

1. **索引构建**：新增 `GetFilesOrEmpty` —— 只吞 `DirectoryNotFoundException` 返空数组，`UnauthorizedAccessException`/`IOException` 照实抛出。两处守卫改成先取文件列表再判断。关键：异常抛在 `Volatile.Write` **之前**，失败时 `indexReady` 不置位，下次请求会重试。
2. **单条读取**：拆出 `TryReadResultByUrlAsync`，直接 `File.ReadAllTextAsync`，只有 `FileNotFoundException`/`DirectoryNotFoundException` 算「孤儿索引」（返 `(null, null)`），其余失败返 `(null, ex)`。`ReadResultByUrlAsync` 保留为薄包装，不波及既有调用点。
3. **列表读取**：`GetRecentAsync`/`GetByDomainAsync` 收 `failures`；**一条都读不到就抛**（`ExceptionDispatchInfo.Capture(...).Throw()` 保留原始堆栈），部分失败返部分 + `LogWarning` 记「命中 N、实得 M、K 条读不动」。
4. **`/api-responses`** 补 503 分支（此前是 `catch (Exception)` → 500）。
5. **`/statistics` 分开给**：`totalUrls` 照实返回，`recentUrls` 单独降级为 `recentUrlsAvailable: false` —— 不再因为最近列表读不动而整体 503、把真实总数一起丢掉。
6. **`/status` 的 `storageState`** 读失败时报 `Unreadable`，与 503 响应体同一套取值（此前回 gate 阶段，出现过 `storageState:"Ready"` + `storageAvailable:false` 并列自相矛盾）。

**实测（本地假站真爬 1 条，索引 401 B + 内容 2815 B 都真实存在，`icacls /deny` 拒读 `content` 目录）**：

| 请求 | 修前 `17cb2f0` | 修后 |
| --- | --- | --- |
| `/urls` | `200` `{"total":1,"totalPages":1,"urls":[]}` | **`503`** `retryable:false` `storageState:"Unreadable"` |
| `/statistics` | `200` `{"totalUrls":1,"recentUrls":[]}` | `200` `{"totalUrls":1,"recentUrls":[],"recentUrlsAvailable":false}` |
| `/api-responses` | `200` `total:0` | `200` `total:0`（读接口索引，不碰 content） |
| `/errors/recent` | `200` `total:0` | `200` `total:0`（无失败记录时不进内容读取） |

修前 `/urls` 那一行是本批最硬的证据：**同一个响应里 `total:1` 而 `urls:[]`**，没有任何字段说明原因。

**索引目录拒读（A 项端到端）**：预置 `metadata\url_states\a.json`、启动前对该目录拒读（目录预先建好，`CreateDirectory` 对已存在目录不抛，进程能起）：

- `/statistics` → `503`（修前是 `200` + `totalUrls:0`）、`/urls` → `503`
- `/status` → `200` `totalProcessed:null` `storageState:"Unreadable"` `storageAvailable:false`（三处一致）
- 日志：`EnsureIndexAsync() in FileSystemStorage.cs:line 766` 抛原始异常

**自愈验证**：撤销拒读、**不重启进程** → `/status` 回 `totalProcessed:1` `state:"Ready"`，`/statistics` 回 `totalUrls:1` `recentUrlsAvailable:true`，`/urls` 回 `200`。

两种 `total:1 + urls:[]` 现在被区分开了：修前「内容读不到」也这么说（撒谎），修后只有「内容真的不存在」（孤儿索引）才这么说（诚实）。

**可写回归**：修后爬 2 条 → `totalUrls:2`、`urls` 返回 2 条、`content` 2 个文件，全 `200`。

**单测**：`FileSystemStorageTests` +4 例（索引目录不可读抛、索引目录缺失返 0、全部内容不可读抛、部分不可读返剩余）；全量 **943 → 947**，`已通过! - 失败: 0`。

**边界**：`/api-responses` 与 `/errors/recent` 的 503 分支**本次未端到端触发**（前者不读 content；后者无失败记录时不进内容读取循环；要触发需「有失败记录且其内容文件存在却读不动」，现实难自然出现），属防御性代码；前端提示的真实渲染未在浏览器点过；`Transient` 分支的 503（带 `Retry-After`）本批无真机样本，`UnauthorizedAccessException` 走 `Deterministic` 所以现场是 `retryable:false` 无头。**未改 `IStorageProvider` 接口**（加计数会波及 4 个存储实现）。

### 7.38 三条配置语义收口：0 不再下发、FinalUrl 落库、空白名单仍校验地址

**问题**（三条里只有一条是真取舍，另两条是实现与自己的注释／意图不符）：

1. **`PerDomainMaxConcurrency` 的 0**。实体默认 `int` = 0，注释说「小于等于 0 表示沿用 appsettings 现值」；但 `[FromBody]` 绑定下请求体不写就是 0、**不会从 appsettings 预填**，引擎侧又**无条件**下发，门控把 `<=0` 当 1。三处叠加的真机后果：**凡走 `control/start` 启动的爬虫，每域名并发都被压成 1**，`appsettings` 配的值被静默覆盖，日志里没有一个字。
2. **`DownloadResult.FinalUrl` 缺失**。下载器算出了最终地址，只写进 trace 属性；`DownloadResult` 上只有原始请求地址，解析层做相对链接补全时拿它当基准。结果：请求 `/a` 被 302 到 `/b/`，页面里的 `detail.html` 被补成 `/detail.html` 而不是 `/b/detail.html` —— 链接集合从根上就错了。
3. **`supplierAllowedHosts` 空白名单**。空白名单返回 `Any`，`SupplierAddressGuard.Check` 对 `Any` 直接放行、**连解析出的地址都不看**。所以「空」等于「全开」，本地假供应商和云元数据地址都能拉。

**改动**：

1. `CrawlerEngine.Lifecycle.cs`：`SetPerDomainConcurrency` 包进 `if (config.PerDomainMaxConcurrency > 0)`，实体不改可空类型。
2. `AdvancedCrawlConfiguration.cs`：注释改成与行为一致的说法（门控把 `<=0` 当 1，所以只有在 `>0` 时下发才有意义）。
3. `DownloadResult.cs`：新增 `FinalUrl`，空的语义是「本步无响应或无重定向」，消费方按 `string.IsNullOrEmpty(FinalUrl) ? Url : FinalUrl` 取基准。
4. `AdvancedDownloader.cs`：`BuildDownloadResultAsync` 加 `finalUrl` 参数，5 处分支（3xx 未跟随、304、二进制、文本、成功）全部填充。
5. `SupplierAddressGuard.cs`：`Exact` 仍直接放行（点名即授权，含内网），`Any` 落到通用地址校验；拒绝文案按匹配类型分岔，指明该改哪儿。
6. `FileSystemStorage.cs`：文件存储是精简 DTO，不显式映射就落盘即丢 —— `ContentMetadata` 加 `FinalUrl`，写侧 `SaveContentAsync`、读侧 `TryReadResultByUrlAsync` 三处一起改（首次 E2E 就是靠「键存在但值为空」发现的）。

**实测（三条都是修前／修后真跑，修前二进制取自第 79 项交付点 `6638159` 的独立工作树）**：

| 场景 | 修前 | 修后 |
| --- | --- | --- |
| 302 到 `/b/` 后取 `downloadResult` | **无 `finalUrl` 键**；`links` = `http://127.0.0.1:8721/detail.html` | `finalUrl` = `http://127.0.0.1:8721/b/`；`links` 同修前（本批不动解析基准） |
| 空白名单拉 `127.0.0.1` 供应商 | `/list` 请求 **1 次**，池子 `count=2` | `/list` 请求 **0 次**，日志「解析到非公网地址…需要访问内网请精确写进 `supplierAllowedHosts`」，池子 `count=0` |
| 空白名单 + 精确点名 `127.0.0.1` | — | `/list` 请求 1 次，池子 `count=2`（证明是「必须点名」不是「禁内网」） |
| 6 条 3 秒慢请求，`appsettings` 并发=4、请求体不传 | **`peak=1`**（6 条全串行） | **`peak=4`** |

并发那条返工了两次才量准，过程留在评估文档里，结论就一句：**`requestDelay` 传 `00:00:00` 关不掉限速**（`SetDefaultRequestDelay` 对 `TimeSpan.Zero` 直接返回当前值），所以 500 ms 间隔会把 0.7 s 响应的重叠数稀释到 2，看着像「配置没生效」。把响应拉到 3 s 才量到真上限。

**单测**：947 → **951**（`CrawlerEngineRunScopeTests` +1、`AdvancedDownloaderRedirectTests` +1、`FileSystemStorageTests` +2；另改写 2 个被推翻的旧断言 —— 旧用例断言「空白名单不查地址、`127.0.0.1` 放行」，那正是本批要推翻的行为）。全量 `已通过! - 失败: 0`，构建 0 警告 0 错误。

**边界**：**SQLite / MySQL 未加 `FinalUrl` 列**（列级映射要改表结构 + DDL 迁移 + 真库验证，本批不碰 schema），读回为空、消费方走 `?? Url` 兜底退化为修前；**解析层未改用 `FinalUrl` 作基准**（会改变抓取链接集合，单独一批验收）；`Exact` 分支仍不校验地址（点名即授权的刻意语义）；三条 E2E 全部是本地假站，未对真实公网站点验证。

### 7.39 解析基准切到最终落地地址：`EffectiveUrl`

**问题**：7.38 把 `FinalUrl` 存下来了，但解析层仍拿原始请求地址当基准。请求 `/a` 被 302 到 `/b/`，页面里的 `detail.html` 还是拼成 `/detail.html` —— 字段有了、能力没用上，链接集合从根上就错。

**改动**：

1. `DownloadResult.cs`：新增计算属性 `EffectiveUrl`（`string.IsNullOrEmpty(FinalUrl) ? Url : FinalUrl`），加 `[JsonIgnore]` 保 `/statistics` 的 `downloadResult` 键序不变。
2. 全仓基准使用点共 4 处，统一改走它：
   - `BaseExtractors.cs` 的 href 补全与 img src 补全；
   - `SelectorExtractor.cs` 的指纹 host 归属与 `LastUrl`；
   - `AIAssistedExtractor.cs` 的页面上下文标识（2 处）。
3. 指纹归属改按**最终**地址的主机：跨主机 302 之后页面属于目标主机，记在原始主机下会让自愈规则学到别人的结构。

**实测**（本地假站 `/a` → 302 → `/b/`，`/b/` 正文含 `detail.html` 与 `img/pic.png`）：

| 指标 | 修前 | 修后 |
| --- | --- | --- |
| `links[0]` | `http://127.0.0.1:8721/detail.html`（`/b/` 丢了） | `http://127.0.0.1:8721/b/detail.html` |
| `downloadResult` 里的 `effectiveUrl` 键 | 不存在 | 不存在（`[JsonIgnore]`，形状未变） |

**单测**：951 → **959**（`EffectiveUrlTests` +8：基准取值 3、链接与图片按最终地址拼 3、序列化形状 1、指纹归属 1）。

### 7.40 FinalUrl 落进 SQLite / MySQL，并修掉两个挡住了验收的既有缺陷

**改动**：

1. **SQLite**：建表 DDL 末尾加 `FinalUrl TEXT`；`EnsureCrawlResultColumnsAsync` 的 `additions` 加一条 `ALTER TABLE`（靠 `PRAGMA table_info` 判存在，幂等，老库自动补列）；`INSERT OR REPLACE` 的列与值、参数绑定、赋值、读回全部补上。补列前写入的历史行该列为 NULL，读回按空串处理，消费方走 `EffectiveUrl` 退回 `Url`。
2. **MySQL**：DDL 加 `FinalUrl VARCHAR(2048) NULL`，`ON DUPLICATE KEY UPDATE` 三处（列/值/UPDATE 子句）补齐，写入按 2048 截断（超长落 NULL 而不是抛），读回补上 `FinalUrl`；同时修掉读侧**原本漏填的 `DownloadResult.Url`** —— 它恒为空串，而它正是 `EffectiveUrl` 的兜底来源。
3. **MongoDB**：整对象存储会把只读计算属性也映射进文档。在 `RegisterClassMaps` 里为 `DownloadResult` 注册 class map 并 `UnmapMember(d => d.EffectiveUrl)`，避免让实体项目反过来依赖 `MongoDB.Bson`。

**两个既有缺陷（E2E 过程中撞出来，都是本批修）**：

- **headless 兜底丢最终地址**。页面被判「需要 JS 渲染」时改走浏览器，返回的是浏览器那份结果，`FinalUrl` 没人填 → 凡走兜底的页该字段恒空，解析层退回原始地址。修法：渲染成功时继承直连那一轮解析出的落地地址（`HeadlessRenderPolicy.ResolveFinalUrl`，直连无结果则退回请求地址）。
- **SQLite 停一轮就再也读不到历史**。`SQLiteStorage.ShutdownAsync` 会 `Dispose` 连接，而引擎每停一轮爬取都调它；监控端 `/health`、`/status`、历史查询、后台维护任务用的是同一个实例 —— 于是 `/statistics` 报 `Cannot access a disposed object. Object name: 'SQLiteConnection'`，`/status` 长期停在 `storageState:"Unreadable"`，只能重启进程。修法：`ShutdownAsync` 不再释放连接（保留给在跑着的读方），连接随实例走、由容器在进程退出时 `Dispose`。

**实测**（本地假站 `/a` → 302 → `/b/`，SQLite 后端，单条种子 `maxDepth=0`）：

| 指标 | 修前 | 修后 |
| --- | --- | --- |
| 库里 `FinalUrl` 列 | 表结构 18 列，**无该列** | 有该列，值 `http://127.0.0.1:8721/b/` |
| 库里该行内容 | `status=200`、158 字节（内容确实来自 `/b/`） | 同 |
| `/statistics` | 修前实例 `400` + `Cannot access a disposed object` | `200`、`totalUrls=1`、`recentUrls[0].downloadResult.finalUrl` = `http://127.0.0.1:8721/b/` |
| `/status` | `storageAvailable:false`、`storageState:"Unreadable"` | `storageAvailable:true`、`storageState:"Ready"`、`totalProcessed:1` |
| 连读两次 | 第二次必失败 | 两次都 `200` |

定位过程值得记一笔：修前实例「API 读不到、python 直读却有 1 行」，方向一度指向「写入没落库」。打一行临时日志才看清是**引擎手里 `FinalUrl` 就是空**（`final=[]`、`effective` 退回 `/a`），再顺着日志找到 `Content looks JS-rendered ... falling back to headless` —— 是兜底路径把地址丢了，跟存储无关。

**单测**：959 → **967**（`SQLiteFinalUrlTests` +4：新库往返保留、无重定向空串、旧库补列后历史行读空、补列后新行仍保留；`HeadlessRenderPolicyTests` +3：继承直连落地地址、无跳转不变、主下载无结果退回请求地址）。全量 `已通过! - 失败: 0`，构建 0 错误。

**边界**：**MySQL 与 MongoDB 只做了代码改动 + 编译通过，没有真库验证**（本机无 MySQL/Mongo 实例），两条路径的读写行为未经实测；SQLite 的 E2E 全部是本地假站 + `127.0.0.1`，未对真实公网站点验证；`headless` 回填只在「渲染成功」分支生效，「渲染失败但保留直连结果」分支照旧不回填（失败态没有最终页面，空值语义正确）；`ShutdownAsync` 不再释放连接后，SQLite 文件句柄持有到进程退出（单例连接的常规做法，未做「无引用自动关」）。

### 7.41 壳页判定阈值支持按站点覆盖

**问题**：判「这页要不要起浏览器」只有一个全局 `minVisibleTextLength`（默认 60）。两类站被同一个数同时误伤：

- 正文靠接口的 SPA：可见文字很少但内容完整，阈值偏小 → 判成壳页、白起浏览器，单页 20~30 秒；
- 静态小页（栏目页、分页列表）：正文本来就短，阈值偏大 → 每抓一次起一次浏览器。

`ShellPageDiagnostics` 早就在记「哪个站出了壳页、可见文字多少」，监控页文案也写着「按站点上调阈值」，但**没有那个「按站点」的入口** —— 只能改全局值，一改就波及全部站点。

**改动**：

1. `HeadlessRenderPolicy.ResolveMinVisibleTextLength(url, fallback, byDomain)`：按请求主机解析阈值。
   - 精确主机优先（写了 `www.example.com` 就用它）；
   - 其次按**标签边界**的父域后缀匹配（`www.example.com` 命中 `example.com`）；
   - 多个命中取最长（最具体）；
   - `notexample.com` **不会**命中 `example.com`（后缀必须带 `.` 边界，否则相邻域名互相串）；
   - 键允许带前导点、大小写混写；`0` 是合法值（该站任何可见文字都不算壳页，等于关掉它的兜底）。
2. `HeadlessFallbackDownloader` 判定前按 `request.Url` 解析实际阈值，全局值兜底。
3. `HeadlessOptions`、`AddHeadlessFallback`、Monitor 配置绑定三层接线。某条配置写错（非整数、负数）**只跳过那一条**，不连带废掉整表和全局值。

**配置写法**：

```jsonc
"crawlerConfig": {
  "Headless": {
    "minVisibleTextLength": 60,                    // 全局兜底
    "minVisibleTextLengthByDomain": {
      "spa.example.com": 300,                      // 这个站正文靠接口，调大
      "static.example.com": 10                     // 这个站本来就短，调小
    }
  }
}
```

环境变量形式：`crawlerConfig__Headless__minVisibleTextLengthByDomain__spa.example.com=300`。

**实测**（本地假站，页面可见文字 23 字符，判据是日志里有没有 `falling back to headless`）：

| 场景 | 全局阈值 | 按站点配置 | 进入兜底 |
| --- | --- | --- | --- |
| A | 10 | `127.0.0.1: 200` | **是**（按站点顶掉全局） |
| B | 200 | `127.0.0.1: 10` | **否**（按站点顶掉全局） |
| C | 10 | 无 | 否（全局生效） |
| D | 200 | 无 | 是（全局生效，日志 `visible text 23 chars`） |

A 对 C、B 对 D，两个方向都成立：决定性因素是**按站点那条配置**，不是全局值。

**单测**：967 → **975**（按域解析 8 例：精确优先 / 父域命中子域 / 标签边界不误伤 / 最长父域优先 / 前导点与大小写 / `0` 值 / 未命中兜底 / 空表与坏 URL 兜底）。全量 `已通过! - 失败: 0`。

**边界**：只按**主机名**匹配，不看端口与路径（`127.0.0.1:8721` 与 `127.0.0.1:9000` 共用一条配置）；IP 字面量同样按字符串匹配，`127.0.0.1` 不会命中 `127.0.0.2`；`ShouldRender` 之外没有第二处判阈值（判完之后的隔离、超时逻辑不变）；E2E 用 `enableJavascript=false` 只看「是否进入兜底」这个决策点，**没有验证真浏览器渲染后的产出质量**。

### 7.42 Crawl-delay 改按「实际发出」计时，该域并发收到 1

**问题**：限速记的是「出队放行」时刻。放行到真正发出之间还隔着 robots 检查（首次会实打实再下载一次 `/robots.txt`）、反爬检查、供应商地址校验。站点看到的是两次请求**到达**的间隔，按放行计时就比声明的 `Crawl-delay` 短。另一层：`Crawl-delay` 的语义是「两次请求最小间隔」，并发跑必然违反 —— 多个请求同时放行、几乎同时发出。

**改动**：

1. `SimpleDomainDelayManager` 双时间戳：`lastAccessTimes` 记**放行**（保留占位语义，一个间隔内只放行一个，防并发重复放行），`lastDispatchTimes` 记**发出**。`TryReserveSlot`、`CanProcessAsync`、`GetRemainingDelay` 三处判定统一取两者中**更晚**的锚点。
2. 引擎在三处调用下载器前紧邻 `await scheduler.RecordDomainDispatch(domain)`，把「发出」落到真实时刻。
3. robots 声明 `Crawl-delay` 时 `SetDomainMaxConcurrency(domain, 1)`，日志随之写明「并发收到 1」。
4. 新接口：`IDomainDelayManager.RecordDispatchAsync`、`IScheduler.RecordDomainDispatch` / `SetDomainMaxConcurrency`。自定义延迟管理器没实现 `RecordDispatchAsync` 时退回旧行为（只按放行计时），不会编译不过。

**实测**（本地假站 `/robots.txt` 声明 `Crawl-delay: 2`；4 个种子页、`maxDepth=0`、`maxConcurrentTasks=4`、`perDomainMaxConcurrency=4`、`respectCrawlDelay=true`；假站把每次请求的到达时刻写盘，取相邻**页面**请求间隔）：

到达时刻（相对 `/robots.txt`）：

| | robots | 第 1 页 | 第 2 页 | 第 3 页 | 第 4 页 |
| --- | --- | --- | --- | --- | --- |
| 修前 | +0ms | +531ms | +1724ms | +3807ms | +5829ms |
| 修后 | +0ms | +75ms | +2088ms | +4090ms | +6124ms |

相邻页面请求间隔：

| | 间隔 1 | 间隔 2 | 间隔 3 | 最小 | 判定（声明 2000ms） |
| --- | --- | --- | --- | --- | --- |
| 修前 | 1193ms | 2082ms | 2022ms | **1193ms** | 违反 |
| 修后 | 2014ms | 2002ms | 2034ms | **2002ms** | 满足 |

修前那个 1193ms 就落在第 1 页与第 2 页之间：`/p1` 放行时 robots 刚读完、2 秒间隔刚设上，而放行到发出之间还夹着反爬与地址校验，实际发出晚于放行 —— 站点侧看到的间隔被压短，正是「按放行计时」的漏洞。修后同一位置变成 2002ms，且三个间隔都在 2 秒线上，说明节奏已从「出队受控」变成「发出受控」。

**单测**：975 → **979**（按发出计时而非放行 / 无发出记录时行为不变 / 剩余冷却取更晚锚点 / 按域收并发）。全量 `已通过! - 失败: 0`。

**边界**：

- `RecordDomainDispatch` 只挂在引擎这三处 `DownloadAsync` 之前，将来新增下载入口要同步补，否则那条路径仍按放行计时。
- `SetDomainMaxConcurrency(domain, 1)` 只在 robots 声明 `Crawl-delay` 时生效，不改用户配的 `perDomainMaxConcurrency`；且每域只写一次（`crawlDelayApplied`），robots 缓存过期重取后若站方撤了 Crawl-delay，并发仍是 1，直到重启进程。
- `/robots.txt` 自身的请求不计入限速（每域一次，且是「先读规则再守规则」的前置），所以修后第 1 页距 robots 只有 75ms。
- 「并发收到 1」由日志与单测确认，**没有单独构造「站点侧同时收到两个请求」的用例**；本次 E2E 观察到的串行化，主因是 2 秒间隔门控。


### 7.43 retryableStatusCodes 接上白名单语义，并修掉 4xx 被重试两次的既有缺陷

**问题**：配置里的 `retryPolicy.retryableStatusCodes`（初值 `["5xx","429","408"]`）从未被使用，实际生效的是内置**黑名单** `[400,404,405,410,413,422]`。两套判据方向相反，403、451 上结论冲突（白名单下不重试、黑名单下重试）。

**取舍**：直接接上并把默认值留着，会让升级后 401/403/451 静默从「重试」变「不重试」。所以改成「没表态就沿用黑名单、显式写了才按白名单」：

1. `RetryableStatusCodes` 默认值改为空数组。已确认所有 `appsettings*.json` 都没写过这个键，不改变现有部署行为。
2. `HttpStatusPolicy.IsRetryable(int statusCode, IReadOnlyList<string>? codes)`：空/null → 旧黑名单；状态码 `<= 0`（DNS 失败/连接被拒/超时，没到 HTTP 层）→ 恒可重试；整表全坏值 → 退回黑名单；有有效项未命中 → 不重试。
3. 新增 `HttpStatusPolicy.IsRetryableItem`，只认两种写法：三位具体码（`403`）与「一位数字 + 两个 x」（`5xx`，段号限 1~5）。范围写法 `500-599` 不支持，判为坏值跳过。
4. 三段回落：请求体 → DI 配置 → 黑名单。`RunRetryOptions` 加第三参数 `RetryableStatusCodes`（默认 null，不覆盖当前值）；引擎侧另存一份副本，避免「下载器按白名单不重试、引擎按黑名单又投回队列」。
5. `RunConfigAudit.PartiallyApplied` 移除该项，`Note` 改为 retryPolicy 五个字段都认请求体。

**顺带修的既有缺陷**：4xx 在 `DownloadInternalAsync` 里是**抛 `DownloadException`** 出来的，走 catch 块，并没经过「返回 `IsSuccess=false`」那条分支里的 `IsPermanentFailure` 判定 —— 于是 404 一路进重试策略，被打两次（日志 `attempt 2 after 4500ms`、`attempt 3 after 6750ms`）。现在在 `shouldRetry` 之前加一道：若是带 `StatusCode` 的 `DownloadException` 且当前策略判定不可重试，记指标、打 warning（`skip in-downloader retries`）、直接返回失败结果。429/416/413 在前面的专门分支处理，不受影响。

**实测**（假站三路径固定返回 403/404/500，每次请求追加 hits 记录；`maxDepth=0`、`maxConcurrentTasks=1`、`respectCrawlDelay=false`、`retryPolicy.maxRetries=1`）：

| 场景 | 修前 | 修后 |
| --- | --- | --- |
| `/p404` 默认策略 | **2 次** | **1 次** |
| `/p403` 默认策略 | 4 次 | 3 次 |
| `/p403` + 白名单 `["5xx"]` | 修前无此概念 | **1 次** |

`/p403` 那一行修前修后都 >1，方向一致；具体次数差异来自时间窗截断，不作判据。

**单测**：979 → **1007**。新增 `HttpStatusPolicyRetryableTests`（21 例）、`NonRetryableStatusTests`（5 例，用 TcpListener 假站按**服务端实际被打次数**判定）；`RetryPolicyWiringTests` +2（三态覆盖语义、`HeadlessFallbackDownloader` 转发）。修前红/修后绿：把测试文件复制到改动前工作树，`失败: 2，通过: 3`。

**边界**：范围写法不支持；状态码 `<= 0` 恒可重试这条压过白名单，目前没有关掉它的开关；白名单只影响「是否重试」，不影响「是否算失败」。

### 7.44 Retry-After 三处并表；存储建不出目录时进程不再退出

**问题一**：`Retry-After` 有三个来源（初始化中、初始化失败、运行期瞬时读失败），各写各的数字。**不该并成一个数** —— 初始化中会自己好（5 秒）、初始化失败是终态（60 秒，重启前重试无意义），硬并会误导客户端。该并的是**定义点**。

**改动**：新增 `CrawlerCore\Diagnostics\StorageRetryAfter.cs` 收口四档：`InitializingSeconds = 5`、`InitializationFailedSeconds = 60`、`ReadTransientSeconds = 5`、`ReadDeterministicSeconds = null`。确定性故障用 `null` 而非 `0`（有的客户端把 `Retry-After: 0` 理解成「立刻重试」）。`StorageReadinessGate`、`StorageReadFailure` 改为引用这张表。

**问题二（本次 E2E 撞出的既有严重缺陷）**：一个建不出来的存储目录能让**整个进程直接退出**。用「已存在的文件路径当存储目录」实测，进程抛 `Unhandled exception. System.IO.IOException: Cannot create ...` 并退出 —— 根因是 `FileSystemStorage` 构造函数里做 IO 且会抛，而宿主启动时同步解析 `IStorageProvider`（`BlobGarbageCollector` 单例工厂 + 三个后台清理服务构造函数都注入它），异常冒到 `Main`。讽刺的是启动自检其实捕获了这个异常、`Failed` 档与 `Retry-After: 60` 也都写好了，但进程在能回答任何请求之前就死了。

**修法**（不动 DI 注册）：构造函数把 `EnsureDirectories()` 包 `try/catch`，只捕 `IOException`/`UnauthorizedAccessException`/`ArgumentException`/`NotSupportedException` 这类环境问题，异常存进 `directoryError` 字段并记 error 日志，**不抛**；`InitializeAsync()` 开头若 `directoryError` 非 null 则重新建目录并**抛出**，由 `StorageStartupBootstrap` 的 `catch → MarkFailed` 接住。这段必须放在 `CleanupStaleTempFiles()` 之前（目录不存在时清理遍历会先失败）。

**实测**（同一个「以文件占住目录」的场景）：

| | 修前 | 修后 |
| --- | --- | --- |
| 进程存活 | 否（`Unhandled exception`，连接被拒） | **是** |
| `GET /api/Monitor/statistics` | 无响应 | **503** + `Retry-After: 60`，`storageState: "Failed"`、`retryable: true` |
| `GET /health` | 无响应 | 503 |
| `GET /ready` | 无响应 | 503（`state: "Failed"` + 具体错误文本） |

**单测**：1007 → **1015**。新增 `StorageRetryAfterTests`（5 例，用相对关系断言，调参不误报）、`FileSystemStorageDeferredInitTests`（3 例：构造不抛 / 初始化仍抛 `IOException` / 构造后被腾出来则初始化成功）。修前红/修后绿：同一 filter 在改动前工作树 `失败: 3，通过: 0`，修后 `通过: 3`。

**边界**：`/ready` 的 503 不带 `Retry-After`（探活本就按固定间隔轮询）；构造期只捕环境类异常，别的类型仍会冒到宿主（有意）；进 `Failed` 后不周期重试，目录恢复仍需重启进程。



### 7.45 blobs 目录跟随数据目录；includeRawData 的落盘分支真跑验证

**先验证**：`includeRawData=true` 时，超过 `maxInlineBytes`（默认 1 MB）的文本页把原始字节写进 blobs、记录只留相对路径；不超过的内联成 base64。假站两页实测：

| 页面 | 原始字节 | `ContentFile` | `RawData` | blobs 文件 |
| --- | --- | --- | --- | --- |
| 大页 | 1,983,871 | `44/4445e1eb….html` | 空 | 1,983,871 B，路径对得上 |
| 小页 | 22,961 | 空 | base64 解码 22,961 B | 无 |

**撞出的缺陷**：`content/` 在 `fileSystemPath` 下，`blobs/` 却在用户本地应用数据目录 —— 两者是两条互不相干的配置。只配 `fileSystemPath`（把数据放数据盘，最常见的意图）就会出现「记录在 D 盘、原始字节在 C 盘」：备份漏掉全部原始字节，记录的 `ContentFile` 在还原后变成悬空引用。

第二层根因：下载器工厂从未把容器里的 `ContentBlobStore` 传给 `AdvancedDownloader`，下载器一直自己 `new` 一个默认根实例。原来「写与扫同目录」只是因为两边都取默认根 —— 巧合同路。一旦有人指定 blobs 目录，写在一处、GC 扫另一处，而 GC 扫到空集的结论是「所有块都是孤儿」。

**修法**：

1. 新增 `BlobDirectoryResolver`：显式 `blobDirectory` 优先；没配则跟随**显式配置的** `fileSystemPath`（拼 `blobs` 子目录）；两者都没表态才回默认根。限定「显式」是因为没配 `fileSystemPath` 的部署用相对目录，无条件跟随会让历史块升级后集体失联。
2. 下载器工厂从容器取 `ContentBlobStore` 再传入，写与扫从此是同一实例。
3. `BlobGcHostedService` 启动时检测分居：当前根与旧默认根不同、且旧根里确有块时打 warning，写明影响与两种做法（迁移文件 / 配 `blobDirectory` 指回旧目录）。**不自动搬** —— 块可能几十 GB，搬一半比不动更糟。

**实测**（只设 `Storage:fileSystemPath`）：修后 blobs 落在 `<数据目录>\blobs\44\4445e1eb….html`（1,983,871 B），`ContentFile` 在数据目录内可解析；旧根有 3 个历史块时 warning 如期出现。

**单测**：`BlobDirectoryResolverTests` 12 例。全量 1015 → 1032。

**边界**：旧块不自动迁移，只提示；分居检测只在启动时做一次；sqlite/mysql/mongo + 自定义 blobs 根的组合未真跑。

### 7.46 代理巡检周期改完不必等满旧周期

**问题**：`ProxyHealthHostedService` 每轮都重读 `crawlerConfig:Proxy`，配置热重载也一直开着 —— 缺的不是「能不能改」，是「改完多久生效」。一轮结束前 `Task.Delay(interval)` 一觉睡到底，把 30 分钟改成 1 分钟仍要等满 30 分钟，用户看到的是「改了没用」，然后去重启进程，热重载的意义被抵消。

**修法**：新增 `CrawlerCore/Services/ConfigWatchDelay.WaitAsync`，按 30 秒切片等待，每片后重读 `(Enabled, TestIntervalMinutes)`，一变就提前结束等待并打日志。开关与周期任一变化都重新排程 —— 「刚被打开」和「周期被缩短」是同一类意图。

顺带把两处文案改准：`CrawlerEngine.Lifecycle` 与 `RunConfigAudit.Note` 都注明「改 appsettings 可热生效，最迟 30 秒后按新周期排程」。

**实测**：首轮巡检进入 30 分钟等待后改 `testIntervalMinutes` 30→1，30 秒内出现 `代理巡检计划已变更（enabled True→True，间隔 30→1 分钟），不等满旧周期，立即重新排程`。

**单测**：`ConfigWatchDelayTests` 5 例（不变则等满 / 变了提前返回 / 回调收到新旧值 / 取消返回 false / slice=0 不忙等）。

**边界**：提前结束等待不等于立即执行，新一轮仍在切片边界上开始；切片是常量不做配置；只覆盖代理巡检，API 索引保留 / RawData 清理 / blob GC 仍是「睡满一轮」。

### 7.47 仓库公开后的卫生体检

仓库公开（匿名可查 `visibility=public`、231 个提交、约 6 MB），把「文档能不能写真实路径」从风格问题变成发布问题。

**体检结论**：

| 维度 | 结论 |
| --- | --- |
| 凭据 | 历史扫 `password=` / `api_key` / `sk-` / 连接串 零命中；三份 `appsettings` 的 `apiKey`/`ApiToken` 皆空，供应商 key 走环境变量 |
| 本机用户名 | **命中**：README 与思维导图各一处（写实测命令时带上账户名），已替换为 `<当前用户>` |
| 绝对路径 | 文档为省略形式；测试里的路径字面量是「要脱敏的输入样本」，属正当用途 |
| `mongodb://` / `Bearer` | 全为无密码 localhost 与代码说明 |

**`.gitignore` 补强**：`appsettings.local.json`、`appsettings.*.local.json`、`*.local.json`、`.env`、`.env.*`、`*.db(-shm/-wal)`、`*.sqlite`、`*.sqlite3`、`crawler.db`、`logs/`、`*.log`、`TestResults/`、`data/`。用 `git ls-files -ci --exclude-standard` 确认不误伤任何已跟踪文件。

**未做**：历史提交里那两处账户名仍在，清掉需重写历史 + 强推，会改变 231 个提交的哈希。泄漏内容是账户名而非凭据，风险中低，交给单独决策。

### 7.48 四个后台任务改配置 30 秒内重新排程；blobs 目录只告警不迁移

7.46 只修了代理巡检。这一节把同一修法铺到全部四个后台任务，并纠正上批的一条错建议。

**热生效覆盖范围**：

| 任务 | 监视的值 | 配置位置 |
| --- | --- | --- |
| API 索引保留 | `Enabled` / `IntervalHours` | `crawlerConfig:ApiIndex` 的保留策略段 |
| 历史 RawData 清理 | `Enabled` / `IntervalHours` | `crawlerConfig` 的清理段 |
| blob GC | `Enabled` / `IntervalHours` | 同上 |
| 代理供应商刷新 | `supplierUrl` 非空且 `supplierRefreshMinutes > 0` | `crawlerConfig:Proxy` |

四个服务都改为按 30 秒切片等待，`ReadSchedule()` 每片重读一次自己的值，任一变化立即结束等待、按新周期重新排程。日志形如：

```
内容块回收排程已变更（enabled True→True，间隔 24→2 小时），不等满旧周期，立即重新排程
```

**一条建议被推翻**：上一批说「把 blobs 目录的分居检测周期化」。实际上 `ContentBlobStore` 的根目录在启动时构造后不可变，运行期改 `blobDirectory` 既不改写入位置也不改 GC 扫描范围 —— 周期化复检只会每次得出同一个结论。改成运行期漂移告警（6 小时节流）：

```
运行期改动的 blobs 目录不会生效：配置现在是 <新目录>，进程仍在用启动时解析出的 <旧目录>…
```

**边界**：只有 blob GC 做了真机热生效验证，另三个是同构接线；只改 `blobDirectory` 不改间隔时，告警要等下一个轮次边界；目录变更一律需要重启才生效。

### 7.49 Windows 安装包：装在哪、怎么改端口、怎么卸

**产物**：`CrawlerFramework-<版本>-win-x64.exe`（自包含单文件，目标机**不需要预装 .NET**）+ `SHA256SUMS.txt`，发布在 GitHub Releases。

**安装位置**：`%LOCALAPPDATA%\Programs\CrawlerFramework`，**用户级安装、不需要管理员权限**。这不是省事，是必要：默认数据目录是程序目录下的相对 `crawler_data`，装进 `Program Files` 后普通用户没有写权限，第一次抓取就会失败。

**装完直接可用**：启动后监听 `http://127.0.0.1:5180`（只有本机可访问）。生产配置（端口 + 文件日志）随包安装，不需要手工建。

**改端口**：编辑安装目录下的 `appsettings.Production.json`：

```json
{
  "Kestrel": { "Endpoints": { "Http": { "Url": "http://127.0.0.1:5180" } } }
}
```

**开鉴权**：同一文件里配置 `crawlerConfig:Monitor` 段的 token（见 9.2）。不加鉴权时该端口只对本机开放。

**渲染功能需要浏览器**：安装包只带 Playwright 的 node driver、不带 Chromium（否则包体积翻三倍）。要开无头渲染，在安装目录执行：

```
.\.playwright\node\win32_x64\node.exe .\.playwright\package\cli.js install chromium
```

**卸载**：设置 → 应用 → CrawlerFramework，或安装目录的 `unins000.exe`。图形卸载时会单独询问**是否删除抓取数据**，默认「否」——抓来的数据不会被默默清掉，也不会被默默留下。

**静默卸载不弹框**：`unins000.exe /VERYSILENT /SUPPRESSMSGBOXES` 默认**保留**数据，不询问。要连数据一起删，加 `/DELETEAPPDATA`：

```powershell
& "$env:LOCALAPPDATA\Programs\CrawlerFramework\unins000.exe" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /DELETEAPPDATA
```

原因值得记一笔：`/SUPPRESSMSGBOXES` 只管安装器自己的标准对话框，管不到 `[Code]` 里手写的 `MsgBox`。曾经那个询问框在静默卸载时照样弹出，没人点就一直挂着，整个卸载永远不结束 —— CI 的冒烟测试就是这么连续四次失败的。

**未签名**：首次运行 SmartScreen 会提示「未知发布者」。`安装前必读.txt` 里写了处理办法，以及用 `Get-FileHash` 核对 `SHA256SUMS.txt` 的命令。

**已知限制**：安装界面是英文（官方中文语言包在所有镜像上都取不到）；升级覆盖安装与 `AppId` 变更的关系写在 `deploy/installer/crawlerframework.iss` 注释里，改 `AppId` 会让旧的卸载项残留。

### 7.50 提交前扫本机标识

仓库是公开的，所以「文档里贴实测证据」需要一条机检兜底。`Tools/scan-local-identifiers.ps1` 只扫 `git ls-files` 已跟踪的文本文件，命中就以退出码 1 结束；它已在 `.github/workflows/dotnet.yml` 里成为 Build 之前的固定一步。

本地提交前跑（带上账户名，多一条字面量规则）：

```powershell
pwsh -File Tools/scan-local-identifiers.ps1 -UserNames $env:USERNAME
```

只跑 CI 那套通用规则：

```powershell
pwsh -File Tools/scan-local-identifiers.ps1
```

7 条规则：`win-user-path`（`C:\Users\<非占位>`）、`posix-home`（`/home/<非占位>`，大小写敏感以免误伤 `/Home/ErrorStats` 这类路由）、`secret-assign`（键名像凭据且右值是被引号包住的字面量）、`api-key-literal`（`sk-` + 20 位）、`bearer-literal`、`mongodb-cred`、`private-key`。

**误报怎么办**：写进 `Tools/local-identifier-allowlist.txt`，一行一条 `<路径 glob>|<规则名或 *>|<说明>`，例如：

```
CrawlerMonitor/wwwroot/lib/**|secret-assign|bootstrap 里的数据属性常量（vendored，非凭据）
```

**别把它当成万能**：它只覆盖「已跟踪的文本文件」+「7 类形状」。二进制、未跟踪文件、以及「路径正确但信息敏感」这类判断都在它能力之外。它的定位是兜底，不是审计。

### 7.51 发布前冒烟：装 → 启 → 健康检查 → 卸

`Tools/smoke-test-installer.ps1` 把「安装包能不能用」变成一次可执行的检查，而不是发布清单上的一句「请手动装一下」。

```powershell
# 完整链路：静默安装到临时目录 → 启动 → 等 /health 200 → 停 → 静默卸载 → 断言主程序消失
pwsh -File Tools/smoke-test-installer.ps1 -InstallerPath .\deploy\installer\output\CrawlerFramework-1.0.0-win-x64.exe

# 只验启动这一段（本机没有 Inno、或不想下整包时用）
pwsh -File Tools/smoke-test-installer.ps1 -AppDir .\deploy\installer\publish

# 跑完保留安装，供人工看
pwsh -File Tools/smoke-test-installer.ps1 -InstallerPath <setup.exe> -KeepInstalled
```

它会顺带断言**安装目录里没有 `crawler_data`** —— 有就说明打包把开发机的抓取数据带进去了。端口被占用时直接以退出码 2 失败，不会把别人的进程当成本次成果。

卸载这一步带 `/DELETEAPPDATA`，所以还会断言**卸载后 `crawler_data` 里 0 个文件**（只留一个空壳目录也算没删干净）。

`release.yml` 在生成校验和之后、上传与发布之前跑这一步：**冒烟不通过就不发布**。

脚本默认启动的是桌面壳（见 7.52），并多断言一条「壳退出后后端必须已经退出」；只验浏览器模式加 `-BrowserMode`。

### 7.52 桌面窗口：双击就用的图形入口

以前打开监控页要三步：双击程序、等控制台打印监听地址、自己开浏览器粘上去。三步错一步，用户看到的就是「点了没反应」。
`CrawlerDesktop` 把这三步收成一步：WinForms + WebView2 的壳，双击出窗口，监控页直接嵌在里面。

对既有后端零侵入 —— 后端还是原来那个 `CrawlerMonitor.exe`，壳只负责拉起它、等 `/health` 200、把 WebView2 导航到 `http://127.0.0.1:5180`。
端口上已经有健康后端时不重复拉起（那是用户自己开的浏览器模式，壳退出也不动它）。

四个必须做对的细节：

| 细节 | 不做的后果 | 做法 |
| --- | --- | --- |
| 后端跟着壳一起死 | 强杀壳后剩一个没界面的进程占着 5180，下次双击报「address already in use」 | Win32 Job Object + `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`，壳进程消失时后端被内核连带杀掉 |
| 单实例 | 反复双击开出一堆窗口，各自抢端口 | `Local\` 命名 Mutex；第二实例 `FindWindow` 找到主窗口、`SW_RESTORE` 拉到前面后直接退出（不弹框挂着等人点） |
| 关窗语义 | 用户不知道关窗口会不会中断抓取 | 后端是壳拉起的才问一次：是 = 停服务退出，否 = 最小化到托盘继续跑，取消 = 什么都不做 |
| 日志编码 | 重定向的子进程输出按 ANSI 解码，中文全是问号 | `StandardOutputEncoding` / `StandardErrorEncoding` 显式设 UTF-8 |

安装包里它是默认入口：

    开始菜单\CrawlerFramework               → {app}\desktop\CrawlerDesktop.exe   （桌面窗口，默认）
    开始菜单\CrawlerFramework（浏览器模式） → {app}\CrawlerMonitor.exe            （只起服务，用浏览器访问）

安装向导会查 WebView2 运行时（注册表三处），缺了就说明「桌面窗口需要它，但浏览器模式照样能用」并给出官方补装链接，不拦安装。

```powershell
# 启动壳并验「壳退出后后端一并退出」
pwsh -File Tools/smoke-test-installer.ps1 -AppDir .\deploy\installer\publish

# 只验浏览器模式
pwsh -File Tools/smoke-test-installer.ps1 -AppDir .\deploy\installer\publish -BrowserMode
```

顺带修掉的一处页面缺陷：首页 footer 沿用脚手架布局结构，比视口宽出约 20px，页面因此常驻一条横向滚动条。按 `scrollWidth` / 元素 `getBoundingClientRect` 量出来是 `footer` 越界后，用 `html { overflow-x: clip; }` 抑制横向溢出（`clip` 不创建滚动容器、不影响 `position: fixed`），没有改 footer 定位。

### 7.53 一次让发布连续失败四次的 MsgBox

`v1.1.0` 的 Release 连续四次停在 `Smoke test the installer`，前九步全绿。这段值得记下来，因为它暴露的不是一个 bug，而是三层问题叠在一起。

**第一层：拿不到日志。** 公开仓库匿名取 job log 返回 403，网页 job 页取不到内容，本机没有 `gh`。所以前两轮只能改「让失败自己说出来」：拉起失败、`/health` 超时都把 `logs\desktop-crash.log` 与 `logs\desktop-backend.log` 末 40 行打出来，壳起不来时降级为浏览器模式验完其余部分并打 `::warning::`。

**第二层：注解写了却没出来。** 加了 `::error::` 之后，CI 上仍然只有裸的 `exit code 1`。原因是那段 step 用 `& ./Tools/smoke-test-installer.ps1` 在同一进程内调用，脚本自己写的 `exit 0/1` 会把整个 step 的 pwsh 结束掉 —— 后面的注解代码根本没机会执行。改成 `pwsh -NoProfile -File` 子进程调用、退出码走 `$LASTEXITCODE`，注解才落地。

**第三层才是真 bug。** 日志一出来就很清楚：桌面壳在 runner 上完全正常（`/health` 200，22 秒），壳退出后后端一并退出，失败在最后一步 —— 240 秒后 `CrawlerMonitor.exe` 仍在磁盘上。真正的原因是卸载器弹了个 `MsgBox`「是否同时删除抓取数据？」，而它走的是 `[Code]` 里手写的 `MsgBox`，**`/SUPPRESSMSGBOXES` 管不到**。`/VERYSILENT` 下没人点它，卸载器就一直挂着。

本地三次能过，是因为那几次安装目录里的 `crawler_data` 还是空的、不弹框；CI 上先跑过一次 `/health`，存储初始化过，目录里有文件，必弹。

| 排查动作 | 结果 | 是否推进 |
| --- | --- | --- |
| 加大启动超时 90 → 180 / 240 秒 | 仍失败 | 否 |
| 加 WebView2 运行时安装 step | 仍失败 | 否（但安装包确实需要它） |
| 壳失败降级为浏览器模式 | 仍失败 | 否（失败点在卸载，不在启动） |
| 卸载前后加日志 + `/LOG=` | 一眼看到停在 MsgBox | 是 |

最后修法：静默卸载一律不弹框，默认**保留**数据；要连数据一起删显式传 `/DELETEAPPDATA`，并把这个参数用在冒烟脚本里，顺带加回「卸载后 `crawler_data` 必须 0 文件」的断言。教训是「静默」这个词必须覆盖到自己写的每一处交互，而不是只信命令行开关。

### 7.54 装完第一件事：填起始网址

用户的反馈是「安装后使用说明不清楚」。查下去发现不清楚的不只是文字 —— **首页的 `Start Crawler` 从来没读过配置**。

`CrawlerHub.ControlCrawler("start")` 里 new 了一份硬编码配置：

```csharp
var crawlConfig = new AdvancedCrawlConfiguration
{
    MaxConcurrentTasks = 5,
    MaxDepth = 2,
    SeedUrls = ["https://example.com"],   // IANA 保留域名，永远抓不到东西
    ...
};
```

后果是三层叠加的：

| 用户做的事 | 实际发生 |
| --- | --- |
| 在 Config 页填 Seed URLs、点 Save Configuration | 写进了 appsettings.json，但 `Start Crawler` 不读它 |
| 把 Max Depth 改成 1、并发改成 2 | 同上，启动照样用 2 和 5 |
| 点 Start Crawler | 回报「started successfully」，抓 `example.com`，列表里一条可用的都没有 |

所以这一版先修功能，再改说明。

**做法**：新增 `CrawlRunConfigurationFactory`，把 appsettings 的 `crawlerConfig` 段翻成一次运行的 `AdvancedCrawlConfiguration`，两条入口共用：

| 入口 | 行为 |
| --- | --- |
| SignalR `ControlCrawler("start")`（页面按钮） | 按配置启动；种子为空时回 `Success=false` + 中文提示，不再报假成功 |
| `POST /api/Monitor/control/start`（外部调用） | 请求体不带 `seedUrls` 时补配置里的种子；仍为空则 `400` + `level:"user"`；**只补种子**，请求体里显式写的深度/并发不被覆盖 |

`Headless` 与 `Proxy` 故意不填：它们的真身在 `crawlerConfig:Headless`、`crawlerConfig:Proxy`，在这里赋非空值等于用一次启动盖掉运维在配置文件里的选择。

**发布包也要干净**：`release.yml` 在 publish 之后清空 `publish/appsettings.json` 的 `Seeds.seedUrls`。开发机上试站点留下的种子跟着出厂，用户点启动抓的就是别人的站，而页面上看不出来 —— 和「安装包里混进 crawler_data」是同一类问题。

登录后的第一屏改成有话说：

```
还没有起始网址：打开顶部 Config → Seeds 标签，填至少一个网址并点 Save Configuration，再回来点 Start Crawler。
```

**使用说明**（`deploy/installer/使用说明.txt`）重写成「第 0 节：第一次使用五步」：

1. 开始菜单打开，等状态栏显示「本地服务已就绪」
2. `Config → Seeds`，一行一个网址，点 `Save Configuration`
3. 回 `Home` 点 `Start Crawler`（页面记一行「已按配置启动，种子 N 条」）
4. 往下滚看 `Crawled URLs`，或工具栏「数据目录」
5. `Stop Crawler`

配套加了英文按钮对照表（`Start Crawler` / `Pause` / `Resume` / `Stop Crawler` / `Save Configuration`），因为界面本身是英文、说明是中文，对不上就会卡在第 3 步。安装向导里「查看使用说明」的勾选框从「默认不选」改成**默认勾选**。

实测（命令级）：

| 场景 | 结果 |
| --- | --- |
| 配置里有两个种子，空 body 调 `control/start`（`maxPages=2`,`maxDepth=1`,关 robots） | 20 秒内 content 新增 3 条，最新记录 URL 正是配置里的两个种子及其中一条站内跳转 |
| 清空配置种子后调 `control/start`（body `{}`） | `400`，`{"error":"还没有起始网址：先打开 Config → Seeds 填写至少一个网址并保存，或在本请求体里带 seedUrls。","level":"user"}` |
| 安装 1.1.1 后直接调 `control/start` | 同上 `400`；安装目录 `appsettings.json` 里种子数 = 0 |
| 安装包冒烟 | 117.37 MB（ISCC 117.34 秒），装 → 壳 `/health` 200（73 秒）→ 停 → 卸载，主程序移除、`crawler_data` 清空 |
| 单测 | 1037 通过 0 失败（新增 5 条映射测试） |

### 7.55 界面全中文（1.2.0）

1.1.1 修好了「启动不读配置」，但用户拿到手的第一屏仍是英文：`Start Crawler` / `Config` / `Seeds` / `Save Configuration`。说明是中文、界面是英文，两边对不上就等于没有说明。这一版把 Web 监控台整个翻成中文。

**改的范围**（不是只换标签）：

| 位置 | 改了什么 |
| --- | --- |
| `_Layout.cshtml` | 导航 首页 / 关于 / 配置，`lang="zh-CN"`，页脚 |
| `Home/index.cshtml` | 四个控制按钮、状态卡、进度、性能趋势、最近活动、网址表头；SignalR 事件写进日志的每一行（完成 / 错误 / 发现 / 状态 / 操作） |
| `Config/Index.cshtml` | 七个标签页、全部字段名与说明、四个按钮、校验结果、confirm 提示 |
| `Home/ErrorStats.cshtml` | 概览指标、表头、降级提示标题与正文 |
| `Home/Privacy.cshtml` | 从脚手架模板的 "Use this page to detail your site's privacy policy" 换成真正的「关于」页（界面在哪、数据在哪、怎么开始、许可） |
| `Shared/Error.cshtml` | 异常页中文 |
| `CrawlerHub` / `MonitorController` / `ConfigController` | 返回给页面的提示（已停止抓取 / 已暂停 / 配置已更新 / 起始网址已加入 …） |

**两个不能在 JS 里一把替换的地方**：

- 状态值本身是英文枚举（`Running`/`Paused`/…），它同时被用来拼 CSS 类名 `.status-running`。所以新增 `statusLabels` 只做显示映射，`statusName()` 的英文值继续喂给 `statusClasses`。若图省事把 `statusNames` 直接改成中文，状态灯的颜色会全部退化成默认灰。
- 错误类型同理：`.error-type-network` 这类类名依赖英文枚举名，中文只用在 `errorTypeLabelOf()` 里做显示（含图表图例）。

**实测**（本地 5199 起服务，内置浏览器逐页核对）：

| 页面 | 结果 |
| --- | --- |
| 首页 | 标题「抓取监控台」，按钮 开始抓取 / 暂停 / 继续 / 停止抓取；状态显示「空闲」，卡片「已抓取总数 13 / 内存占用 (MB) 12 / 运行时长 (分钟) 0.0」 |
| 配置 | 七个标签页中文；基础页字段「最大并发任务数 10 / 最大抓取深度 3 / 最大页数 1000 / 请求间隔 500 / 超时 30」与说明文字全部中文；种子页「起始网址」+ 说明「不填就点开始，程序会明确拒绝」 |
| 错误统计 | 「错误统计看板 / 错误概览 / 错误总数 … 空壳页（无正文）/ 错误率」，表头 网址 / 错误类型 / 状态码 / 错误信息 / 重试次数 / 时间 |
| 关于 | 界面在哪、数据在哪、怎么开始抓、许可四节 |
| 残留拉丁词 | 只有 `CrawlerFramework`、`robots.txt`、目录名（`crawler_data` / `blobs` / `logs`）、`SQLite`、示例网址 |

**踩到的坑（与产品无关，记录避免下次重复判断）**：内置浏览器截「种子网址」标签页时，面板一片空白。DOM 查下来 `label`/`textarea` 都在、`display:block`、`class` 里有 `show`，但 `getComputedStyle().opacity` 恒为 0 —— 无头环境不推进 CSS `transition: opacity .15s`，`.fade` 的淡入永远停在起点。同一个标签页在真实浏览器里正常。截图时把过渡关掉（`style.transition='none'; style.opacity='1'`）即恢复可见，内容与源码一致。

## 8. Web监控界面

CrawlerMonitor 是一个 ASP.NET Core 应用：首页看状态与图表，另有错误统计页和配置页；数据全部来自当前存储后端，没有写死的示例数字。

### 8.1 启动

```powershell
# 工作目录必须是 exe 所在目录：appsettings.json、wwwroot 都在这里
cd CrawlerMonitor\bin\Debug\net9.0\win-x64
.\CrawlerMonitor.exe --urls http://127.0.0.1:5199
```

不传 `--urls` 时用 Kestrel 默认的 `http://localhost:5000`。项目是 `SelfContained + PublishSingleFile`，产物在 `bin\Debug\net9.0\win-x64\`，不是 `bin\Debug\net9.0\`；旧目录里的 dll 是历史产物，跑错会看到早已修掉的行号。

### 8.2 存储由配置决定

`Program.cs` 按 `appsettings.json` 的 `crawlerConfig:Storage` 注册存储，不再固定用默认目录：

| `Storage.type` | 读取的字段 | 说明 |
|---|---|---|
| `FileSystem`（默认） | `fileSystemPath` | 相对路径按内容根目录解析；留空则用 `CrawlerDefaults.FileSystemDirectory` |
| `SQLite` | `databaseConnection` | 允许写 `Data Source=crawler.db`，会自动取路径 |
| `MySQL` | `databaseConnection` | 连接串原样传给 `MySQLStorage` |
| `MongoDB` / `Mongo` | `databaseConnection` | 支持 `mongodb://host/db` 指定库名 |

改完配置需要重启进程；运行期改 `appsettings.json` 只会触发配置监听重载，不会重建存储连接。

### 8.3 页面

| 路径 | 内容 |
|---|---|
| `/` | 状态灯、运行时长、内存与 URL 数曲线、活动日志、最近 URL 表 |
| `/Home/ErrorStats` | 错误总数/分类/错误率、错误类型饼图、最近失败记录 |
| `/Config` | 当前配置查看、校验、保存、重置（`/Home/Config` 会 302 到这里） |

前端依赖（Chart.js、SignalR 客户端）都在 `wwwroot/lib` 下本地提供，不依赖 CDN，内网和断网环境一样能打开。

### 8.4 REST 接口

| 方法与路径 | 说明 |
|---|---|
| `GET /health` | 存活探针：`200` + `{status, storage, storageReady, storageState, storageInitSeconds, crawler, uptimeSeconds}`。`status` 取值 `starting`（存储仍在初始化，仍 200）/ `healthy` / `degraded`（能力缺失，仍 200）/ `unhealthy`（初始化失败，`503`）；不查 COUNT、不触发初始化，可安全高频探活 |
| `GET /ready` | 就绪探针：存储初始化完成才 `200` + `{ready:true,...}`，初始化中/失败一律 `503` + `{ready:false, state, elapsedSeconds, error}`；给负载均衡判断要不要导流，别拿它当存活探针 |
| `GET /api/Monitor/status` | 运行状态、已处理总数、进程内存、线程数；另带 `dedup`（本轮去重计数）、`maintenance`（三个定时维护任务的上次/下次/结果，见 8.4）与 `proxy`（代理池摘要 + 巡检状态，见 7.7）；再带 `storageReady` / `storageState` / `storageInitSeconds`——存储尚未就绪时**不去查 COUNT**，直接返回 `totalProcessed: null`（`null` = 还没算，`0` = 真的没有记录），避免仪表盘被建表拖到超时 |
| `GET /api/Monitor/statistics?domain=` | 总数、最近 10 条（不传 domain 时取全库最近）、内存占用 |
| `GET /api/Monitor/urls?page=1&pageSize=50` | 真分页：`offset/limit` 下推到存储，返回 `total` 与 `totalPages`；`pageSize` 限制 1–500 |
| `GET /api/Monitor/errors/statistics` | 错误总数与分类计数、错误率 |
| `GET /api/Monitor/errors/distribution` | 按错误类型聚合的分布与占比 |
| `GET /api/Monitor/errors/recent?count=20` | 最近失败记录（`onlyFailures` 下推到查询，不在内存里筛） |
| `GET /api/Monitor/diagnostics/shell?top=20` | 壳页**按域名**诊断：`total` / `hostCount` / `droppedHosts` / `hosts[{host,count,lastUrl,lastVisibleTextChars,lastHtmlChars,lastSeenAtUtc}]`；进程内计数、重启归零，只记"判了该渲染但没拿到渲染结果"的页面；**不查存储、不受存储就绪闸门影响**（建表期间照样可用）。用来判断 `minVisibleTextLength` 该不该调、往哪调 |
| `POST /api/Monitor/diagnostics/shell/reset` | 清零壳页诊断计数（仅回环），改完阈值后重新观测 |
| `GET /api/Monitor/diagnostics/selectors?top=20` | 选择器**按 (域名, 规则)** 的命中统计：`attempts`/`exact`/`lastGood`/`adaptive`/`misses`/`errors`/`hitRate`/`exactRate`/`adaptiveRescueRate`/`ruleCount`/`ruleHostCount`/`droppedEntries`/`rules[]`（含 `lastUrl`/`lastSeenAtUtc`）+ `hint`；进程内计数、重启归零，见 7.9。不查存储、不走 503 闸门 |
| `POST /api/Monitor/diagnostics/selectors/reset` | 清零选择器命中统计（仅回环），改完 XPath 后重新观测 |
| `GET /api/Monitor/diagnostics/thin?top=20` | 薄正文**按域名**诊断：`minContentLength`/`total`/`hostCount`/`droppedHosts`/`minContentChars`/`hosts[{host,count,lastUrl,lastContentChars,lastThreshold,lastSeenAtUtc}]` + `hint`；只记解析后正文短于阈值的页面，见 7.10。不查存储、不走 503 闸门 |
| `POST /api/Monitor/diagnostics/thin/reset` | 清零薄正文诊断计数（仅回环），改完阈值后重新观测 |
| `GET /api/Monitor/session/cookies` | 会话 Cookie **元信息**（按主机分组，只回 `name`/`path`/`expiresAtUtc`/`secure`/`httpOnly`/`valueLength`，**不回值**）+ `persistEnabled`/`cookieFile`/`lastSavedAtUtc`/`lastLoadedAtUtc`/`seededCount`；首次访问会触发一次文件加载 |
| `POST /api/Monitor/session/cookies/save` | 立刻把内存 Cookie 落盘（仅回环） |
| `DELETE /api/Monitor/session/cookies?host=` | 清空 Cookie（`host` 留空清空全部；仅回环），清完同步写文件 |
| `GET /api/Monitor/proxies` | 代理池现状：`enabled`/`strategy`/`allowDirectFallback`/`count`/`available`，以及每个代理的成败计数、`successRate`、`averageLatencyMs`、`latencySamples`、`isEnabled`、探测状态（`lastProbeAt`/`lastProbeSuccess`/`probeFailCount`/`reviveCount`/`lastProbeError`）与迟滞进度（`probeSuccessStreak`/`reviveRequiredSuccesses`），以及 `health` 巡检段（含 `reviveAfterSuccesses`、`lastReport.pendingRevive`；凭据不回显）与 `supplier` 供应商段（`enabled`/`url`（query 已掩）/`apiKeyVariable`/`apiKeyVariableEmpty`/`runCount`/`successCount`/`failureCount`/`lastFetchedCount`/`lastRedirects`/`lastAddresses`/`lastError`/`skipReason`/`allowedHosts`/`allowlistEnforced`/`applied{added,removed,kept,total}`）。不查存储、不走 503 闸门 |
| `POST /api/Monitor/proxies/test?testUrl=` | 逐个探测代理（仅回环）；`testUrl` 留空用 `crawlerConfig:Proxy:testUrl`，两者都没有则 400——刻意不内置默认探测地址。返回 `probes[]`（每项含 `successStreak`/`requiredSuccesses`）与 `revived`；连续成功达到门槛才复活已禁用代理，**不会**改变 `successCount`/`failCount` |
| `POST /api/Export/urls?format=csv&domain=&limit=1000` | 导出 json/csv/xlsx；`domain` 留空导出最近记录；临时目录用完即删；存储未就绪时直接 `503` + `Retry-After`（见上） |
| `POST /api/Monitor/control/start\|stop` | 启动/停止 |
| `POST /api/Monitor/control/add-seeds` | 追加种子 URL |
| `POST /api/Monitor/maintenance/cleanup?target=all&days=30&max=5000&dryRun=true` | 合并运维入口：`target=rawdata\|blobs\|all`（默认 `all`），一次调用完成历史 RawData 清理与孤儿 blob 回收，返回按 `rawData` / `blobs` 分节；`rawData.affectedUrls` 回显本次动到的地址（最多 20 条，截断时 `affectedUrlsTruncated=true`），`rawData.remaining` 回显被 `max` 截断后还剩多少条（`> 0` 说明保留策略尚未落地）；`dryRun` 默认 `true`；爬虫运行中 `409`；引用集为空或残缺时默认拒绝，`blobs` 段回显 `reason` / `recordsScanned`（`-1` = 该后端不报告，不是 0 条）/ `recordsScannedReported` / `recordsScannedNote` / `recordsUnreadable`；"不可信也照删"需两步确认（先取 428 的 `confirmToken`，再带回来执行） |
| `POST /api/Monitor/raw-data/cleanup?days=30&max=5000&dryRun=true` | 只清历史 RawData（旧入口，保留兼容）；同样回显 `affectedUrls` / `affectedUrlsTruncated` / `remaining`；`dryRun=false` 需 `confirmToken`（两步确认，见 8.4） |
| `DELETE /api/Monitor/urls/{url}` | 删除单条结果 |
| `POST /api/Monitor/api-responses/prune?days=30&max=&dryRun=true` | 裁剪接口索引：`max` 留空时按 `ApiIndexRetention:maxEntries` 的后端默认值（文件 5 万 / SQL 10 万）；`max=0` 显式表示不限；`dryRun=false` 需 `confirmToken`（两步确认，见 8.4） |
| `POST /api/Monitor/api-responses/reindex?applyRetention=&days=&max=` | 从结果记录重重建索引，可顺带套用保留策略 |
| `GET /api/Monitor/api-responses?q=&host=&limit=` | 检索已捕获接口（`q` 匹配接口地址、页面地址与响应体摘要） |
| `GET/POST /api/config`、`POST /api/config/reset\|reload\|validate` | 配置读写 |

> 存储未就绪时，上表中 8 个**读**端点（`statistics`、`urls`、`urls/{url}`、`api-responses`、`errors/statistics`、`errors/distribution`、`errors/recent`、`POST /api/Export/urls`）不再排队等锁，而是立刻返回 `503` + `Retry-After`（初始化中 `5`，失败态 `60`），body 带 `storageReady:false` / `storageState` / `storageInitSeconds` / `retryAfterSeconds`。`/status` 则返回 `200` + `totalProcessed:null`。详见 8.4「存储初始化不再挡住 HTTP 监听」。
>
> `diagnostics/shell`、`diagnostics/selectors`、`diagnostics/thin` 不在这一组里：它们的数据全在内存，存储还在建表时就该能答（那一刻恰恰最需要知道"这个站是不是壳、选择器是不是已经失效"）。

错误分类口径统一在 `ErrorClassifier`：状态码 `0` → `Network`，`403/429` → `AntiBot`，`408/504` → `Timeout`，其余 `>=400` → `Http`，有错误消息 → `Parse`，都不是 → `Unknown`。MySQL/SQLite 用 `COUNT(*)` + `GROUP BY StatusCode` 下推聚合，Mongo 用聚合管道，文件后端遍历结果 JSON 现算。

#### 维护任务状态：`/status` 的 `maintenance` 段

三个定时维护任务（`rawDataCleanup` / `blobGc` / `apiIndexRetention`）跑完只往日志写一行。要回答"昨晚到底跑了吗、跑成没跑成、还欠多少、下次什么时候"，以前只能 grep 日志。现在一次 `GET /api/Monitor/status` 就够：

```json
"maintenance": {
  "rawDataCleanup": {
    "task": "rawDataCleanup", "enabled": true, "unsupported": null,
    "lastRunAt": "2026-12-22T11:05:25.4709043+00:00",
    "outcome": "ok", "skipReason": null, "error": null,
    "counters": { "scanned": 6, "eligible": 6, "selected": 3, "cleared": 3,
                  "failures": 0, "remaining": 3, "estimatedBytesFreed": 1536, "elapsedMs": 296 },
    "nextRunAt": "2026-12-23T11:05:25.4703872+00:00"
  },
  "blobGc": { "task": "blobGc", "enabled": false, "outcome": "disabled",
              "lastRunAt": null, "nextRunAt": null, "counters": null, "unsupported": null,
              "skipReason": null, "error": null },
  "apiIndexRetention": { "task": "apiIndexRetention", "enabled": false, "outcome": "disabled",
                         "lastRunAt": null, "nextRunAt": null, "counters": null, "unsupported": null,
                         "skipReason": null, "error": null }
}
```

`outcome` 的六个取值各有各的下一步动作：

| 取值 | 含义 | 该做什么 |
|---|---|---|
| `ok` | 正常完成，看 `counters` | 若 `counters.remaining > 0`，是单轮上限截断，`remaining` 就是还欠多少 |
| `skipped` | 本轮让路（`skipReason=crawlerBusy`） | 不用管，下个周期会跑；`enabled` 仍为 `true` |
| `failed` | 真故障（异常） | 看 `error` 与日志堆栈，下一轮会按 10 分钟重试 |
| `blocked` | 保护性拒绝（如引用集为空/残缺） | 重试没用；要么修引用集，要么按 `blobGc` 的两步确认放行 |
| `disabled` | 配置里没开 | 要跑就改配置，`Enabled=false` 是默认值 |
| `unsupported` | 当前存储后端不支持该任务 | 换后端；`unsupported` 字段写着后端类型名 |

几条口径：

- **进程内状态，不落盘**：重启后 `lastRunAt` 回到 `null`。重启前的"上次运行"不是本进程干的，报出来等于把上一版结论当成本版事实（与 `statistics.json` 那类"快照当查询结果"是同一类错误）。要留痕看日志。
- **`nextRunAt` 与实际排程同源**：它就是循环里用来 `Task.Delay` 的那个 `delay` 加上当前时间，所以失败重试（10 分钟）与正常间隔（`IntervalHours`）不会各算一套、慢慢漂开。
- **计数与日志同源**：`counters` 就是这一轮返回值的字段，字段名与日志里的一致，对照着看不会出现两个数。
- `dryRun` 下 `cleared`/`deleted` 恒为 0，要看"预计会动多少"读 `selected`/`orphans`。

**`note`：当前配置下"不会发生什么"。** 三个维护任务都会带这条字段。空转靠 `enabled` 与 `outcome` 看不出来：

| 任务 | 关闭时 | 开启 + `dryRun` 时 |
|---|---|---|
| `apiIndexRetention` | `MaxEntries` / `RetentionDays` 都不参与计算，索引只增不减 | `counters.pruned=N` 但一条不删 |
| `rawDataCleanup` | `RetentionDays` / `MaxRecords` 都不参与计算，原始字节留住 | `counters.selected=N` 但一个字节不清 |
| `blobGc` | 孤儿块不回收，`blobs` 目录只增不减 | `counters.orphans=N` 但不删文件 |

`apiIndexRetention` 关闭时（报的是**实际生效值**，文件后端上限是 5 万）：

```json
"apiIndexRetention": {
  "task": "apiIndexRetention", "enabled": false, "outcome": "disabled",
  "note": "enabled=false：定时清理不会运行，MaxEntries=50000 与 RetentionDays=30 都不会生效，接口索引只会增长",
  "lastRunAt": null, "nextRunAt": null, "counters": null
}
```

`rawDataCleanup` 关闭时：

```json
"note": "enabled=false：定时清理不会运行，RetentionDays=30 与 MaxRecords=5000 都不会生效，已存的原始字节不会被回收"
```

`blobGc` 还有一种更阴的空转：**放行开关看着开了、其实没放行**。下面这条 `note` 是两个事实拼起来的（`dryRun` 不删 + 空引用集仍被拦）：

```json
"blobGc": {
  "task": "blobGc", "enabled": true, "outcome": "ok",
  "note": "dryRun=true：会按计划扫描并报数（orphans 是候选数），但不会删除任何文件；allowEmptyReferenceSet=true 但没给 allowUntil，空引用集仍会被拦截（等于没放行）",
  "counters": { "total": 4, "referenced": 0, "orphans": 4, "deleted": 0, "recordsScanned": 0 }
}
```

这四种放行配置都会在 `note` 里被点名：缺 `allowUntil`、`allowUntil` 不是合法 ISO 8601、窗口已过期（不顺延）、只给 `allowUntil` 不给开关（时间戳被忽略）。`note` 只描述配置事实，"本进程已用过一次窗口"属于运行事实，只在当轮日志的 `already-used` 警告里出现。

真删、且放行意图有效（或压根没配）时 `note` 为 `null`——不留常驻空话。**三个任务关闭时各有一条 `[Warning]`**（默认部署一次启动共 3 条），文字与 `note` 同源。`note` 跟着状态走：跑完一轮不会被冲掉，重新读配置时才更新。

#### 接口索引的体积：为什么文件后端默认只留 5 万条

接口索引（captured API）在两种后端里不是一个东西：SQL 后端把条目存在表里，多留只是多占磁盘；文件后端把**整份 `metadata/api_index.jsonl` 读进内存常驻**，一条大约 3.3KB 私有内存。实测（10 万条合成数据，240 字符摘要）：

| 条数 | 首查（加载索引） | 常驻内存（`/status`） | 进程私有内存 | 已加载后检索 |
| --- | --- | --- | --- | --- |
| 10 万 | 4254ms | 235MB | 334MB | 159ms |
| 5 万 | 1688ms | 133MB | 178MB | 65ms |

所以默认上限按后端分开：`crawlerConfig:Storage:ApiIndexRetention:maxEntries` **不写**时，文件后端按 5 万、SQL 后端按 10 万；**写了的数字永远照用**（写 20 万就是 20 万，不会被悄悄压回去），`0` 表示不限。

```json
"apiIndexRetention": {
  "enabled": false,
  "retentionDays": 30,
  "intervalHours": 24,
  "initialDelayMinutes": 5,
  "dryRun": true
}
```

不写 `maxEntries` 就是用后端默认值；要显式控制就自己补上。手动裁剪与定时清理共用同一套默认值（`/api-responses/prune` 不传 `max` 时也按配置走，不会再默认成"不限"）。

**`"maxEntries": null` 和"不写这个键"现在等价**（曾经不是）。它是 `int`，JSON 的 `null` 经配置提供程序会变成空字符串，`ConfigurationBinder` 拿空串去转 `int` 会抛 `InvalidOperationException`，**整个 Monitor 直接启动失败**（`Hosting failed to start`）——这条在 2026-12 修掉了：四个绑定点（apiIndexRetention / blobGc / rawDataCleanup / 清理端点的定时窗口回显）统一走 `TolerantConfigurationBinding.GetTolerant<T>()`，`null` / 空串 / 纯空白都按"未配置"处理并走默认值，同时在日志里点名是哪个键。

口径划得很窄，**只有空值被放过**：写成 `"maxEntries": "abc"` 这种非空非法值照样抛异常、照样启动失败——那是写错了，早失败好过静默用默认值。空值也只影响它自己，同级其它键照常绑定（不会因为一个手抖把整节丢回默认）。

```text
[Warning] ... 配置 crawlerConfig:Storage:ApiIndexRetention 里 1 个键的值为 null 或空串，
按“未配置”处理（走默认值）：maxEntries。这不是报错，但说明配置文件里有该删没删的行
```

看到这条警告不用慌，但确实该把那行删掉——配置里留着 `null` 通常说明"想关掉某个值"却没找到正确写法。

**同一条 `null` 在另一条读配置的路上，后果不一样（已修）。** 进程里有两条读 appsettings 的路：`IConfiguration`（binder，上面这套）和 `IConfigService`（`System.Text.Json` 反序列化成 `AppCrawlerConfig`，`/api/config` 与 `GET/POST /api/config*` 用的就是它）。第二条路上，`int` / `bool` 属性的 `null` 会抛 `JsonException`，而 `LoadConfigAsync` 的 catch 把它当成"整个文件坏了"→ **返回默认配置**：服务照常起来，但你写的所有值一起变成默认值，日志里只有一行 `Failed to load config`。现在读之前会先摘掉 `null` 属性（`JsonNullTolerance`，`""` / `0` / `false` 保留，数组里的 `null` 元素不动），并在日志里点名路径：

```text
[Warning] ... 配置 appsettings.json 里 1 个键为 null，按“未配置”处理（走默认值）：$.crawlerConfig.Storage.apiIndexRetention.maxEntries
```

顺带修掉一个有段时间的坑：`ConfigServiceFactory` 建 `JsonConfigService` 时没把"启动时已经读好的那份配置"和 `configPath` 传下去，新实例停在默认值上——**`/api/config` 曾经永远显示默认值**，跟你文件里写什么都没关系。现在两边一致：文件里 `enabled: true`、`retentionDays: 7`，`/api/config` 就是 `true` / `7`。

**写配置是"合并"，不是"覆盖"（重要）。** 进程只建模了 `crawlerConfig` / `Logging:LogLevel` / `allowedHosts` 三段，而样例 `appsettings.json` 还有 `Monitor`（`ApiToken`）和 `Logging:File`（滚动文件日志）。修前 `POST /api/config` 与 `/api/config/reset` 的做法是"序列化建模的三段 + 整份覆盖文件"，后果是**点一次保存，接口鉴权与文件日志一起静默消失**，界面上还显示成功。现在：

- 先把旧文件读成 JSON 对象，再只把建模的键合并进去，其它段（`Monitor`、`Logging:File`、你自己加的段）原样保留；
- 合并**忽略大小写**并保留文件里原有的键名写法——样例 `crawlerConfig` 内层是 PascalCase（`Basic` / `Downloads`…），按字面合并会写出 `Downloads` 与 `downloads` 两份只差大小写的键，严格的 JSON 解析器会直接拒绝；
- 先写 `appsettings.json.tmp` 再改名替换，不留半截文件；读不懂的文件（根不是 JSON 对象）**拒绝覆盖**，直接报错；
- `ConfigCenter` 段不写（合并会保留旧值），也就是说通过 Web 改"配置中心自身怎么连"不会生效——这是有意为之。

实测（`Monitor:ApiToken=e2e-token`、`Logging:File` 指向临时目录）：`POST /api/config` 把 `maxConcurrentTasks` 从 10 改成 13 → `200`，写回文件里 token 与 `Logging:File` 字段一个不少、值变成 13、无 `.tmp` 残留；`POST /api/config/reload` 后仍是 13（读的确实是文件）；`POST /api/config/reset` 后回到默认 10，token 与 `Logging:File` 依然在。

**请求体里的整节 `null` 按"未配置 = 默认值"补齐（不会 500 了）。** 配置属性都是"非可空 + 有默认值"，但 `System.Text.Json` 遇到 `"proxy": null` 会**把属性赋成 null**，默认值不生效；修前 `POST /api/config` 因此在 `ConfigValidator` 里 NRE → `500`，日志是 `NullReferenceException ... ConfigValidator.cs:line 93`，用户看不出哪一节写错了。现在：

- `ConfigSectionNormalizer.FillMissingSections` 在校验前把为 `null` 的节补成默认实例，响应里多一个字段说明补了哪些：`{"success":true,...,"normalizedSections":["crawlerConfig.proxy"]}`；
- 覆盖的节：`crawlerConfig` 与其下 `basic` / `domains` / `performance` / `antiBot`（含 `retryPolicy`、`blockBackoff`）/ `proxy` / `storage`（含 `blobGc`、`apiIndexRetention`、`rawDataCleanup`）/ `monitoring` / `dataProcessing` / `seeds` / `downloads`，以及 `logging`（含 `logLevel`）、`configCenter`（含 `consul`）；
- 请求体整个为空（字面量 `null`）→ `400 {"success":false,"errors":["Request body is required"]}`；
- 补齐不等于放水：同一份请求里越界的值照样报错（`400` 带 `errors`）。

注意 `POST /api/config` 的语义是**整份替换**：请求体里没出现的建模键会被默认值覆盖。正确用法是"`GET /api/config` 拿一份 → 改要改的 → `POST` 回去"，不要手写片段。

**`ConfigCenter` 这一段改不了，会明确拒绝（以前是静默无效）。** `ConfigCenter` 决定"配置从哪里读"（文件还是 Consul），在进程启动时由 `ConfigServiceFactory` 一次性选定，写路径既不写它、也不会热更新。所以：

- 请求体里改了 `configCenter` 的任意字段（`enabled` / `type` / `consul.address` / `configPrefix` / `refreshIntervalSeconds` / `datacenter` / `token`）→ `400`，`configCenterChanges` 点名差异；
- 想让改动生效，改 `appsettings.json` 后**重启进程**；
- 原样回传（`GET` → `POST`）不算改动，照常 `200`，所以上面的推荐用法不受影响；
- 差异信息里**不会回显 token 值**，只说"已设置的值被修改"。

```json
{
  "success": false,
  "errors": ["ConfigCenter cannot be changed through this endpoint: it is read once at startup ..."],
  "configCenterChanges": ["configCenter.consul.address: http://localhost:8500 -> http://consul.internal:8500"]
}
```

另外：整个索引的裁剪是一次性的内存峰值操作——10 万条裁剪时进程内存会从 235MB 冲到 382MB（`ToList` + 序列化缓冲），不要在内存本来就紧的机器上把上限调到几十万。

存储连接在 Monitor **启动时**就会初始化一次（SQLite 的连接是懒打开的，之前只有 `/health` 会触发初始化，导致重启后第一个打统计/索引端点的请求拿到 `The connection is not open`）。

**但这步初始化不再挡住 HTTP 监听。** 修前它是在 `app.RunAsync()` 之前 `await` 的：SQLite/文件是毫秒级，看不出来；MySQL 冷启动要逐条 `CREATE TABLE` + 补列，实测 26 秒到 1~2 分钟，这段时间 **Kestrel 根本没绑定端口**，探活只能拿到"目标计算机积极拒绝"，编排层据此把一个完全正常的进程判死并重启——重启又要重新建表，循环永远跑不完。现在初始化交给后台的 `StorageStartupBootstrap`，`StartAsync` 立刻返回，端口先起来，进度写进 `StorageStartupState`：

```bash
# 冷启动 MySQL（空 datadir），进程起来 3.1s 端口就能连上，此时建表还在跑
curl -s http://127.0.0.1:5370/health
# {"status":"starting","storage":"MySQLStorage","storageReady":false,
#  "storageState":"Initializing","storageInitSeconds":1.05,...}          # 200

curl -s -o /dev/null -w '%{http_code}' http://127.0.0.1:5370/ready    # 503

# 25.9s 建表完成
curl -s http://127.0.0.1:5370/ready
# {"ready":true,"storage":"MySQLStorage","state":"Ready","elapsedSeconds":25.873}   # 200
```

两条探针分工明确，别混用：

| 探针 | 什么时候 200 | 拿来干什么 |
|---|---|---|
| `/health` | 进程能收请求就 200（`starting` / `degraded` 都是 200），只有初始化**失败**才 503 | liveness：失败重启，其余别重启 |
| `/ready` | 存储初始化完成才 200，`Initializing` 与 `Failed` 都 503 | readiness：别把流量导给还没建完表的实例 |

初始化**失败**时进程不退出（退出只会让编排层陷入"重启也建不完表"的循环）：`/health` 立刻转 503 `status=unhealthy`、`storageError` 带原因，`/ready` 持续 503。实测把端口改成 3398（无实例）：1.4s 端口可连，3.5s `/health` 503 `Failed`、`error=Unable to connect to any of the specified MySQL hosts.`，进程仍在。

初始化窗口里**读端点不会去排队等锁**：`/status` 先答"未就绪"（`totalProcessed: null`），其余 8 个读端点直接答 `503` + `Retry-After`。修前的对照实测很直观：

| 请求（MySQL 冷启动中） | 修前 | 修后 |
|---|---|---|
| `GET /api/Monitor/status` | 排队等 COUNT | **315ms** 返回 `totalProcessed: null`、`storageReady: false` |
| `GET /api/Monitor/statistics` | **13.78s** 才返回 `200`（`totalUrls: 0`） | **503**，`Retry-After: 5`，body 带 `storageState` / `storageInitSeconds` |

被拦的读端点（初始化中 / 失败态都答 503）：

| 端点 | 初始化中 | 失败态 |
|---|---|---|
| `/api/Monitor/statistics`、`/urls`、`/urls/{url}` | `503` + `Retry-After: 5` | `503` + `Retry-After: 60` |
| `/api/Monitor/api-responses`、`/errors/statistics`、`/errors/distribution`、`/errors/recent` | 同上 | 同上 |
| `POST /api/Export/urls?format=&domain=&limit=` | 同上（且**不会先建临时目录**） | 同上 |

重试间隔分两档是有意的：`Initializing` 是"等 5 秒多半就好了"，`Failed` 是终态——秒级重试只会朝一个不会好的端点连刷，所以给 60 秒并让正文直接说"详见 `/health` 的 `storageError`"。`storageState` 沿用 `Pending` / `Initializing` / `Failed` 这套字面量，跟 `/status` 完全一致（不复用 `/health` 的 `starting` / `unhealthy`，否则同一个字段名要维护两套映射）。写/维护端点（`/control/*`、`/raw-data/cleanup`、`/api-responses/prune`、`/maintenance/cleanup`）不加这层：它们本来就要存储，手动触发时重试即可。

`Statistics` 与 `Export` 两个控制器共用 `StorageGateResponse` 生成同一个 503 形态（正文 + `Retry-After`），避免"同一个状态两种说法"。

**仪表盘**（`/` 首页）每 5 秒轮询 `/api/Monitor/statistics`，遇到 `503` 时不再沉默：显示一条提示（初始化中带已耗时与"5 秒后自动重试"，失败态直接说"重启前重试不会恢复，详见 `/health`"），并把 `Total URLs` / `Memory` 显示成 `—` 而不是上一次的旧数字；就绪后下一轮轮询自动隐藏提示并恢复数值。

`/statistics` 这类"就是来查数据"的端点以前只能等锁（它没有别的答案），但等 13 秒的代价是面板误报；现在有了明确的"现在不能答"，调用方按 `Retry-After` 重试即可。就绪后一切照旧：`/status` 返回 `totalProcessed: 0`、`storageReady: true`，`/statistics` 返回 `200`。

### 8.5 SignalR 事件

Hub 地址 `/crawlerHub`。事件订阅只发生一次（单例 `CrawlerEventBroadcaster`），不会随客户端连接数增长。

服务端 → 客户端：

| 事件 | 字段 |
|---|---|
| `StatusChanged` | `previousStatus`、`status`、`isRunning`、`message`、`timestamp` |
| `CrawlCompleted` | `url`、`depth`、`contentType`、`contentLength`、`discoveredUrlCount`、`timestamp` |
| `CrawlError` | `url`、`depth`、`errorType`、`errorMessage`、`timestamp` |
| `UrlDiscovered` | `sourceUrl`、`discoveredUrlCount`、`addedUrls`、`timestamp` |
| `CurrentStatus` | `status`、`isRunning`、`uptime`（分钟）、`jobId`、`statistics`、`crawlState` |
| `ControlResult` | `success`、`message` |

客户端 → 服务端：`RequestCurrentStatus()`、`ControlCrawler(action)`，`action` 取 `start|stop|pause|resume`。

`CrawlError` 只发错误类型与消息，不发异常堆栈。

#### 8.5.1 载荷大小写分层（前端读取要"双认"）

同一个后端同时存在三种命名形态，前端不能只按一种写：

| 载荷来源 | 形态 | 例子 |
|---|---|---|
| 匿名对象 / 类型化对象（MVC 默认 `CamelCase` 策略） | **camelCase** | `/api/monitor/errors/statistics` 的 `totalErrors`；SignalR 外层 `status`、`crawlState.totalUrlsProcessed` |
| `Dictionary<string,object>` 直接 `Ok(...)` | **PascalCase**（键原样输出） | `/api/export/statistics` 的 `Status` / `Uptime` / `ProcessedCount` / `InFlight`；SignalR 的 `statistics` 段 |
| `enum` 数字 | **整数** | `StatusChanged` 的 `status`：`0 Idle / 1 Running / 2 Paused / 3 Stopping / 4 Stopped / 5 Completed / 6 Error` |

修前三个页面全部按 PascalCase 读，结果是静默失效：错误统计页恒 0、饼图与最近错误表永远为空，配置页 `Storage.Type` 读不到（真实键是 `type`），仪表盘 `status` 恒显示 `Unknown`、进度恒 0。现在三处页面各有 `pick(obj, 'camelName', 'PascalName')`，枚举走 `statusName()` 映射后再显示；`Config/Index` 的 `config.CrawlerConfig.*` 外层保持 PascalCase 是对的——那是 `AppCrawlerConfig` 的属性名，`POST /api/config` 按它绑定。

需要新增字段时，先 `curl` 一次真实响应确认形态，再写读取代码；不要照抄别的端点的写法。

### 8.6 安全边界

- 读接口对外开放（同一台机器或内网可直接访问页面）。
- 写操作——启停爬虫、加种子、删记录、改/重置/重载配置——加了 `LoopbackOnly` 过滤器：回环来源直接放行；非回环来源需要携带正确 Token（`X-Api-Token` 头，或 `Authorization: Bearer <token>`），未配置 Token 时一律 `403`。
- Token 来自环境变量 `CRAWLER_MONITOR_TOKEN`（优先）或配置 `Monitor:ApiToken`，建议只放环境变量/密钥管理，不要写进仓库；比较用定时比较，不按字节提前返回。
- `POST /api/config`、`POST /api/config/reset` 会改写 `appsettings.json`，但**只合并建模的键**：`Monitor:ApiToken`、`Logging:File` 与其它自定义段不会被抹掉（修前会，等于一次保存把鉴权关掉）。
- `/Views` 不再作为静态目录暴露（此前 `.cshtml` 与 `.cs` 源码可直接下载）。
- `/debug-routes` 默认不注册，只有设置 `CRAWLER_DEBUG_ROUTES=1` 才启用。
- 仍没有账号/角色体系：Token 是单值共享密钥，只解决“谁能调写接口”，不解决审计与分权。

## 9. 部署和运维

### 9.1 Docker部署

仓库已带三个 Dockerfile：`CrawlerMonitor/Dockerfile`（aspnet 运行时 + `HEALTHCHECK` 探 `/health`）、`CrawlerConsole/Dockerfile`、`CrawlerFramework/Dockerfile`。监控镜像的探活命令是 `curl -fsS http://127.0.0.1:8080/health`，容器内固定监听 8080。

```bash
docker build -f CrawlerMonitor/Dockerfile -t crawler-monitor .
docker run -d -p 8080:8080 \
  -e CRAWLER_MONITOR_TOKEN=<写操作令牌> \
  -e CRAWLER_DATA_DIR=/data \
  -v crawler-data:/data \
  crawler-monitor
```

`docker ps` 的 `STATUS` 会显示 `healthy/unhealthy`，配合编排的 restart 策略即可自愈。

### 9.2 生产环境配置

```json
// appsettings.Production.json
{
  "Logging": {
    "LogLevel": {
      "Default": "Information",
      "Microsoft": "Warning",
      "System": "Warning"
    },
    "File": {
      "Enabled": true,
      "Directory": "logs",
      "FileNamePrefix": "crawler-monitor",
      "MaxFileBytes": 10485760,
      "RetentionFiles": 5,
      "MinimumLevel": "Information"
    }
  },
  "Monitor": {
    "ApiToken": ""
  },
  "crawlerConfig": {
    "Basic": {
      "maxConcurrentTasks": 10,
      "perDomainMaxConcurrency": 2,
      "maxDepth": 3,
      "requestDelay": "00:00:01",
      "timeoutSeconds": 30
    },
    "Storage": {
      "type": "SQLite",
      "databaseConnection": "Data Source=/data/crawler.db",
      "blobGc": {
        "enabled": true,
        "intervalHours": 24,
        "initialDelayMinutes": 5,
        "dryRun": false,
        "allowEmptyReferenceSet": true,
        "allowUntil": "2026-12-09T02:00:00Z"
      }
    }
  }
}
```

`Storage:BlobGc` 里的"空引用集也照删"是**定时任务**的配置项，判据不是单个布尔，而是"开关 + 截止时间"两把钥匙：`allowEmptyReferenceSet=true` 只是表明知道后果，必须同时给 `allowUntil`（ISO 8601，建议带 `Z`）才真正放行，且只在**当前时间早于这个时间点**时有效。

- 到点即失效，不顺延、不自动续期；时间戳写错（非 ISO 8601）按不放行处理，不会退回"永久允许"。
- 同一进程内同一个 `allowUntil` 只用一次：真用过之后再评估返回 `already-used`。进程重启会重置这一条（配置读的是磁盘上的同一个值），所以**时间窗才是真正的兜底**，别把 `allowUntil` 设成一年后。
- 只有 `allowEmptyReferenceSet` 没有 `allowUntil` 的旧写法**现在会被拒绝**（日志明确写 `缺少 AllowUntil`），这是有意的行为变更。
- 判定结果会写进日志，也会在 `maintenance/cleanup` 的 `blobs.scheduledAllowance` 里回显（`permitted` / `reason` / `until`），排查"为什么昨晚没删"不必翻日志猜。

用完就把 `allowUntil` 改成过去的时间点，或者直接删掉这一行——不要留一个"未来某个时间"的窗口挂着。

HTTP 入口的同一个能力走的是"两步确认令牌"，两者不共用参数，也不能互相替代。

键名就是 `crawlerConfig`（大小写不敏感），存储字段是 `Storage.type` + `Storage.databaseConnection` / `Storage.fileSystemPath`，见 8.2。

- `perDomainMaxConcurrency`：单域名并发上限，与 `requestDelay` 一起决定同域请求节奏（见 4.2）。
- `Storage.blobGc`：监控进程内的定时内容块回收，默认关闭；`dryRun` 默认 `true`，先看日志里的孤儿块数量再关掉。爬虫运行中会自动跳过本轮。
- `Logging.File`：内置滚动文件日志（按大小滚动、保留 N 份），不引第三方包。
- `Monitor.ApiToken`：留空即维持“写操作仅回环”，生产直连部署时用环境变量 `CRAWLER_MONITOR_TOKEN` 注入。

## 10. 故障排除

### 10.1 常见问题解决

1. **内存泄漏**
   ```csharp
   // 定期清理
   services.AddSingleton<ObjectPool<HttpClient>>();
   // 监控内存使用
   var memory = GC.GetTotalMemory(false) / 1024 / 1024;
   ```

2. **连接超时**
   ```csharp
   var config = new AdvancedCrawlConfiguration
   {
       TimeoutSeconds = 60,
       RetryPolicy = new RetryPolicy { MaxRetries = 3 }
   };
   ```

3. **反爬虫封锁**
   ```csharp
   config.EnableAntiBotDetection = true;
   config.ProxySettings.Enabled = true;
   config.RequestDelay = TimeSpan.FromSeconds(2);
   ```

4. **加了种子、跑完却是 0 条**

   按这个顺序看日志和三处读数：

   - `/api/Monitor/statistics` 的 `QueueLength` 降到 0、`ProcessedCount` 仍是 0 → 页面卡在处理中而非没入队；
   - 日志里出现 `falling back to headless` 之后长时间没有下文 → 浏览器初始化卡住，`FallbackTimeout` 会兜底（见 7.4）；
   - 日志里有 `Task queue became empty` 后紧接着 `Worker was canceled` → 被自动停止掐掉，检查 `autoStopTimeout` 与在途页面的渲染耗时。

5. **正文入库是乱码 / `content` 是二进制**

   查日志里的 `Response <url> declared Content-Encoding: ...`。出现 `br` 而入库仍是乱码，说明还在跑旧版本（只认 gzip/deflate）；出现 `zstd` 或其它编码，会看到明确的下载失败记录——这是预期行为，见 7.3。

### 10.2 日志配置

```csharp
// 控制台日志 + 内置滚动文件日志（不依赖第三方日志包）
services.AddLogging(builder =>
{
    builder.AddConsole().SetMinimumLevel(LogLevel.Debug);

    var logDirectory = Environment.GetEnvironmentVariable("CRAWLER_LOG_DIR");
    if (!string.IsNullOrWhiteSpace(logDirectory))
    {
        builder.AddProvider(new RollingFileLoggerProvider(new RollingFileLoggerOptions
        {
            Directory = logDirectory,
            FileNamePrefix = "crawler-console",
            MaxFileBytes = 10 * 1024 * 1024,
            RetentionFiles = 5,
        }));
    }
});
```

监控站不需要写代码，配置 `Logging:File:Enabled=true` 即可（字段见 9.2），文件在 `logs/crawler-monitor.log`，超过 `MaxFileBytes` 滚动为 `.1.log`……并保留 `RetentionFiles` 份。运行中文件可被 tail/复制（以 `FileShare.ReadWrite` 打开）。

## 11. 性能优化建议

1. **连接池优化**
   ```csharp
   services.AddHttpClient("CrawlerClient")
           .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
           {
               MaxConnectionsPerServer = 100,
               UseProxy = false
           });
   ```

2. **内存管理**
   ```csharp
   // 使用对象池
   var httpClientPool = new HttpClientPool(maxClients: 20);
   // 定期清理缓存
   await storage.ClearAllAsync();
   ```

3. **数据库优化**
   ```sql
   -- 为SQLite创建索引
   CREATE INDEX IX_CrawlResults_Url ON CrawlResults(Url);
   CREATE INDEX IX_CrawlResults_ProcessedAt ON CrawlResults(ProcessedAt);
   ```

这个框架提供了完整的企业级爬虫解决方案，可以根据具体需求进行配置和扩展。建议从基本配置开始，逐步启用高级功能。
