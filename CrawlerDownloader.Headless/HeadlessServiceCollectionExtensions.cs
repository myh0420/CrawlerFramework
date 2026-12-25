// CrawlerDownloader.Headless/HeadlessServiceCollectionExtensions.cs
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CrawlerFramework.CrawlerDownloader.Headless;

/// <summary>
/// 无头浏览器兜底的容器注册扩展。
/// </summary>
public static class HeadlessServiceCollectionExtensions
{
    /// <summary>
    /// 把容器中已注册的下载器包一层"直连优先、浏览器兜底"。
    /// </summary>
    /// <param name="services">服务集合。</param>
    /// <param name="configure">无头浏览器配置。</param>
    /// <returns>服务集合，便于链式调用。</returns>
    /// <remarks>
    /// <para>必须在 <c>AddCrawlerDownloader()</c> 之后调用，否则找不到可包装的下载器。</para>
    /// <para>该扩展替换现有的 <see cref="IDownloader"/> 注册，而不是追加一个：引擎只取一个下载器实例。</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">容器中不存在 <see cref="IDownloader"/> 注册。</exception>
    public static IServiceCollection AddHeadlessFallback(
        this IServiceCollection services,
        Action<HeadlessOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var descriptor = services.LastOrDefault(d => d.ServiceType == typeof(IDownloader))
            ?? throw new InvalidOperationException(
                "未找到 IDownloader 注册，请先调用 AddCrawlerDownloader() 再调用 AddHeadlessFallback()。");

        var primaryFactory = ToFactory(descriptor);
        services.Remove(descriptor);

        var options = new HeadlessOptions();
        configure?.Invoke(options);

        services.AddSingleton(options);
        services.AddSingleton<HeadlessDownloader>(provider => new HeadlessDownloader(
            provider.GetService<ILogger<HeadlessDownloader>>(),
            provider.GetRequiredService<HeadlessOptions>()));

        services.AddSingleton<IDownloader>(provider =>
        {
            var decorated = new HeadlessFallbackDownloader(
                primaryFactory(provider),
                provider.GetRequiredService<HeadlessDownloader>(),
                provider.GetService<ILogger<HeadlessFallbackDownloader>>())
            {
                FallbackTimeout = options.FallbackTimeout,
                QuarantineThreshold = options.FallbackQuarantineThreshold,
                QuarantineDuration = options.FallbackQuarantineDuration,
                MinVisibleTextLength = options.MinVisibleTextLength,
                MinVisibleTextLengthByDomain = options.MinVisibleTextLengthByDomain,

                // 没注册诊断时保持 null：兜底只打日志、不聚合，不因为少注册一个服务就崩
                Diagnostics = provider.GetService<CrawlerFramework.CrawlerEntity.Diagnostics.ShellPageDiagnostics>(),
            };

            return decorated;
        });

        return services;
    }

    /// <summary>
    /// 把服务描述符统一转换成工厂，兼容实例、类型与工厂三种注册方式。
    /// </summary>
    /// <param name="descriptor">原下载器描述符。</param>
    /// <returns>可延迟求值的工厂。</returns>
    private static Func<IServiceProvider, IDownloader> ToFactory(ServiceDescriptor descriptor)
    {
        if (descriptor.ImplementationInstance is IDownloader instance)
        {
            return _ => instance;
        }

        if (descriptor.ImplementationFactory != null)
        {
            return provider => (IDownloader)descriptor.ImplementationFactory(provider);
        }

        var implementationType = descriptor.ImplementationType
            ?? throw new InvalidOperationException("无法解析 IDownloader 的注册类型。");

        return provider => (IDownloader)ActivatorUtilities.CreateInstance(provider, implementationType);
    }
}