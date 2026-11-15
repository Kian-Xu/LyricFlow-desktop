# 示例扩展：来源与许可

本目录当前只保留 `search-backend-example`。它只定义自建搜索后端的接口模板，不包含任何第三方平台域名、签名算法或真实接口实现。

## 来源与许可

- 模板的接口/协议设计参考 **LX Music Desktop**（<https://github.com/lyswhut/lx-music-desktop>）。
- 模板代码为面向 LyricFlow 扩展 API 的**独立重写**，不是上游源文件的逐字复制。
- 上游项目与这个模板均采用 **Apache License 2.0**；本仓库完整许可证见根目录 [LICENSE.txt](../../LICENSE.txt)。
- LX Music Desktop 及其作者与 LyricFlow 没有隶属关系，也不代表对这个模板的认可或背书。

## 范围说明

- `search-backend-example` 的 `sourceMap` 只演示 `wy / tx / kg / kw / mg` 平台键如何映射到自建后端，不包含平台接口地址。
- 原先用于演示真实平台歌词/封面与搜索接口的 `metadata-public-api`、`search-public-api` 已从仓库移除，不随源码分发。
- Apache-2.0 只授权本目录中的代码，不授权任何平台接口、曲库、歌词或封面内容；如需接入第三方平台，请自行评估并遵守其服务条款。

## 使用方式

将该目录复制到 `%LocalAppData%\MusicPlayer\extensions\`，修改 `manifest.json` 中的 `domains`，把 `enabled` 设为 `true`，再到「设置 → 自定义源」重新加载扩展。模板不包含账号凭据或真实后端地址。
