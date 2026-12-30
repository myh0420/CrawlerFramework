// CrawlerCore/Configuration/ParsingSectionGuard.cs

namespace CrawlerFramework.CrawlerCore.Configuration
{
    using System.Text.Json;
    using System.Text.Json.Nodes;
    using CrawlerFramework.CrawlerEntity.Configuration;

    /// <summary>
    /// 配置写入时守住 <c>Parsing</c> 节的工具。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 背景：配置页与脚本历来只提交七节（Basic/Domains/Performance/AntiBot/Proxy/Storage/Seeds）。
    /// <c>Parsing</c> 是后端后补建模的一节，这类请求里根本没有这个键。
    /// 若写入时按"未提交 = 默认值"处理，用户手配的 CSS/XPath 规则会被一次普通保存清成空数组，
    /// 而且接口返回 success —— 这种"看不见的数据丢失"必须挡在写入路径上。
    /// </para>
    /// <para>
    /// 之所以用 JsonNode 而不是强类型，是因为只有原始请求体才能表达"这个键到底有没有出现"，
    /// 强类型对象在缺省时会自动落成默认值，区分不出来。
    /// </para>
    /// </remarks>
    public static class ParsingSectionGuard
    {
        /// <summary>
        /// 解析请求体用的选项：与 MVC 默认一致（键名不敏感、允许注释）.
        /// </summary>
        private static readonly JsonSerializerOptions BodyOptions = new ()
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
        };

        /// <summary>
        /// 请求体没带 Parsing 节时，把当前生效的字段规则补进去.
        /// </summary>
        /// <param name="root">请求体根对象（就地修改）.</param>
        /// <param name="current">当前配置（缺省时补它的 Parsing）.</param>
        /// <returns>是否补过；已带该节或形状不对时为 false.</returns>
        public static bool PinParsingSection(JsonObject root, AppCrawlerConfig? current)
        {
            var crawlerKey = FindKey(root, "crawlerConfig");
            JsonObject crawlerSection;

            if (crawlerKey == null)
            {
                crawlerSection = new JsonObject();
                root["crawlerConfig"] = crawlerSection;
            }
            else if (root[crawlerKey] is JsonObject existing)
            {
                crawlerSection = existing;
            }
            else
            {
                // 形状不对就交给后面的反序列化去报错，别在这里替它猜
                return false;
            }

            if (FindKey(crawlerSection, "parsing") != null)
            {
                return false;
            }

            var parsing = current?.CrawlerConfig?.Parsing ?? new ParsingConfig();
            crawlerSection["Parsing"] = JsonSerializer.SerializeToNode(parsing, BodyOptions);
            return true;
        }

        /// <summary>
        /// 把请求体根对象按强类型配置反序列化.
        /// </summary>
        /// <param name="root">请求体根对象.</param>
        /// <returns>配置；类型不符时抛 <see cref="JsonException"/>.</returns>
        public static AppCrawlerConfig? DeserializeConfig(JsonObject root) =>
            root.Deserialize<AppCrawlerConfig>(BodyOptions);

        /// <summary>
        /// 按忽略大小写找键名（配置文件里是 PascalCase，请求体可能是 camelCase）.
        /// </summary>
        /// <param name="obj">对象.</param>
        /// <param name="name">键名.</param>
        /// <returns>实际键名；没有时 null.</returns>
        public static string? FindKey(JsonObject obj, string name)
        {
            foreach (var pair in obj)
            {
                if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
                {
                    return pair.Key;
                }
            }

            return null;
        }
    }
}
