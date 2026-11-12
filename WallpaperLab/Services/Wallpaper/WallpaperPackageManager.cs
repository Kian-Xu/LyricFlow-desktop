using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace MusicPlayer.Services.Wallpaper
{
    /// <summary>
    /// 壁纸包管理：内置默认包与用户外置包走同一条"解压到 current 目录"的路径。
    /// 虚拟主机始终映射 current 目录，换包只替换目录内容，无需重新注册映射。
    /// </summary>
    internal static class WallpaperPackageManager
    {
        private const string BuiltinResourceName = "default.lwp";
        private const string ManifestFile = "manifest.json";
        private const string EntryFile = "index.html";

        /// <summary>当前生效包的 manifest；读取失败或无 manifest 时返回空对象。</summary>
        public static WallpaperManifest CurrentManifest { get; private set; } = new();

        /// <summary>当前生效包的标识：内置包为 "default"，外置包为包文件名。</summary>
        public static string CurrentPackageId { get; private set; } = "default";

        /// <summary>壁纸包条目（供设置页列表展示）。</summary>
        public sealed class PackageInfo
        {
            public string Id = "";
            public string DisplayName = "";
            public bool IsCurrent;
        }

        /// <summary>
        /// 确保 current 目录可用。preferredPackageId 为 null/"default" 时走内置包
        /// （缺失或版本变化时重新解压）；否则优先从 packages 目录加载该包，失败回退内置包。
        /// </summary>
        public static bool EnsureAvailable(string? preferredPackageId = null)
        {
            if (!string.IsNullOrEmpty(preferredPackageId) && preferredPackageId != "default")
            {
                if (LoadPackageById(preferredPackageId!)) return true;
                // 指定的包丢失：回退内置包，避免启动失败
            }

            WallpaperPaths.EnsureDirectories();

            string stamp = ComputeBuiltinStamp();
            bool needExtract =
                !File.Exists(Path.Combine(WallpaperPaths.CurrentDir, EntryFile))
                || !File.Exists(WallpaperPaths.BuiltinStampFile)
                || File.ReadAllText(WallpaperPaths.BuiltinStampFile).Trim() != stamp;

            if (!needExtract) return ReloadCurrent();

            try
            {
                var asm = Assembly.GetExecutingAssembly();
                using var stream = asm.GetManifestResourceStream(BuiltinResourceName);
                if (stream == null) return false;

                Directory.CreateDirectory(WallpaperPaths.PackagesDir);
                var builtinZip = Path.Combine(WallpaperPaths.PackagesDir, "default.lwp");
                using (var file = File.Create(builtinZip))
                    stream.CopyTo(file);

                if (!ExtractAtomically(builtinZip)) return false;

                File.WriteAllText(WallpaperPaths.BuiltinStampFile, stamp);
                CurrentPackageId = "default";
                return ReloadCurrent();
            }
            catch
            {
                return false;
            }
        }

        /// <summary>加载用户指定的 .zip / .lwp 壁纸包。</summary>
        public static bool LoadPackage(string zipPath)
        {
            if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath)) return false;

            try
            {
                WallpaperPaths.EnsureDirectories();

                // 原样留存一份，便于下次启动恢复
                var stored = Path.Combine(WallpaperPaths.PackagesDir, Path.GetFileName(zipPath));
                if (!string.Equals(Path.GetFullPath(zipPath), Path.GetFullPath(stored), StringComparison.OrdinalIgnoreCase))
                    File.Copy(zipPath, stored, overwrite: true);

                if (!ExtractAtomically(stored)) return false;

                CurrentPackageId = Path.GetFileNameWithoutExtension(stored);
                return ReloadCurrent();
            }
            catch
            {
                return false;
            }
        }

        /// <summary>按包标识加载 packages 目录中留存的包（内置包为 default.lwp）。</summary>
        public static bool LoadPackageById(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return false;
            WallpaperPaths.EnsureDirectories();

            // 内置包文件可能尚未落盘（首次或异常清理后），从资源补写一次
            var builtin = Path.Combine(WallpaperPaths.PackagesDir, "default.lwp");
            if (id == "default" && !File.Exists(builtin))
            {
                try
                {
                    var asm = Assembly.GetExecutingAssembly();
                    using var stream = asm.GetManifestResourceStream(BuiltinResourceName);
                    if (stream == null) return false;
                    using var file = File.Create(builtin);
                    stream.CopyTo(file);
                }
                catch { return false; }
            }

            foreach (var ext in new[] { ".lwp", ".zip" })
            {
                var path = Path.Combine(WallpaperPaths.PackagesDir, id + ext);
                if (File.Exists(path)) return LoadPackage(path);
            }
            return false;
        }

        /// <summary>列出 packages 目录中所有可用包（含内置包），并标记当前生效项。</summary>
        public static List<PackageInfo> ListPackages()
        {
            WallpaperPaths.EnsureDirectories();

            // 确保内置包在列表里可见
            var builtin = Path.Combine(WallpaperPaths.PackagesDir, "default.lwp");
            if (!File.Exists(builtin))
            {
                try
                {
                    var asm = Assembly.GetExecutingAssembly();
                    using var stream = asm.GetManifestResourceStream(BuiltinResourceName);
                    if (stream != null)
                    {
                        using var file = File.Create(builtin);
                        stream.CopyTo(file);
                    }
                }
                catch { /* 列表缺内置包不致命 */ }
            }

            var list = new List<PackageInfo>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var file in Directory.EnumerateFiles(WallpaperPaths.PackagesDir)
                             .Where(f => Path.GetExtension(f).Equals(".lwp", StringComparison.OrdinalIgnoreCase)
                                      || Path.GetExtension(f).Equals(".zip", StringComparison.OrdinalIgnoreCase))
                             .OrderBy(f => Path.GetFileNameWithoutExtension(f), StringComparer.OrdinalIgnoreCase))
                {
                    string id = Path.GetFileNameWithoutExtension(file);
                    if (!seen.Add(id)) continue;   // 同名 .lwp/.zip 只列一次

                    list.Add(new PackageInfo
                    {
                        Id = id,
                        DisplayName = ReadDisplayName(file, id),
                        IsCurrent = string.Equals(id, CurrentPackageId, StringComparison.OrdinalIgnoreCase),
                    });
                }
            }
            catch { /* 目录不可读时返回已收集部分 */ }
            return list;
        }

        /// <summary>从包内 manifest 读取显示名，失败时用文件名兜底。</summary>
        private static string ReadDisplayName(string zipPath, string fallback)
        {
            try
            {
                using var zip = ZipFile.OpenRead(zipPath);
                var entry = zip.GetEntry(ManifestFile);
                if (entry == null) return fallback;
                using var reader = new StreamReader(entry.Open());
                var m = JsonSerializer.Deserialize<WallpaperManifest>(reader.ReadToEnd());
                return string.IsNullOrWhiteSpace(m?.Name) ? fallback : m!.Name!;
            }
            catch { return fallback; }
        }

        /// <summary>重新读取当前包的 manifest。</summary>
        public static bool ReloadCurrent()
        {
            try
            {
                var manifestPath = Path.Combine(WallpaperPaths.CurrentDir, ManifestFile);
                CurrentManifest = File.Exists(manifestPath)
                    ? JsonSerializer.Deserialize<WallpaperManifest>(File.ReadAllText(manifestPath)) ?? new WallpaperManifest()
                    : new WallpaperManifest();
                return File.Exists(Path.Combine(WallpaperPaths.CurrentDir, EntryFile));
            }
            catch
            {
                CurrentManifest = new WallpaperManifest();
                return false;
            }
        }

        /// <summary>解压到暂存目录，校验通过后原子替换 current 目录。</summary>
        private static bool ExtractAtomically(string zipPath)
        {
            if (Directory.Exists(WallpaperPaths.StagingDir))
                Directory.Delete(WallpaperPaths.StagingDir, recursive: true);
            Directory.CreateDirectory(WallpaperPaths.StagingDir);

            SafeExtract(zipPath, WallpaperPaths.StagingDir);

            if (!File.Exists(Path.Combine(WallpaperPaths.StagingDir, EntryFile)))
            {
                Directory.Delete(WallpaperPaths.StagingDir, recursive: true);
                return false;
            }

            if (Directory.Exists(WallpaperPaths.CurrentDir))
                Directory.Delete(WallpaperPaths.CurrentDir, recursive: true);
            Directory.Move(WallpaperPaths.StagingDir, WallpaperPaths.CurrentDir);
            return true;
        }

        /// <summary>解压并阻断 Zip Slip（../ 逃逸出目标目录的条目一律拒绝）。</summary>
        private static void SafeExtract(string zipPath, string destRoot)
        {
            var root = Path.GetFullPath(destRoot) + Path.DirectorySeparatorChar;

            using var zip = ZipFile.OpenRead(zipPath);
            foreach (var entry in zip.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue;   // 目录条目

                var target = Path.GetFullPath(Path.Combine(destRoot, entry.FullName));
                if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"壁纸包含非法路径: {entry.FullName}");

                var dir = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                entry.ExtractToFile(target, overwrite: true);
            }
        }

        /// <summary>内置包的内容指纹：资源内容一变就重新解压，避免开发期改前端后仍用旧缓存。</summary>
        private static string ComputeBuiltinStamp()
        {
            try
            {
                var asm = Assembly.GetExecutingAssembly();
                using var stream = asm.GetManifestResourceStream(BuiltinResourceName);
                if (stream == null) return "0";

                using var sha = SHA1.Create();
                return Convert.ToHexString(sha.ComputeHash(stream));
            }
            catch
            {
                return "0";
            }
        }
    }
}
