using System;
using System.IO;
using System.IO.Compression;

namespace MusicPlayer.Services.Lx
{
    /// <summary>lx.utils.zlib 的 CLR 实现（Node zlib.inflate/deflate = zlib 封装格式的 deflate 流）。</summary>
    internal static class LxZlibProvider
    {
        /// <summary>inflate(bytesBase64) → bytesBase64</summary>
        public static string Inflate(string dataB64)
        {
            var data = Convert.FromBase64String(dataB64 ?? "");
            using var input = new MemoryStream(data);
            using var zs = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            zs.CopyTo(output);
            return Convert.ToBase64String(output.ToArray());
        }

        /// <summary>deflate(bytesBase64) → bytesBase64</summary>
        public static string Deflate(string dataB64)
        {
            var data = Convert.FromBase64String(dataB64 ?? "");
            using var output = new MemoryStream();
            using (var zs = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
                zs.Write(data, 0, data.Length);
            return Convert.ToBase64String(output.ToArray());
        }
    }
}
