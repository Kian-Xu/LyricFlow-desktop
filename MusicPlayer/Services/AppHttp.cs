using System;
using System.Net;
using System.Net.Http;

namespace MusicPlayer.Services
{
    /// <summary>
    /// 应用内 HttpClient 的统一工厂：连接池参数、自动解压与代理设置只在这里配置一次。
    /// 需要长生命周期的调用方持有 <see cref="Create"/> 的结果（不要每次请求都 new）；
    /// 需要特殊 UA/超时的调用方传入参数，避免各自复制一份 handler 配置。
    /// </summary>
    internal static class AppHttp
    {
        /// <summary>常规网络请求（封面/歌词/元数据）共用的客户端。</summary>
        public static HttpClient Shared { get; } = Create(TimeSpan.FromSeconds(20));

        public static HttpClient Create(TimeSpan timeout) =>
            new(CreateHandler()) { Timeout = timeout };

        private static SocketsHttpHandler CreateHandler() => new()
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(10),
            MaxConnectionsPerServer = 8
        };
    }
}
