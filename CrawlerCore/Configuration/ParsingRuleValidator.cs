// CrawlerCore/Configuration/ParsingRuleValidator.cs

namespace CrawlerFramework.CrawlerCore.Configuration
{
    using CrawlerFramework.CrawlerCore.Extractors;
    using CrawlerFramework.CrawlerEntity.Configuration;

    /// <summary>
    /// 字段抽取规则的保存前校验.
    /// </summary>
    /// <remarks>
    /// 把校验放在写入路径上有两个理由：一是 CSS 翻译失败（<c>:has</c>、<c>:nth-of-type(3n+1)</c>
    /// 这类不支持）在抓取时只表现为"这页这个字段永远是空的"，排查成本高得多；
    /// 二是配置页"校验"按钮与"保存"按钮必须用同一套判据，否则会出"校验说通过、保存被拒"。
    /// </remarks>
    public static class ParsingRuleValidator
    {
        /// <summary>
        /// 校验规则集：字段名必填且不重复、CSS/XPath 至少一个、CSS 必须能翻译.
        /// </summary>
        /// <param name="extraction">字段抽取配置.</param>
        /// <returns>错误列表（空表示通过）.</returns>
        public static List<string> Validate(SelectorExtractionConfig? extraction)
        {
            var errors = new List<string>();
            if (extraction?.Rules == null)
            {
                return errors;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var index = 0;

            foreach (var rule in extraction.Rules)
            {
                index++;
                var label = string.IsNullOrWhiteSpace(rule.Name)
                    ? $"第 {index} 条规则"
                    : $"第 {index} 条规则「{rule.Name}」";

                if (string.IsNullOrWhiteSpace(rule.Name))
                {
                    errors.Add($"{label}：字段名不能为空");
                }
                else if (!seen.Add(rule.Name.Trim()))
                {
                    errors.Add($"{label}：字段名重复（同名会让后一条覆盖前一条，取到的值只可能是一个）");
                }

                if (string.IsNullOrWhiteSpace(rule.Css) && string.IsNullOrWhiteSpace(rule.XPath))
                {
                    errors.Add($"{label}：CSS 与 XPath 至少填一个");
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(rule.Css)
                    && !CssSelectorTranslator.TryTranslate(rule.Css, out _, out var cssError))
                {
                    errors.Add($"{label} 的 CSS 翻译不了：{cssError}");
                }
            }

            return errors;
        }
    }
}
