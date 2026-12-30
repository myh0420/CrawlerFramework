// CrawlerCore/Extractors/ElementFingerprintMatcher.cs

namespace CrawlerFramework.CrawlerCore.Extractors;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using CrawlerFramework.CrawlerEntity.Models;
using HtmlAgilityPack;

/// <summary>
/// 元素指纹的生成与相似度打分（纯函数，便于单测）.
/// </summary>
public static class ElementFingerprintMatcher
{
    /// <summary>
    /// 文本前缀保留长度.
    /// </summary>
    private const int TextPrefixLength = 120;

    /// <summary>
    /// 祖先链保留层数.
    /// </summary>
    private const int AncestorDepth = 4;

    /// <summary>
    /// 自愈命中允许的文本长度放大倍数；超过就认为捞错了节点.
    /// </summary>
    private const double MaxTextLengthRatio = 4d;

    /// <summary>
    /// 自愈命中允许的文本长度缩小倍数.
    /// </summary>
    private const double MinTextLengthRatio = 0.25d;

    /// <summary>
    /// 从节点生成指纹.
    /// </summary>
    /// <param name="node">命中的节点.</param>
    /// <param name="host">站点 Host.</param>
    /// <param name="rule">规则名.</param>
    /// <returns>指纹.</returns>
    public static SelectorFingerprint Create(HtmlNode node, string host, string rule)
    {
        ArgumentNullException.ThrowIfNull(node);

        var ancestors = new List<string>();
        var current = node.ParentNode;
        while (current != null && current.NodeType == HtmlNodeType.Element && ancestors.Count < AncestorDepth)
        {
            ancestors.Add(current.Name.ToLowerInvariant());
            current = current.ParentNode;
        }

        ancestors.Reverse();

        return new SelectorFingerprint
        {
            Host = host ?? string.Empty,
            Rule = rule ?? string.Empty,
            Tag = node.Name.ToLowerInvariant(),
            Id = string.IsNullOrWhiteSpace(node.Id) ? null : node.Id.Trim(),
            ClassTokens = SplitTokens(node.GetAttributeValue("class", string.Empty)),
            AncestorTags = ancestors,
            SiblingIndex = GetSiblingIndex(node),
            TextPrefix = NormalizeText(node.InnerText, TextPrefixLength),
            LastGoodXPath = node.XPath ?? string.Empty,
            UpdatedAt = DateTime.UtcNow,
        };
    }

    /// <summary>
    /// 计算候选节点与指纹的相似度.
    /// </summary>
    /// <param name="fingerprint">历史指纹.</param>
    /// <param name="node">候选节点.</param>
    /// <returns>0~1 的得分.</returns>
    public static double Score(SelectorFingerprint fingerprint, HtmlNode node)
    {
        ArgumentNullException.ThrowIfNull(fingerprint);
        ArgumentNullException.ThrowIfNull(node);

        var score = 0d;

        // 标签不同基本不是同一个东西，直接判 0，避免"最像的那个"其实是别处的按钮
        if (!string.Equals(fingerprint.Tag, node.Name, StringComparison.OrdinalIgnoreCase))
        {
            return 0d;
        }

        score += 0.4;

        var nodeId = string.IsNullOrWhiteSpace(node.Id) ? null : node.Id.Trim();
        if (fingerprint.Id != null && nodeId != null)
        {
            if (string.Equals(fingerprint.Id, nodeId, StringComparison.Ordinal))
            {
                score += 0.2;
            }
        }
        else if (fingerprint.Id == null && nodeId == null)
        {
            // 两边都没有 id 属于"一致"，给一半分，不能和"有 id 但不匹配"同分
            score += 0.1;
        }

        var nodeClasses = SplitTokens(node.GetAttributeValue("class", string.Empty));
        score += 0.2 * ClassSimilarity(fingerprint.ClassTokens, nodeClasses);

        score += 0.1 * AncestorSimilarity(fingerprint.AncestorTags, CollectAncestors(node));

        var indexDiff = Math.Abs(fingerprint.SiblingIndex - GetSiblingIndex(node));
        score += 0.05 * (1 - (Math.Min(indexDiff, 10) / 10d));

        score += 0.15 * TextSimilarity(fingerprint.TextPrefix, NormalizeText(node.InnerText, TextPrefixLength));

        return Math.Round(Math.Min(score, 1d), 4);
    }

