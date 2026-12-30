// CrawlerCore/Extractors/CssSelectorTranslator.cs

namespace CrawlerFramework.CrawlerCore.Extractors;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

/// <summary>
/// 把常用 CSS 选择器翻译成 XPath 1.0：让配置里可以直接粘浏览器 F12 复制出来的选择器.
/// </summary>
/// <remarks>
/// <para>
/// HtmlAgilityPack 只认 XPath，而用户手上方便拿到的是 CSS（F12 → Copy selector）。
/// 这里实现一个够用的子集，不引第三方库：标签、<c>*</c>、<c>#id</c>、<c>.class</c>、
/// 属性（存在、<c>=</c>、<c>~=</c>、<c>^=</c>、<c>$=</c>、<c>*=</c>、<c>|=</c>）、
/// 后代（空格）、子代（<c>&gt;</c>）、相邻兄弟（<c>+</c>）、一般兄弟（<c>~</c>）、逗号分组、
/// <c>:first-child</c>、<c>:last-child</c>、<c>:only-child</c>、<c>:nth-child(n|odd|even)</c>、
/// <c>:first-of-type</c>、<c>:last-of-type</c>、<c>:not(简单选择器)</c>。
/// </para>
/// <para>
/// 不支持 <c>:has</c>、<c>:contains</c>、<c>:nth-of-type(an+b)</c> 这类，遇到时返回明确的错误文本，
/// 而不是硬造一条错 XPath——静默给错结果比报错更难查。
/// 标签名统一按小写匹配（HtmlAgilityPack 解析 HTML 时节点名就是小写）。
/// </para>
/// </remarks>
public static class CssSelectorTranslator
{
    /// <summary>
    /// 尝试把 CSS 选择器翻译成 XPath.
    /// </summary>
    /// <param name="css">CSS 选择器，可含逗号分组.</param>
    /// <param name="xpath">成功时为翻译结果（多个分组用 <c>|</c> 连接），失败时为空串.</param>
    /// <param name="error">失败原因，成功时为 null.</param>
    /// <returns>true 表示翻译成功.</returns>
    public static bool TryTranslate(string? css, out string xpath, out string? error)
    {
        xpath = string.Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(css))
        {
            error = "选择器为空";
            return false;
        }

