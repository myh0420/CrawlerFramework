// CrawlerCore/Configuration/SelectorExtractionConfigProvider.cs

namespace CrawlerFramework.CrawlerCore.Configuration
{
    using System;
    using System.Threading;
    using CrawlerFramework.CrawlerEntity.Configuration;
    using CrawlerFramework.CrawlerInterFaces.Interfaces.Configuration;
    using Microsoft.Extensions.Configuration;
    using Microsoft.Extensions.Logging;
    using Microsoft.Extensions.Primitives;

    /// <summary>
    /// 字段抽取规则的"当前快照"提供者：保存后不重启也能让新规则生效.
    /// </summary>
    /// <remarks>
    /// <para>
    /// 解析器（<c>IParser</c>）是单例，启动时把 <c>crawlerConfig:Parsing:SelectorExtraction</c>
    /// 绑成一份快照就再不看配置了。所以"改完点保存即生效、不用重启"这句话对其它节成立，
    /// 对字段抽取曾经是假的：保存只改文件，规则要重启才用得上（实测：页面上新加的
    /// <c>author</c> 规则在同一进程里抓不到，重启后才有）。
    /// </para>
    /// <para>
    /// 这里订阅两条变更源：① 配置服务的 <c>ConfigChanged</c>（事件里直接带新配置，
    /// 不依赖文件监听时序）；② <c>IConfiguration</c> 的 reload token（兜住"用户手改 appsettings.json"）。
    /// 变更时生成**新的快照对象**，解析器靠"引用变没变"判断要不要重建提取器——
    /// 比每页比较整份规则便宜，也不会在并发解析中途改到别人正在用的列表。
    /// </para>
    /// </remarks>
    public sealed class SelectorExtractionConfigProvider : IDisposable
    {
        /// <summary>
        /// 配置节点路径.
        /// </summary>
        public const string SectionPath = "crawlerConfig:Parsing:SelectorExtraction";

        /// <summary>
        /// 默认指纹文件路径（与配置项默认值保持一致）.
        /// </summary>
        public const string DefaultFingerprintPath = "metadata/selector_fingerprints.json";

        /// <summary>
        /// 默认最多保留指纹条数.
        /// </summary>
        public const int DefaultMaxFingerprints = 5000;

        private readonly IConfiguration configuration;

        private readonly ILogger<SelectorExtractionConfigProvider>? logger;

        private readonly IConfigService? configService;

        private readonly EventHandler<ConfigChangedEventArgs>? configChangedHandler;

        private readonly IDisposable? reloadSubscription;

        private SelectorExtractionConfig? current;

        private bool disposed;

        /// <summary>
        /// Initializes a new instance of the <see cref="SelectorExtractionConfigProvider"/> class.
        /// </summary>
        /// <param name="configuration">配置根.</param>
        /// <param name="logger">日志记录器（可空）.</param>
        /// <param name="configService">配置服务（可空；为空时只靠 reload token）.</param>
        public SelectorExtractionConfigProvider(
            IConfiguration configuration,
            ILogger<SelectorExtractionConfigProvider>? logger = null,
            IConfigService? configService = null)
        {
            ArgumentNullException.ThrowIfNull(configuration);

            this.configuration = configuration;
            this.logger = logger;
            this.configService = configService;

            this.current = Clone(Read(configuration.GetSection(SectionPath)));

            // 兜底源：手改 appsettings.json 时没有 ConfigChanged，只有 reload token
            this.reloadSubscription = ChangeToken.OnChange(
                configuration.GetReloadToken,
                this.ReloadFromConfiguration);

            if (configService != null)
            {
                this.configChangedHandler = (_, args) => this.Apply(
                    args.NewConfig?.CrawlerConfig?.Parsing?.SelectorExtraction);

                configService.ConfigChanged += this.configChangedHandler;
            }
        }

        /// <summary>
        /// Gets 当前生效的字段抽取配置；从未配置过时为 null.
        /// </summary>
        /// <remarks>
        /// 返回的是不可变快照：调用方可以长期持有，比较引用即可判断"规则有没有换过"。
        /// </remarks>
        public SelectorExtractionConfig? Current => Volatile.Read(ref this.current);

        /// <summary>
        /// 从配置节读一份字段抽取配置.
        /// </summary>
        /// <param name="section">配置节点.</param>
        /// <returns>配置；节点不存在时返回 null.</returns>
        public static SelectorExtractionConfig? Read(IConfigurationSection? section)
        {
            if (section == null || !section.Exists())
            {
                return null;
            }

            var config = new SelectorExtractionConfig
            {
                Enabled = bool.TryParse(section["Enabled"], out var enabled) && enabled,
                Adaptive = !bool.TryParse(section["Adaptive"], out var adaptive) || adaptive,
                MinScore = double.TryParse(section["MinScore"], out var minScore) ? minScore : 0.55,

                // 默认开启；只有显式写 false 才关（配置漏写不能把"防错数据"的校验关掉）
                ValidateRescuedText = !bool.TryParse(section["ValidateRescuedText"], out var validateRescued) || validateRescued,
                FingerprintPath = section["FingerprintPath"] is { Length: > 0 } path ? path : DefaultFingerprintPath,
                MaxFingerprints = int.TryParse(section["MaxFingerprints"], out var max) ? max : DefaultMaxFingerprints,
            };

            foreach (var ruleSection in section.GetSection("Rules").GetChildren())
            {
                var name = ruleSection["Name"];
                var xpath = ruleSection["XPath"];
                var css = ruleSection["Css"];

                // 只填 css 的规则也是合法规则：以前这里要求 xpath 非空，
                // 纯 CSS 规则会被静默丢掉，页面表现就是"配了选择器却一条统计都没有"
                if (string.IsNullOrWhiteSpace(name) ||
                    (string.IsNullOrWhiteSpace(xpath) && string.IsNullOrWhiteSpace(css)))
                {
                    continue;
                }

                config.Rules.Add(new SelectorFieldRule
                {
                    Name = name,
                    XPath = xpath ?? string.Empty,
                    Css = css,
                    Attribute = ruleSection["Attribute"],
                    Multiple = bool.TryParse(ruleSection["Multiple"], out var multiple) && multiple,
                });
            }

            return config;
        }

