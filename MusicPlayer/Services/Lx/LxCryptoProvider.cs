using System;
using System.Collections.Concurrent;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MusicPlayer.Services.Lx
{
    /// <summary>
    /// lx.utils.crypto 的 CLR 实现。边界约定：JS 侧统一用 base64 传字节，此处返回 base64/hex，
    /// 由 LxBootstrapJs 的 JS 包装层转回 Buffer 形态。
    /// 关键对齐点（LX 官方 preload.js）：
    ///   rsaEncrypt = 左填充 0 到密钥字节数 + RSA_NO_PADDING（不是 PKCS#1 v1.5！）——
    ///   .NET 不直接支持 NoPadding，这里用 BigInteger.PowMod 实现原始 RSA 运算。
    /// </summary>
    internal static class LxCryptoProvider
    {
        // ---------------- md5 ----------------
        /// <summary>md5(bytesBase64) → hex 小写</summary>
        public static string Md5Hex(string bytesBase64)
        {
            var data = Decode(bytesBase64);
            return Convert.ToHexString(MD5.HashData(data)).ToLowerInvariant();
        }

        // ---------------- aes ----------------
        /// <summary>
        /// AES 加密（对齐 Node createCipheriv：PKCS7 填充，CBC/ECB）。
        /// mode 形如 "aes-128-cbc" / "aes-256-ecb"，也容忍裸 "cbc"/"ecb"。
        /// 返回 JSON：{ "b64": "..." } 或 { "__err": "..." }。
        /// </summary>
        public static string AesEncryptJson(string dataB64, string keyB64, string ivB64, string mode)
        {
            try
            {
                var data = Decode(dataB64);
                var key = Decode(keyB64);
                if (key.Length != 16 && key.Length != 24 && key.Length != 32)
                    return Err($"AES key 长度必须为 16/24/32 字节，实际 {key.Length}");

                bool isEcb = (mode ?? "").Contains("ecb", StringComparison.OrdinalIgnoreCase);
                using var aes = Aes.Create();
                aes.Key = key;
                aes.Mode = isEcb ? CipherMode.ECB : CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                if (!isEcb)
                {
                    var iv = Decode(ivB64);
                    if (iv.Length != 16) return Err($"CBC 模式 IV 必须为 16 字节，实际 {iv.Length}");
                    aes.IV = iv;
                }
                using var enc = aes.CreateEncryptor();
                return Ok(Convert.ToBase64String(enc.TransformFinalBlock(data, 0, data.Length)));
            }
            catch (Exception ex) { return Err("aesEncrypt: " + ex.Message); }
        }

        // ---------------- rsa（NO_PADDING，对齐官方） ----------------
        /// <summary>
        /// RSA 加密：输入左填充 0 至密钥字节数， RSA_NO_PADDING（m^e mod n 原始运算）。
        /// 公钥支持 SPKI（BEGIN PUBLIC KEY）与 PKCS#1（BEGIN RSA PUBLIC KEY）及裸 base64。
        /// 返回 JSON：{ "b64": "..." } 或 { "__err": "..." }。
        /// </summary>
        public static string RsaEncryptJson(string dataB64, string publicKey)
        {
            try
            {
                var data = Decode(dataB64);
                var der = Convert.FromBase64String(StripPem(publicKey ?? ""));
                using var rsa = RSA.Create();
                bool imported = false;
                if ((publicKey ?? "").Contains("BEGIN RSA PUBLIC KEY", StringComparison.OrdinalIgnoreCase))
                {
                    rsa.ImportRSAPublicKey(der, out _);
                    imported = true;
                }
                else
                {
                    try { rsa.ImportSubjectPublicKeyInfo(der, out _); imported = true; }
                    catch
                    {
                        try { rsa.ImportRSAPublicKey(der, out _); imported = true; } catch { /* fall through */ }
                    }
                }
                if (!imported) return Err("rsaEncrypt: 无法解析公钥（已尝试 SPKI 与 PKCS#1）");

                var p = rsa.ExportParameters(false);
                var n = ToUnsignedBigInteger(p.Modulus!);
                var e = ToUnsignedBigInteger(p.Exponent!);
                int keyBytes = p.Modulus!.Length;

                // 官方：buffer = Buffer.concat([Buffer.alloc(128 - buffer.length), buffer])
                if (data.Length > keyBytes) return Err($"rsaEncrypt: 数据过长（{data.Length} > {keyBytes}）");
                var padded = new byte[keyBytes];
                Buffer.BlockCopy(data, 0, padded, keyBytes - data.Length, data.Length);
                var m = ToUnsignedBigInteger(padded);

                var c = BigInteger.ModPow(m, e, n);
                return Ok(Convert.ToBase64String(ToFixedBytes(c, keyBytes)));
            }
            catch (Exception ex) { return Err("rsaEncrypt: " + ex.Message); }
        }

        // ---------------- random ----------------
        /// <summary>randomBytes(n) → base64</summary>
        public static string RandomBytesB64(int size)
        {
            if (size < 0) size = 0;
            if (size > 1024 * 1024) size = 1024 * 1024;
            return Convert.ToBase64String(RandomNumberGenerator.GetBytes(size));
        }

        // ---------------- createHash（增量，避免 JS 侧累积字节数组） ----------------
        private static readonly ConcurrentDictionary<string, IncrementalHash> _hashes = new();

        /// <summary>createHash(alg) → hashId；不支持的算法返回空串</summary>
        public static string HashCreate(string alg)
        {
            try
            {
                var name = (alg ?? "md5").Trim().ToLowerInvariant() switch
                {
                    "md5" => HashAlgorithmName.MD5,
                    "sha1" => HashAlgorithmName.SHA1,
                    "sha256" => HashAlgorithmName.SHA256,
                    "sha384" => HashAlgorithmName.SHA384,
                    "sha512" => HashAlgorithmName.SHA512,
                    _ => HashAlgorithmName.MD5
                };
                var h = IncrementalHash.CreateHash(name);
                var id = Guid.NewGuid().ToString("N");
                _hashes[id] = h;
                return id;
            }
            catch { return ""; }
        }

        public static void HashUpdate(string id, string dataB64)
        {
            if (id != null && _hashes.TryGetValue(id, out var h))
            {
                try { h.AppendData(Decode(dataB64)); } catch { /* ignore */ }
            }
        }

        /// <summary>digest(hashId, "hex"|"base64") → 结果字符串（并销毁句柄，与 Node digest 语义一致）</summary>
        public static string HashDigest(string id, string encoding)
        {
            if (id == null || !_hashes.TryRemove(id, out var h)) return "";
            try
            {
                var bytes = h.GetHashAndReset();
                return encoding == "base64"
                    ? Convert.ToBase64String(bytes)
                    : Convert.ToHexString(bytes).ToLowerInvariant();
            }
            catch { return ""; }
            finally { h.Dispose(); }
        }

        // ---------------- helpers ----------------
        private static byte[] Decode(string? b64)
            => string.IsNullOrEmpty(b64) ? Array.Empty<byte>() : Convert.FromBase64String(b64);

        private static string Ok(string b64) => JsonSerializer.Serialize(new { b64 });
        private static string Err(string msg) => JsonSerializer.Serialize(new { __err = msg });

        private static string StripPem(string pem)
        {
            var sb = new StringBuilder(pem.Length);
            foreach (var line in pem.Replace("\r", "").Split('\n'))
            {
                var t = line.Trim();
                if (t.Length == 0 || t.StartsWith("---", StringComparison.Ordinal)) continue;
                sb.Append(t);
            }
            return sb.ToString();
        }

        /// <summary>big-endian 字节数组 → 无符号 BigInteger（BigInteger 构造是小端有符号）</summary>
        private static BigInteger ToUnsignedBigInteger(byte[] bigEndian)
        {
            var le = new byte[bigEndian.Length + 1];
            for (int i = 0; i < bigEndian.Length; i++) le[i] = bigEndian[bigEndian.Length - 1 - i];
            return new BigInteger(le); // 末尾 0 保证正数
        }

        /// <summary>无符号 BigInteger → 定长 big-endian 字节数组（左侧补 0）</summary>
        private static byte[] ToFixedBytes(BigInteger v, int length)
        {
            var le = v.ToByteArray(isUnsigned: true, isBigEndian: false);
            var result = new byte[length];
            int copy = Math.Min(le.Length, length);
            for (int i = 0; i < copy; i++) result[length - 1 - i] = le[i];
            return result;
        }
    }
}