        try
        {
            var groups = SplitGroups(css);
            if (groups.Count == 0)
            {
                error = "选择器为空";
                return false;
            }

            xpath = string.Join(" | ", groups.Select(TranslateGroup));
            return true;
        }
        catch (FormatException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 按顶层逗号切分组（属性、伪类括号里的逗号不算分隔符）.
    /// </summary>
    /// <param name="css">CSS 选择器.</param>
    /// <returns>分组列表.</returns>
    private static List<string> SplitGroups(string css)
    {
        var groups = new List<string>();
        var depth = 0;
        var start = 0;

        for (var i = 0; i < css.Length; i++)
        {
            var ch = css[i];
            if (ch is '[' or '(')
            {
                depth++;
            }
            else if (ch is ']' or ')')
            {
                depth--;
                if (depth < 0)
                {
                    throw new FormatException($"选择器括号不匹配：{css}");
                }
            }
            else if (ch == ',' && depth == 0)
            {
                var piece = css.Substring(start, i - start).Trim();
                if (piece.Length == 0)
                {
                    throw new FormatException($"选择器里有空的逗号分组：{css}");
                }

                groups.Add(piece);
                start = i + 1;
            }
        }

        if (depth != 0)
        {
            throw new FormatException($"选择器括号没闭合：{css}");
        }

        var tail = css.Substring(start).Trim();
        if (tail.Length == 0)
        {
            throw new FormatException($"选择器里有空的逗号分组：{css}");
        }

        groups.Add(tail);
        return groups;
    }

    /// <summary>
    /// 翻译单个复杂选择器（可能含组合符）.
    /// </summary>
    /// <param name="group">单个分组.</param>
    /// <returns>XPath 片段.</returns>
    private static string TranslateGroup(string group)
    {
        var compounds = new List<string>();
        var joins = new List<char>();
        var buffer = new StringBuilder();
        var join = '\0';
        var depth = 0;

        void Flush()
        {
            if (buffer.Length == 0)
            {
                return;
            }

            compounds.Add(buffer.ToString());
            joins.Add(join);
            buffer.Clear();
            join = ' ';
        }

        foreach (var ch in group)
        {
            if (depth > 0)
            {
                buffer.Append(ch);
                if (ch is ']' or ')')
                {
                    depth--;
                }

                continue;
            }

            switch (ch)
            {
                case '[':
                case '(':
                    depth++;
                    buffer.Append(ch);
                    break;

                case ' ':
                case '\t':
                case '\r':
                case '\n':
                    if (buffer.Length > 0)
                    {
                        Flush();
                    }
                    else if (join == '\0')
                    {
                        join = ' ';
                    }

                    break;

                case '>':
                case '+':
                case '~':
                    Flush();
                    join = ch;
                    break;

                default:
                    buffer.Append(ch);
                    break;
            }
        }

        if (depth != 0)
        {
            throw new FormatException($"选择器括号没闭合：{group}");
        }

        Flush();

        if (compounds.Count == 0)
        {
            throw new FormatException($"选择器里没有可识别的部分：{group}");
        }

        if (joins[0] != '\0')
        {
            throw new FormatException($"选择器不能以组合符（> + ~）开头：{group}");
        }

        var xpath = new StringBuilder();
        for (var i = 0; i < compounds.Count; i++)
        {
            var (tag, predicates) = ParseCompound(compounds[i]);
            var preds = string.Concat(predicates.Select(p => "[" + p + "]"));

            if (i == 0)
            {
                xpath.Append(".//").Append(tag).Append(preds);
                continue;
            }

            switch (joins[i])
            {
                case ' ':
                    xpath.Append("//").Append(tag).Append(preds);
                    break;

                case '>':
                    xpath.Append('/').Append(tag).Append(preds);
                    break;

                case '+':
                    // CSS 的 + 是"紧邻的下一个元素兄弟"
                    xpath.Append("/following-sibling::").Append(tag).Append("[1]").Append(preds);
                    break;

                case '~':
                    xpath.Append("/following-sibling::").Append(tag).Append(preds);
                    break;

                default:
                    throw new FormatException($"无法识别的组合符：{joins[i]}");
            }
        }

        return xpath.ToString();
    }

    /// <summary>
    /// 解析一个复合选择器（无组合符），拆成节点测试 + 一组谓词表达式.
    /// </summary>
    /// <param name="compound">复合选择器.</param>
    /// <returns>节点测试（<c>*</c> 或小写标签名）与不含方括号的谓词表达式.</returns>
    private static (string Tag, List<string> Predicates) ParseCompound(string compound)
    {
        var predicates = new List<string>();
        var index = 0;
        var tag = ParseTagName(compound, ref index);

        while (index < compound.Length)
        {
            var ch = compound[index];
            switch (ch)
            {
                case '#':
                    index++;
                    predicates.Add("@id=" + Quote(ParseIdentifier(compound, ref index, "id")));
                    break;

                case '.':
                    index++;
                    predicates.Add(ClassPredicate(ParseIdentifier(compound, ref index, "class")));
                    break;

                case '[':
                    index++;
                    predicates.Add(ParseAttributePredicate(compound, ref index));
                    break;

                case ':':
                    index++;
                    predicates.Add(ParsePseudoPredicate(compound, ref index, tag));
                    break;

                default:
                    throw new FormatException($"无法解析的选择器片段：{compound}（第 {index + 1} 个字符）");
            }
        }

        return (tag, predicates);
    }

    /// <summary>
    /// 读节点测试：标签名、<c>*</c> 或省略（等价 <c>*</c>）.
    /// </summary>
    /// <param name="compound">复合选择器.</param>
    /// <param name="index">读取位置.</param>
    /// <returns>小写标签名或 <c>*</c>.</returns>
    private static string ParseTagName(string compound, ref int index)
    {
        if (index < compound.Length && compound[index] == '*')
        {
            index++;
            return "*";
        }

        var start = index;
        while (index < compound.Length && IsNameChar(compound[index]))
        {
            index++;
        }

        if (index == start)
        {
            // 省略标签（.a / #b / [x]）等价于 *
            return "*";
        }

        return compound.Substring(start, index - start).ToLowerInvariant();
    }

    /// <summary>
    /// 读标识符（class 名、id），到不是名字字符为止.
    /// </summary>
    /// <param name="compound">复合选择器.</param>
    /// <param name="index">读取位置.</param>
    /// <param name="what">用于报错的名称.</param>
    /// <returns>标识符.</returns>
    private static string ParseIdentifier(string compound, ref int index, string what)
    {
        var start = index;
        while (index < compound.Length && IsNameChar(compound[index]))
        {
            index++;
        }

        if (index == start)
        {
            throw new FormatException($"{what} 名为空：{compound}");
        }

        return compound.Substring(start, index - start);
    }

    /// <summary>
    /// 是否名字字符（字母、数字、下划线、连字符）.
    /// </summary>
    /// <param name="ch">字符.</param>
    /// <returns>是否允许.</returns>
    private static bool IsNameChar(char ch)
        => char.IsLetterOrDigit(ch) || ch == '_' || ch == '-';

    /// <summary>
    /// 解析属性选择器，<paramref name="index"/> 指向 <c>[</c> 之后.
    /// </summary>
    /// <param name="compound">复合选择器.</param>
    /// <param name="index">读取位置.</param>
    /// <returns>谓词表达式（不含方括号）.</returns>
    private static string ParseAttributePredicate(string compound, ref int index)
    {
        var start = index;
        while (index < compound.Length && "=~^$*|]".IndexOf(compound[index]) < 0)
        {
            index++;
        }

        var name = compound.Substring(start, index - start).Trim();
        if (name.Length == 0)
        {
            throw new FormatException($"属性选择器里缺少属性名：{compound}");
        }

        if (index >= compound.Length)
        {
            throw new FormatException($"属性选择器没闭合：{compound}");
        }

        if (compound[index] == ']')
        {
            index++;
            return "@" + name;
        }

        var opChar = compound[index];
        string op;
        if (opChar == '=')
        {
            op = "=";
            index++;
        }
        else if (index + 1 < compound.Length && compound[index + 1] == '=')
        {
            op = opChar + "=";
            index += 2;
        }
        else
        {
            throw new FormatException($"看不懂的属性运算符：{compound}（第 {index + 1} 个字符）");
        }

        while (index < compound.Length && char.IsWhiteSpace(compound[index]))
        {
            index++;
        }

        var value = ReadAttributeValue(compound, ref index);

        while (index < compound.Length && char.IsWhiteSpace(compound[index]))
        {
            index++;
        }

        if (index >= compound.Length || compound[index] != ']')
        {
            throw new FormatException($"属性选择器没闭合：{compound}");
        }

        index++;
        var quoted = Quote(value);

        return op switch
        {
            "=" => $"@{name}={quoted}",
            "~=" => $"contains(concat(' ', normalize-space(@{name}), ' '), {Quote(" " + value + " ")})",
            "^=" => $"starts-with(@{name}, {quoted})",
            "$=" => $"substring(@{name}, string-length(@{name}) - string-length({quoted}) + 1) = {quoted}",
            "*=" => $"contains(@{name}, {quoted})",
            "|=" => $"@{name}={quoted} or starts-with(@{name}, {Quote(value + "-")})",
            _ => throw new FormatException($"不支持的属性运算符：{op}"),
        };
    }

    /// <summary>
    /// 读属性值：支持单/双引号包裹，也支持不带引号的裸值.
    /// </summary>
    /// <param name="compound">复合选择器.</param>
    /// <param name="index">读取位置.</param>
    /// <returns>属性值.</returns>
    private static string ReadAttributeValue(string compound, ref int index)
    {
        if (index >= compound.Length)
        {
            throw new FormatException($"属性选择器缺值：{compound}");
        }

        var quote = compound[index];
        if (quote is '"' or '\'')
        {
            index++;
            var start = index;
            while (index < compound.Length && compound[index] != quote)
            {
                index++;
            }

            if (index >= compound.Length)
            {
                throw new FormatException($"属性值引号没闭合：{compound}");
            }

            var quotedValue = compound.Substring(start, index - start);
            index++;
            return quotedValue;
        }

        var rawStart = index;
        while (index < compound.Length && compound[index] != ']' && !char.IsWhiteSpace(compound[index]))
        {
            index++;
        }

        return compound.Substring(rawStart, index - rawStart);
    }

    /// <summary>
    /// 解析伪类.
    /// </summary>
    /// <param name="compound">复合选择器.</param>
    /// <param name="index">读取位置（<c>:</c> 之后）.</param>
    /// <param name="tag">当前复合选择器的节点测试，供 of-type 系列使用.</param>
    /// <returns>谓词表达式（不含方括号）.</returns>
    private static string ParsePseudoPredicate(string compound, ref int index, string tag)
    {
        var name = ParseIdentifier(compound, ref index, "伪类").ToLowerInvariant();
        string? argument = null;

        if (index < compound.Length && compound[index] == '(')
        {
            var depth = 0;
            var start = ++index;
            while (index < compound.Length)
            {
                if (compound[index] == '(')
                {
                    depth++;
                }
                else if (compound[index] == ')')
                {
                    if (depth == 0)
                    {
                        break;
                    }

                    depth--;
                }

                index++;
            }

            if (index >= compound.Length)
            {
                throw new FormatException($"伪类括号没闭合：{compound}");
            }

            argument = compound.Substring(start, index - start).Trim();
            index++;
        }

        return name switch
        {
            "first-child" => "not(preceding-sibling::*)",
            "last-child" => "not(following-sibling::*)",
            "only-child" => "not(preceding-sibling::*) and not(following-sibling::*)",
            "nth-child" => NthChildPredicate(argument, compound),
            "first-of-type" => OfTypePredicate(tag, preceding: true, compound),
            "last-of-type" => OfTypePredicate(tag, preceding: false, compound),
            "not" => NotPredicate(argument, compound),
            _ => throw new FormatException($"暂不支持的伪类：:{name}{(argument == null ? string.Empty : "(…)")}（{compound}）"),
        };
    }

    /// <summary>
    /// <c>:nth-child()</c> 的翻译；只支持具体序号与 odd/even.
    /// </summary>
    /// <param name="argument">括号内参数.</param>
    /// <param name="compound">复合选择器（报错用）.</param>
    /// <returns>谓词表达式.</returns>
    private static string NthChildPredicate(string? argument, string compound)
    {
        if (string.IsNullOrWhiteSpace(argument))
        {
            throw new FormatException($":nth-child 缺参数：{compound}");
        }

        var value = argument.Trim().ToLowerInvariant();
        if (value == "odd")
        {
            // 第 1、3、5… 个孩子 → 前面有 0、2、4… 个兄弟
            return "count(preceding-sibling::*) mod 2 = 0";
        }

        if (value == "even")
        {
            return "count(preceding-sibling::*) mod 2 = 1";
        }

        if (!int.TryParse(value, out var nth) || nth <= 0)
        {
            throw new FormatException($":nth-child 只支持具体序号和 odd/even，不支持 {argument}：{compound}");
        }

        return $"count(preceding-sibling::*) = {nth - 1}";
    }

    /// <summary>
    /// <c>:first-of-type</c> / <c>:last-of-type</c> 的翻译；未指定标签时无法判断"同类型"，直接报错.
    /// </summary>
    /// <param name="tag">节点测试.</param>
    /// <param name="preceding">true 表示 first-of-type.</param>
    /// <param name="compound">复合选择器（报错用）.</param>
    /// <returns>谓词表达式.</returns>
    private static string OfTypePredicate(string tag, bool preceding, string compound)
    {
        if (tag == "*")
        {
            throw new FormatException($"{(preceding ? ":first-of-type" : ":last-of-type")} 必须在标签后使用（如 li:first-of-type）：{compound}");
        }

        return preceding ? $"not(preceding-sibling::{tag})" : $"not(following-sibling::{tag})";
    }

    /// <summary>
    /// <c>:not()</c> 的翻译；只接受简单选择器（标签、类、id、属性）.
    /// </summary>
    /// <param name="argument">括号内参数.</param>
    /// <param name="compound">复合选择器（报错用）.</param>
    /// <returns>谓词表达式.</returns>
    private static string NotPredicate(string? argument, string compound)
    {
        if (string.IsNullOrWhiteSpace(argument))
        {
            throw new FormatException($":not 缺参数：{compound}");
        }

        if (argument.IndexOfAny([' ', '>', '+', '~', ',']) >= 0)
        {
            throw new FormatException($":not 只支持简单选择器（标签/类/id/属性）：{compound}");
        }

        var (tag, predicates) = ParseCompound(argument);
        var parts = new List<string>();
        if (tag != "*")
        {
            parts.Add($"not(self::{tag})");
        }

        parts.AddRange(predicates.Select(p => $"not({p})"));

        if (parts.Count == 0)
        {
            throw new FormatException($":not 里没有有效条件：{compound}");
        }

        return string.Join(" and ", parts);
    }

    /// <summary>
    /// class 谓词：按空格分段后整词匹配，避免 <c>.btn</c> 命中 <c>btn-primary</c>.
    /// </summary>
    /// <param name="className">类名.</param>
    /// <returns>谓词表达式.</returns>
    private static string ClassPredicate(string className)
        => $"contains(concat(' ', normalize-space(@class), ' '), {Quote(" " + className + " ")})";

    /// <summary>
    /// 生成 XPath 字符串字面量；值里同时含单双引号时用 concat 拼.
    /// </summary>
    /// <param name="value">值.</param>
    /// <returns>XPath 字面量.</returns>
    private static string Quote(string value)
    {
        if (value.IndexOf('\'') < 0)
        {
            return "'" + value + "'";
        }

        if (value.IndexOf('"') < 0)
        {
            return "\"" + value + "\"";
        }

        var pieces = value.Split('\'');
        var sb = new StringBuilder("concat(");
        for (var i = 0; i < pieces.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(", \"'\", ");
            }

            sb.Append('\'').Append(pieces[i]).Append('\'');
        }

        return sb.Append(')').ToString();
    }
}