        /// <summary>
        /// 生成一份独立快照（深拷贝）.
        /// </summary>
        /// <param name="source">源配置.</param>
        /// <returns>新快照；源为 null 时返回 null.</returns>
        /// <remarks>
        /// 必须新建对象：上游把同一个实例改了字段的话，靠引用比较就永远判不出"变了"。
        /// </remarks>
        public static SelectorExtractionConfig? Clone(SelectorExtractionConfig? source)
        {
            if (source == null)
            {
                return null;
            }

            var clone = new SelectorExtractionConfig
            {
                Enabled = source.Enabled,
                Adaptive = source.Adaptive,
                MinScore = source.MinScore,
                ValidateRescuedText = source.ValidateRescuedText,
                FingerprintPath = source.FingerprintPath,
                MaxFingerprints = source.MaxFingerprints,
            };

            foreach (var rule in source.Rules)
            {
                clone.Rules.Add(new SelectorFieldRule
                {
                    // 空值归一：两条变更源给同一份规则的"空"不是同一种空——
                    // appsettings 走 IConfiguration 读出来是 ""，走 JSON 反序列化则是 null。
                    // 不归一的话 IsEquivalent 会认为"规则变了"，每次回看配置都白重建一次提取器。
                    Name = rule.Name ?? string.Empty,
                    XPath = rule.XPath ?? string.Empty,
                    Css = rule.Css ?? string.Empty,
                    Attribute = rule.Attribute ?? string.Empty,
                    Multiple = rule.Multiple,
                });
            }

            return clone;
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (this.disposed)
            {
                return;
            }

            this.disposed = true;
            this.reloadSubscription?.Dispose();

            if (this.configService != null && this.configChangedHandler != null)
            {
                this.configService.ConfigChanged -= this.configChangedHandler;
            }
        }

        /// <summary>
        /// 判两份配置内容是否一致（一致就不换引用，免得白白重建提取器）.
        /// </summary>
        /// <param name="left">左.</param>
        /// <param name="right">右.</param>
        /// <returns>一致返回 true.</returns>
        private static bool IsEquivalent(SelectorExtractionConfig? left, SelectorExtractionConfig? right)
        {
            if (ReferenceEquals(left, right))
            {
                return true;
            }

            if (left == null || right == null)
            {
                return false;
            }

            if (left.Enabled != right.Enabled ||
                left.Adaptive != right.Adaptive ||
                !left.MinScore.Equals(right.MinScore) ||
                left.ValidateRescuedText != right.ValidateRescuedText ||
                !string.Equals(left.FingerprintPath, right.FingerprintPath, StringComparison.Ordinal) ||
                left.MaxFingerprints != right.MaxFingerprints ||
                left.Rules.Count != right.Rules.Count)
            {
                return false;
            }

            for (var i = 0; i < left.Rules.Count; i++)
            {
                var a = left.Rules[i];
                var b = right.Rules[i];
                if (!string.Equals(a.Name, b.Name, StringComparison.Ordinal) ||
                    !string.Equals(a.XPath, b.XPath, StringComparison.Ordinal) ||
                    !string.Equals(a.Css, b.Css, StringComparison.Ordinal) ||
                    !string.Equals(a.Attribute, b.Attribute, StringComparison.Ordinal) ||
                    a.Multiple != b.Multiple)
                {
                    return false;
                }
            }

            return true;
        }

        private void ReloadFromConfiguration() =>
            this.Apply(Read(this.configuration.GetSection(SectionPath)));

        private void Apply(SelectorExtractionConfig? next)
        {
            var snapshot = Clone(next);
            var previous = Volatile.Read(ref this.current);

            if (IsEquivalent(previous, snapshot))
            {
                return;
            }

            Volatile.Write(ref this.current, snapshot);

            this.logger?.LogInformation(
                "Field selector rules reloaded: enabled={Enabled}, rules={Count}, adaptive={Adaptive}, minScore={MinScore}, maxFingerprints={MaxFingerprints}",
                snapshot?.Enabled ?? false,
                snapshot?.Rules.Count ?? 0,
                snapshot?.Adaptive ?? false,
                snapshot?.MinScore ?? 0d,
                snapshot?.MaxFingerprints ?? 0);
        }
    }
}


