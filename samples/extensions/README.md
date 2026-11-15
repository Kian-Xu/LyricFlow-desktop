# 示例扩展：来源与许可

本目录下的扩展示例只用于演示 LyricFlow 的扩展契约，默认 `enabled: false`，不会随主程序构建产物一起分发。

## 来源与许可

- 平台接口/协议设计参考 **LX Music Desktop**（<https://github.com/lyswhut/lx-music-desktop>）。
- 示例代码为面向 LyricFlow 扩展 API 的**独立重写**，不是上游源文件的逐字复制。
- 上游项目与这些示例均采用 **Apache License 2.0**；本仓库完整许可证见根目录 [LICENSE.txt](../../LICENSE.txt)。
- LX Music Desktop 及其作者与 LyricFlow 没有隶属关系，也不代表对这些示例的认可或背书。

## 涉及平台

| 平台键 | 平台 | 示例中的用途 |
| --- | --- | --- |
| `wy` | 网易云音乐 | 歌词、封面、搜索 |
| `tx` | QQ 音乐 | 歌词、封面、搜索 |
| `kg` | 酷狗音乐 | 歌词、搜索 |
| `kw` | 酷我音乐 | 歌词、搜索 |
| `mg` | 咪咕音乐 | 仅在 `search-backend-example` 的 `sourceMap` 中占位，无实际实现 |

`metadata-public-api` 和 `search-public-api` 中的接口均为第三方平台的非官方接口，可能随时变更或失效；其使用还受各平台服务条款约束。Apache-2.0 只授权本目录中的代码，不授权平台接口、曲库、歌词或封面内容。

## 使用方式

将某个示例目录复制到 `%LocalAppData%\MusicPlayer\extensions\`，按需修改 `manifest.json`，把 `enabled` 设为 `true`，再到「设置 → 自定义源」重新加载扩展。示例不包含任何账号凭据；请自行评估并遵守平台条款。
