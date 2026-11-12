using System;
using System.Collections.Generic;

namespace MusicPlayer.Models
{
    /// <summary>用户创建的歌单：关联一个扫描文件夹及其下的曲目路径列表。</summary>
    public sealed class Playlist
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Name { get; set; } = "新建歌单";
        /// <summary>扫描的文件夹路径（与歌单绑定，启动时自动重新扫描）。</summary>
        public string FolderPath { get; set; } = "";
        /// <summary>歌单包含的曲目文件绝对路径列表（持久化用，运行时通过路径匹配 Tracks 集合）。</summary>
        public List<string> TrackPaths { get; set; } = new();

        private int _trackCount;
        /// <summary>曲目数（用于 UI 显示，由 ViewModel 刷新）。</summary>
        public int TrackCount { get => TrackPaths.Count; set => _trackCount = value; }

        public string TrackCountText => TrackPaths.Count == 0 ? "暂无歌曲" : $"{TrackPaths.Count} 首";
    }
}
