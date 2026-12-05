// <copyright file="RollingFileLoggerProvider.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Logging;

using CrawlerFramework.CrawlerEntity.Configuration;
using Microsoft.Extensions.Logging;

/// <summary>
/// 滚动文件日志配置.
/// </summary>
public sealed class RollingFileLoggerOptions
{
    /// <summary>
    /// Gets or sets 日志目录.
    /// </summary>
    public string Directory { get; set; } = Path.Combine(CrawlerDefaults.DataDirectory, "logs");

    /// <summary>
    /// Gets or sets 文件名前缀，实际文件为 <c>{前缀}.log</c>，滚动后为 <c>{前缀}.1.log</c> …….
    /// </summary>
    public string FileNamePrefix { get; set; } = "crawler";

    /// <summary>
    /// Gets or sets 单个文件最大字节数，超过后滚动.
    /// </summary>
    public long MaxFileBytes { get; set; } = 10 * 1024 * 1024;

    /// <summary>
    /// Gets or sets 保留的历史文件个数（不含当前文件）.
    /// </summary>
    public int RetentionFiles { get; set; } = 5;

    /// <summary>
    /// Gets or sets 最低记录级别.
    /// </summary>
    public LogLevel MinimumLevel { get; set; } = LogLevel.Information;
}

/// <summary>
/// 简单滚动文件日志提供程序：按大小滚动，保留固定份数，线程安全.
/// </summary>
/// <remarks>
/// 不引第三方日志包：控制台运行的服务没有滚动文件时，日志只能靠外部重定向，
/// 出问题重启一次就丢；这里用 BCL 实现最小可用的落盘能力。
/// </remarks>
public sealed class RollingFileLoggerProvider : ILoggerProvider
{
    private readonly RollingFileLoggerOptions options;
    private readonly object writeLock = new();

    private StreamWriter? writer;
    private long writtenBytes;
    private bool disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="RollingFileLoggerProvider"/> class.
    /// </summary>
    /// <param name="options">滚动配置.</param>
    public RollingFileLoggerProvider(RollingFileLoggerOptions options)
    {
        this.options = options ?? throw new ArgumentNullException(nameof(options));

        if (string.IsNullOrWhiteSpace(this.options.Directory))
        {
            throw new ArgumentException("日志目录不能为空", nameof(options));
        }

        System.IO.Directory.CreateDirectory(this.options.Directory);
        this.OpenWriter();
    }

    /// <summary>
    /// Gets 当前日志文件路径.
    /// </summary>
    public string CurrentFilePath => Path.Combine(this.options.Directory, $"{this.options.FileNamePrefix}.log");

    /// <inheritdoc/>
    public ILogger CreateLogger(string categoryName)
    {
        return new FileLogger(this, categoryName);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (this.writeLock)
        {
            if (this.disposed)
            {
                return;
            }

            this.disposed = true;
            this.writer?.Flush();
            this.writer?.Dispose();
            this.writer = null;
        }
    }

    /// <summary>
    /// 写入一行日志，必要时先滚动.
    /// </summary>
    /// <param name="line">已格式化的一行.</param>
    internal void WriteLine(string line)
    {
        var bytes = System.Text.Encoding.UTF8.GetByteCount(line) + Environment.NewLine.Length;

        lock (this.writeLock)
        {
            if (this.disposed)
            {
                return;
            }

            if (this.writtenBytes + bytes > this.options.MaxFileBytes && this.writtenBytes > 0)
            {
                this.Rotate();
            }

            this.writer?.WriteLine(line);
            this.writer?.Flush();
            this.writtenBytes += bytes;
        }
    }

    /// <summary>
    /// 打开当前日志文件.
    /// </summary>
    private void OpenWriter()
    {
        // FileShare.ReadWrite：运行中要能 tail / 复制日志，独占会把排障手段一起锁死
        var stream = new FileStream(this.CurrentFilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        this.writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false));
        this.writtenBytes = stream.Length;
    }

    /// <summary>
    /// 滚动日志文件：crawler.log → crawler.1.log → ……，超出保留份数的直接删除.
    /// </summary>
    private void Rotate()
    {
        this.writer?.Flush();
        this.writer?.Dispose();
        this.writer = null;

        var retention = Math.Max(1, this.options.RetentionFiles);
        var prefix = Path.Combine(this.options.Directory, this.options.FileNamePrefix);

        // 先删最老的一份，再逐个后移，避免覆盖
        var oldest = $"{prefix}.{retention}.log";
        if (File.Exists(oldest))
        {
            File.Delete(oldest);
        }

        for (var i = retention - 1; i >= 1; i--)
        {
            var from = $"{prefix}.{i}.log";
            if (File.Exists(from))
            {
                File.Move(from, $"{prefix}.{i + 1}.log", overwrite: true);
            }
        }

        if (File.Exists(this.CurrentFilePath))
        {
            File.Move(this.CurrentFilePath, $"{prefix}.1.log", overwrite: true);
        }

        this.OpenWriter();
    }

    /// <summary>
    /// 具体类别的日志实现.
    /// </summary>
    private sealed class FileLogger : ILogger
    {
        private readonly RollingFileLoggerProvider provider;
        private readonly string category;

        /// <summary>
        /// Initializes a new instance of the <see cref="FileLogger"/> class.
        /// </summary>
        /// <param name="provider">所属提供程序.</param>
        /// <param name="category">日志类别.</param>
        public FileLogger(RollingFileLoggerProvider provider, string category)
        {
            this.provider = provider;
            this.category = category;
        }

        /// <inheritdoc/>
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            return null;
        }

        /// <inheritdoc/>
        public bool IsEnabled(LogLevel logLevel)
        {
            return logLevel != LogLevel.None && logLevel >= this.provider.options.MinimumLevel;
        }

        /// <inheritdoc/>
        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!this.IsEnabled(logLevel) || formatter == null)
            {
                return;
            }

            var message = formatter(state, exception);
            var builder = new System.Text.StringBuilder();
            builder
                .Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"))
                .Append(" [")
                .Append(logLevel)
                .Append("] ")
                .Append(this.category)
                .Append(": ")
                .Append(message);

            if (exception != null)
            {
                builder.AppendLine().Append(exception);
            }

            this.provider.WriteLine(builder.ToString());
        }
    }
}