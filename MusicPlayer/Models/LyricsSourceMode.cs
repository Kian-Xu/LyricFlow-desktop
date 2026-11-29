namespace MusicPlayer.Models
{
    /// <summary>歌词来源优先级。</summary>
    public enum LyricsSourceMode
    {
        /// <summary>在线 TTML 优先：AMLL 在线 TTML > 本地 TTML/逐字歌词；
        /// LRCLIB 的逐行 LRC 只在本地没有歌词或只有普通 LRC 时使用。</summary>
        OnlineFirst,

        /// <summary>本地优先：本地歌词存在时不再请求在线歌词；没有本地歌词时才在线补全。</summary>
        LocalFirst,

        /// <summary>仅本地：不使用 AMLL/LRCLIB 在线歌词库。</summary>
        LocalOnly
    }
}