    /// <summary>
    /// 判断"自愈命中"的节点是否可信：结构像、但文本形态完全不像时，多半是捞到了旁边的节点.
    /// </summary>
    /// <param name="fingerprint">历史指纹（含上次成功的文本前缀）.</param>
    /// <param name="node">自愈命中的候选节点.</param>
    /// <param name="reason">不可信的原因，可信时为空串.</param>
    /// <returns>true 表示可信.</returns>
    /// <remarks>
    /// <para>
    /// 实测过的坑：规则 <c>.price</c> 在改版后没命中，指纹按结构相似度把旁边的
    /// <c>&lt;div class="label"&gt;价格区…&lt;/div&gt;</c> 认成了同一个元素，
    /// 结果是"命中率 100%、取到的却不是价格"，比直接 miss 更危险——数据错得无声无息。
    /// </para>
    /// <para>
    /// 只比三件粗粒度的事，不做内容理解：① 候选是否有文本；② 历史样本里有数字而候选没有；
    /// ③ 文本长度是不是放大/缩到 4 倍以外。历史指纹没存文本（早期版本）时一律放行，
    /// 不能让升级把老指纹全部判死。
    /// </para>
    /// </remarks>
    public static bool IsTextPlausible(SelectorFingerprint fingerprint, HtmlNode node, out string reason)
    {
        ArgumentNullException.ThrowIfNull(fingerprint);
        ArgumentNullException.ThrowIfNull(node);

        reason = string.Empty;

        // 保留长度上限 120，历史样本本身是被截断的：比值判断只在同一量级内有效
        var expected = NormalizeText(fingerprint.TextPrefix, TextPrefixLength);
        if (expected.Length == 0)
        {
            return true;
        }

        var actual = NormalizeText(node.InnerText, TextPrefixLength);
        if (actual.Length == 0)
        {
            reason = "候选节点没有文本";
            return false;
        }

        var expectedDigits = CountDigits(expected);
        var actualDigits = CountDigits(actual);
        if (expectedDigits > 0 && actualDigits == 0)
        {
            reason = $"历史样本含 {expectedDigits} 个数字，候选一个都没有";
            return false;
        }

        var ratio = (double)actual.Length / expected.Length;
        if (ratio > MaxTextLengthRatio || ratio < MinTextLengthRatio)
        {
            reason = $"文本长度从 {expected.Length} 变成 {actual.Length}（{ratio:F1} 倍）";
            return false;
        }

        return true;
    }

    /// <summary>
    /// 归一化文本：折叠空白并截断.
    /// </summary>
    /// <param name="text">原始文本.</param>
    /// <param name="maxLength">最大长度.</param>
    /// <returns>归一化文本.</returns>
    public static string NormalizeText(string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(text.Length);
        var lastWasSpace = false;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!lastWasSpace && builder.Length > 0)
                {
                    builder.Append(' ');
                }

