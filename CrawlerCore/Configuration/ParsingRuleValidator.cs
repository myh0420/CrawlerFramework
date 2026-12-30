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
        /// 最低匹配分的下界：再低就等于取消分数门槛（任何命中都算），失去自愈的判别力.
        /// </summary>
        public const double MinAllowedScore = 0.05;

        /// <summary>
        /// 校验整节字段抽取配置：标量范围 + 规则集.
        /// </summary>
        /// <param name="extraction">字段抽取配置.</param>
        /// <returns>错误列表（空表示通过）.</returns>
        public static List<string> Validate(SelectorExtractionConfig? extraction)
        {
            var errors = new List<string>();
            if (extraction == null)
            {
                return errors;
            }

            // 标量先验。这些值配错不会抛异常，只会让抽取"静默不工作"：
            // minScore 填成 2 就永远不命中，maxFingerprints 填 0 就一个指纹都存不下。
            if (double.IsNaN(extraction.MinScore) || extraction.MinScore < MinAllowedScore || extraction.MinScore > 1)
            {
                errors.Add(
                    $"最低匹配分 {extraction.MinScore} 超出范围：只能填 {MinAllowedScore}–1"
                    + $"（低于 {MinAllowedScore} 等于取消分数门槛，任何命中都算）");
            }

            if (extraction.MaxFingerprints <= 0)
            {
                errors.Add($"指纹数量上限 {extraction.MaxFingerprints} 不合法：必须大于 0（填 0 会让选择器自愈一个指纹都存不下）");
            }

            var pathError = ValidateFingerprintPath(extraction.FingerprintPath);
            if (pathError != null)
            {
                errors.Add(pathError);
            }

            if (extraction.Rules == null)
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

        /// <summary>
        /// 指纹文件路径只许相对路径：绝对路径会把文件写到配置目录外面（这台机器上 C 盘只放系统）.
        /// </summary>
        /// <param name="path">配置里的路径.</param>
        /// <returns>错误文案；合法时返回 null.</returns>
        private static string? ValidateFingerprintPath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                // 留空等于用默认值，合法
                return null;
            }

            if (path.Contains("..", StringComparison.Ordinal))
            {
                return $"指纹文件路径「{path}」不允许出现 ..：指纹文件必须留在配置目录里，不能跳出去";
            }

            if (Path.IsPathRooted(path))
            {
                return $"指纹文件路径「{path}」必须是相对路径（默认 metadata/selector_fingerprints.json），"
                    + "绝对路径会写到配置目录之外";
            }

            return null;
        }
    }
}
