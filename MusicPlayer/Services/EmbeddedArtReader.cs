using System;
using System.IO;
using System.Text;

namespace MusicPlayer.Services
{
    /// <summary>
    /// 纯托管地从音频文件中提取内嵌专辑封面（APIC / PICTURE / covr），
    /// 绕开 WinRT StorageFile.GetThumbnailAsync 的 Shell 缩略图管线——
    /// 后者在进程内加载媒体基金会话提取封面，会留下大量非托管内存
    /// （实测几千首歌时私有内存可达数 GB）。直接读标签只做小范围随机 I/O，
    /// 内存完全可控，且通常比 Shell 调用更快。
    /// 支持：MP3/WAV(ID3v2 APIC)、FLAC(PICTURE)、M4A/MP4/AAC(covr)；
    /// 不支持或无封面时返回 null，由调用方回退到其他途径。
    /// </summary>
    public static class EmbeddedArtReader
    {
        /// <summary>读取内嵌封面的原始图片字节（JPEG/PNG），失败或无封面返回 null。</summary>
        public static byte[]? TryReadArt(string path)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Delete, 64 * 1024, FileOptions.RandomAccess);
                string ext = Path.GetExtension(path).ToLowerInvariant();
                return ext switch
                {
                    ".mp3" or ".wav" => ReadId3v2(fs),
                    ".flac" => ReadFlac(fs),
                    ".m4a" or ".mp4" or ".aac" or ".3gp" or ".3g2" => ReadMp4(fs),
                    _ => null
                };
            }
            catch
            {
                return null;
            }
        }

        // ---------- ID3v2 (MP3 / WAV) ----------

        private static byte[]? ReadId3v2(FileStream fs)
        {
            if (fs.Length < 10) return null;
            fs.Position = 0;
            Span<byte> hdr = stackalloc byte[10];
            if (fs.Read(hdr) != 10) return null;
            if (hdr[0] != (byte)'I' || hdr[1] != (byte)'D' || hdr[2] != (byte)'3') return null;

            int verMajor = hdr[3];        // 2 = v2.2, 3 = v2.3, 4 = v2.4
            int tagSize = (hdr[6] << 21) | (hdr[7] << 14) | (hdr[8] << 7) | hdr[9]; // synchsafe
            if (tagSize <= 0 || tagSize > 16 * 1024 * 1024) return null;

            var tag = new byte[tagSize];
            int read = fs.Read(tag, 0, tagSize);
            if (read < tagSize) Array.Resize(ref tag, read);

            int p = 0;
            while (p + 10 <= tag.Length)
            {
                // 帧头：ID(4/3) + Size(4) + Flags(2)（v2.2 为 ID(3)+Size(3)）
                int idLen = verMajor == 2 ? 3 : 4;
                int sizeLen = verMajor == 2 ? 3 : 4;

                int frameSize;
                int headerLen = idLen + sizeLen + (verMajor == 2 ? 0 : 2);
                if (p + headerLen > tag.Length) break;

                if (verMajor == 2)
                {
                    frameSize = (tag[p + 3] << 16) | (tag[p + 4] << 8) | tag[p + 5];
                }
                else if (verMajor >= 4)
                {
                    // v2.4 帧大小为 synchsafe
                    frameSize = (tag[p + 4] << 21) | (tag[p + 5] << 14) | (tag[p + 6] << 7) | tag[p + 7];
                }
                else
                {
                    // v2.3 普通 32 位大端
                    frameSize = (tag[p + 4] << 24) | (tag[p + 5] << 16) | (tag[p + 6] << 8) | tag[p + 7];
                }
                if (frameSize <= 0 || p + headerLen + frameSize > tag.Length) break;

                bool isApic = verMajor == 2
                    ? tag[p] == (byte)'P' && tag[p + 1] == (byte)'I' && tag[p + 2] == (byte)'C'
                    : tag[p] == (byte)'A' && tag[p + 1] == (byte)'P' && tag[p + 2] == (byte)'I' && tag[p + 3] == (byte)'C';

                if (isApic)
                {
                    int d = p + headerLen;
                    int end = d + frameSize;
                    int enc = tag[d++]; // 0:ISO-8859-1, 1:UTF-16, 2:UTF-16BE, 3:UTF-8
                    // MIME：以 0 结尾的 ASCII 串
                    while (d < end && tag[d] != 0) d++;
                    d++;
                    if (d >= end) { p += headerLen + frameSize; continue; }
                    d++; // picture type (1 byte)
                    // 描述：以 0 结尾（UTF-16 为 00 00）
                    if (enc == 1 || enc == 2) { while (d + 1 < end && !(tag[d] == 0 && tag[d + 1] == 0)) d++; d += 2; }
                    else { while (d < end && tag[d] != 0) d++; d++; }
                    if (d >= end) { p += headerLen + frameSize; continue; }
                    return Slice(tag, d, end - d);
                }

                p += headerLen + frameSize;
            }
            return null;
        }

        // ---------- FLAC ----------

        private static byte[]? ReadFlac(FileStream fs)
        {
            Span<byte> magic = stackalloc byte[4];
            if (fs.Read(magic) != 4 || magic[0] != (byte)'f' || magic[1] != (byte)'L' || magic[2] != (byte)'a' || magic[3] != (byte)'C')
                return null;

            Span<byte> bh = stackalloc byte[4];
            while (fs.Read(bh) == 4)
            {
                bool last = (bh[0] & 0x80) != 0;
                int type = bh[0] & 0x7F;
                int len = (bh[1] << 16) | (bh[2] << 8) | bh[3];
                if (len <= 0 || len > 16 * 1024 * 1024) { if (last) break; fs.Seek(len, SeekOrigin.Current); continue; }

                if (type == 6) // PICTURE block
                {
                    var block = new byte[len];
                    if (fs.Read(block, 0, len) != len) return null;
                    int o = 4; // picture type
                    int mimeLen = BE32(block, o); o += 4;
                    o += mimeLen;
                    int descLen = BE32(block, o); o += 4;
                    o += descLen;
                    o += 16; // width/height/depth/colors
                    int dataLen = BE32(block, o); o += 4;
                    if (dataLen > 0 && o + dataLen <= block.Length)
                        return Slice(block, o, dataLen);
                    return null;
                }

                fs.Seek(len, SeekOrigin.Current);
                if (last) break;
                // FLAC 元数据块在 PICTURE/VORBIS_COMMENT 之后通常是 STREAMINFO 之外的块，
                // 遇到音频数据（type 非法值）时停止
                if (type > 6 && type != 4) break;
            }
            return null;
        }

        // ---------- MP4 / M4A ----------

        private static byte[]? ReadMp4(FileStream fs)
        {
            long fileLen = fs.Length;
            // 全树递归查找 covr（容器盒子会自动下钻）
            var covr = FindBox(fs, 0, fileLen, "covr", 0);
            if (covr == null) return null;
            var data = FindBox(fs, covr.Value.start, covr.Value.end, "data", 0);
            if (data == null) return null;

            // data 盒：盒头(8) + version/flags(4) + reserved(4) + 图片数据
            long imgStart = data.Value.start + 8;
            long imgLen = data.Value.end - imgStart;
            if (imgLen <= 0 || imgLen > 16 * 1024 * 1024) return null;

            fs.Position = imgStart;
            var bytes = new byte[(int)imgLen];
            int read = 0;
            while (read < bytes.Length)
            {
                int r = fs.Read(bytes, read, bytes.Length - read);
                if (r <= 0) break;
                read += r;
            }
            return read == bytes.Length ? bytes : null;
        }

        /// <summary>在 [start,end) 范围内递归查找指定名称的 MP4 box，返回其载荷（盒头之后）范围。</summary>
        private static (long start, long end)? FindBox(FileStream fs, long start, long end, string target, int depth)
        {
            var hdr = new byte[16];
            long pos = start;
            while (pos + 8 <= end)
            {
                fs.Position = pos;
                if (fs.Read(hdr, 0, 8) != 8) break;

                long hdrLen = 8;
                long size = BE32(hdr, 0);
                if (size == 1)
                {
                    if (fs.Read(hdr, 8, 8) != 8) break;
                    size = (long)BE64(hdr, 8);
                    hdrLen = 16;
                }
                else if (size == 0)
                {
                    size = end - pos;
                }
                if (size < hdrLen) break;

                string type = Encoding.ASCII.GetString(hdr, 4, 4);
                long boxEnd = Math.Min(pos + size, end);

                if (type == target)
                    return (pos + hdrLen, boxEnd);

                // 只下钻已知容器盒，避免扫描整个音视频数据
                if (depth < 8 && IsContainerBox(type))
                {
                    long childStart = pos + hdrLen;
                    if (type == "meta") childStart += 4; // meta 盒在头后有 4 字节 version/flags
                    var r = FindBox(fs, childStart, boxEnd, target, depth + 1);
                    if (r != null) return r;
                }
                pos = boxEnd;
            }
            return null;
        }

        private static bool IsContainerBox(string type) =>
            type == "moov" || type == "udta" || type == "meta" || type == "ilst" ||
            type == "covr" || type == "trak" || type == "mdia" || type == "minf" ||
            type == "stbl" || type == "edts" || type == "sinf" || type == "schi";

        // ---------- helpers ----------

        private static int BE32(byte[] b, int o) =>
            (b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3];

        private static ulong BE64(byte[] b, int o)
        {
            ulong v = 0;
            for (int i = 0; i < 8; i++) v = (v << 8) | b[o + i];
            return v;
        }

        private static byte[] Slice(byte[] src, int offset, int count)
        {
            var r = new byte[count];
            Buffer.BlockCopy(src, offset, r, 0, count);
            return r;
        }
    }
}