                lastWasSpace = true;
                continue;
            }

            builder.Append(ch);
            lastWasSpace = false;
        }

        var normalized = builder.ToString().Trim();
        return normalized.Length <= maxLength ? normalized : normalized[..maxLength];
    }

    private static int CountDigits(string value)
    {
        var count = 0;
        foreach (var ch in value)
        {
            if (char.IsDigit(ch))
            {
                count++;
            }
        }

        return count;
    }

    private static List<string> CollectAncestors(HtmlNode node)
    {
        var ancestors = new List<string>();
        var current = node.ParentNode;
        while (current != null && current.NodeType == HtmlNodeType.Element && ancestors.Count < AncestorDepth)
        {
            ancestors.Add(current.Name.ToLowerInvariant());
            current = current.ParentNode;
        }

        ancestors.Reverse();
        return ancestors;
    }

    private static int GetSiblingIndex(HtmlNode node)
    {
        if (node.ParentNode == null)
        {
            return 0;
        }

        var index = 0;
        foreach (var sibling in node.ParentNode.ChildNodes)
        {
            if (ReferenceEquals(sibling, node))
            {
                return index;
            }

            if (sibling.NodeType == HtmlNodeType.Element)
            {
                index++;
            }
        }

        return index;
    }

    private static List<string> SplitTokens(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return [];
        }

        return value
            .Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(token => token.Trim().ToLowerInvariant())
            .Where(token => token.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    private static double ClassSimilarity(List<string> left, List<string> right)
    {
        if (left.Count == 0 && right.Count == 0)
        {
            return 1d;
        }

        if (left.Count == 0 || right.Count == 0)
        {
            return 0d;
        }

        // 站点改版常见做法是给 class 加版本后缀（price → price-v2 / price_new），
        // 纯 Jaccard 会判 0，这里额外接受"前缀包含"的弱匹配
        var matched = 0;
        foreach (var token in left)
        {
            if (right.Any(candidate => IsTokenMatch(token, candidate)))
            {
                matched++;
            }
        }

        return Math.Max(Jaccard(left, right), (double)matched / Math.Max(left.Count, right.Count));
    }

    private static bool IsTokenMatch(string left, string right)
    {
        if (string.Equals(left, right, StringComparison.Ordinal))
        {
            return true;
        }

        const int MinPrefix = 3;
        if (left.Length < MinPrefix || right.Length < MinPrefix)
        {
            return false;
        }

        return left.StartsWith(right, StringComparison.Ordinal) || right.StartsWith(left, StringComparison.Ordinal);
    }

    private static double Jaccard(List<string> left, List<string> right)
    {
        if (left.Count == 0 && right.Count == 0)
        {
            return 1d;
        }

        var intersection = left.Intersect(right, StringComparer.Ordinal).Count();
        var union = left.Union(right, StringComparer.Ordinal).Count();
        return union == 0 ? 1d : (double)intersection / union;
    }

    private static double AncestorSimilarity(List<string> left, List<string> right)
    {
        if (left.Count == 0 || right.Count == 0)
        {
            return 0d;
        }

        // 按集合比而不是逐层对齐：改版最常见的是多套一层 div，
        // 逐层比会直接把分数打穿，集合比只看"是不是同一片结构里"
        var leftSet = new HashSet<string>(left, StringComparer.Ordinal);
        var rightSet = new HashSet<string>(right, StringComparer.Ordinal);
        var union = new HashSet<string>(leftSet, StringComparer.Ordinal);
        union.UnionWith(rightSet);

        return union.Count == 0 ? 0d : (double)leftSet.Intersect(rightSet, StringComparer.Ordinal).Count() / union.Count;
    }

    private static double TextSimilarity(string left, string right)
    {
        if (left.Length == 0 || right.Length == 0)
        {
            return 0d;
        }

        if (string.Equals(left, right, StringComparison.Ordinal))
        {
            return 1d;
        }

        // 字符二元组 Dice 系数：改一两个字（价格、日期）仍然高度相似
        var leftBigrams = Bigrams(left);
        var rightBigrams = Bigrams(right);
        if (leftBigrams.Count == 0 || rightBigrams.Count == 0)
        {
            return 0d;
        }

        var overlap = leftBigrams.Intersect(rightBigrams, StringComparer.Ordinal).Count();
        return 2d * overlap / (leftBigrams.Count + rightBigrams.Count);
    }

    private static HashSet<string> Bigrams(string value)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < value.Length - 1; i++)
        {
            set.Add(value.Substring(i, 2));
        }

        return set;
    }
}