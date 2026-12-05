// <copyright file="HtmlTextCollector.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Extractors;

using System;
using System.Collections.Generic;
using System.Text;
using HtmlAgilityPack;

/// <summary>
/// 直接从 DOM 收集可见文本，跳过脚本、样式等不可见节点.
/// </summary>
/// <remarks>
/// 原实现为了去掉 script/style，会先把整棵 DOM 序列化成 HTML 再重新 LoadHtml 一遍，
/// 单页要多付一次完整的解析成本。这里改成一次遍历：不复制、不重解析、不改动原文档。
/// </remarks>
public static class HtmlTextCollector
{
    /// <summary>
    /// 不参与文本统计的标签.
    /// </summary>
    private static readonly HashSet<string> SkippedTags = new (StringComparer.OrdinalIgnoreCase)
    {
        "script",
        "style",
        "noscript",
        "iframe",
        "svg",
        "template",
    };

    /// <summary>
    /// 收集节点下的可见文本（跳过 script/style 等），词间以空格分隔.
    /// </summary>
    /// <param name="root">起始节点.</param>
    /// <returns>未经空白归一化的文本.</returns>
    public static string Collect(HtmlNode? root)
    {
        if (root == null)
        {
            return string.Empty;
        }

        var builder = new StringBuilder(Math.Min(root.InnerText.Length, 64 * 1024));
        Append(root, builder);
        return builder.ToString();
    }

    /// <summary>
    /// 判断节点是否位于被跳过的标签内部.
    /// </summary>
    /// <param name="node">节点.</param>
    /// <returns>位于 script/style 等内部时为 true.</returns>
    public static bool IsInsideSkippedTag(HtmlNode node)
    {
        for (var current = node; current != null; current = current.ParentNode)
        {
            if (current.NodeType == HtmlNodeType.Element && SkippedTags.Contains(current.Name))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 递归追加文本.
    /// </summary>
    /// <param name="node">当前节点.</param>
    /// <param name="builder">目标缓冲.</param>
    private static void Append(HtmlNode node, StringBuilder builder)
    {
        if (node.NodeType == HtmlNodeType.Element && SkippedTags.Contains(node.Name))
        {
            return;
        }

        if (node.NodeType == HtmlNodeType.Text)
        {
            builder.Append(node.InnerText);
            return;
        }

        foreach (var child in node.ChildNodes)
        {
            Append(child, builder);
            builder.Append(' ');
        }
    }
}