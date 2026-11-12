using System;
using System.Collections.Generic;

namespace MusicPlayer.Services.Lx
{
    /// <summary>
    /// 扩展模块清单（extensions/{任意目录}/manifest.json）。
    /// 主程序不内置任何平台域名与平台接口：搜索后端、元数据兜底、播放直链兜底、
    /// 封面高清化规则全部由用户自行放入 extensions 目录的模块提供。
    /// 模块类型：
    ///   search-backend —— JSON 声明后端域名/路径/平台映射（可选提供 musicUrl 直连兜底）
    ///   metadata       —— JS 脚本，经 lx.request 访问任意地址，动作 metadata / musicUrl
    /// </summary>
    internal sealed class LxExtensionManifest
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        /// <summary>search-backend | metadata</summary>
        public string Type { get; set; } = "";
        public bool Enabled { get; set; } = true;
        /// <summary>metadata 扩展的 JS 入口（相对清单所在目录）</summary>
        public string Entry { get; set; } = "";
        /// <summary>search-backend：后端域名（多个则并行竞速）</summary>
        public string[] Domains { get; set; } = Array.Empty<string>();
        public string ApiPath { get; set; } = "";
        public Dictionary<string, string>? SourceMap { get; set; }
        /// <summary>search-backend：脚本解析失败时是否允许后端直连取播放地址</summary>
        public bool MusicUrlDirect { get; set; }
        /// <summary>metadata 扩展支持的动作：metadata / musicUrl</summary>
        public string[] Actions { get; set; } = Array.Empty<string>();
        /// <summary>封面高清化规则（按顺序匹配，命中即返回）</summary>
        public LxCoverRule[] CoverRules { get; set; } = Array.Empty<LxCoverRule>();
    }

    /// <summary>封面 URL 改写规则：Contains 为前置过滤，正则 Pattern 命中则替换；Referer 用于下载时的防盗链。</summary>
    internal sealed class LxCoverRule
    {
        public string? Contains { get; set; }
        public string Pattern { get; set; } = "";
        public string Replacement { get; set; } = "";
        public string? Referer { get; set; }
    }

    /// <summary>设置页展示用的扩展条目（可切换启用状态，写回 manifest.json）。</summary>
    public sealed class LxExtensionItem
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        /// <summary>界面展示的类型名</summary>
        public string TypeText { get; set; } = "";
        /// <summary>manifest.json 绝对路径（用于写回 enabled）</summary>
        public string ManifestPath { get; set; } = "";
        public bool Enabled { get; set; }
    }
}
