// <copyright file="AssemblyInfo.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

using System.Runtime.CompilerServices;

// 重定向的"降级判据"是纯函数，抽成 internal 让单测直接钉住：
// 真实 https 站点的降级重定向在本地假站上造不出来（起 TLS 服务要证书，下载器不接外部信任链）。
[assembly: InternalsVisibleTo("CrawlerCore.Tests")]
