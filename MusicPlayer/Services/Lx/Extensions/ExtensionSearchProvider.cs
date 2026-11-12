using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MusicPlayer.Services.Lx
{
    /// <summary>
    /// 策略 2：用户自配的搜索后端扩展。未安装扩展时返回 null，让搜索链直接结束，
    /// 主程序自身不携带任何搜索后端域名。
    /// </summary>
    internal sealed class ExtensionSearchProvider : ILxSearchProvider
    {
        public Task<List<OnlineMusicItem>?> SearchAsync(SearchContext ctx, CancellationToken ct)
            => LxExtensionManager.Instance.SearchAsync(ctx, ct);
    }
}
