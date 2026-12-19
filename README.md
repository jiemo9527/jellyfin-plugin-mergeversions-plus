# Merge Versions Plus

用于管理 Jellyfin 电影和剧集的多个播放版本。例如，将同一集的 1080p 和 4K 文件放在同一个条目下，播放时再选择版本。

> **开发中，尚未发布安装包或订阅源。** 当前仍沿用上游的分集匹配逻辑，同名但不同的剧集可能被误合并。请仅在隔离测试库中试用，不要与原版同时运行自动合并任务。

## 当前行为

- 电影按 TMDB ID 分组。分集有季号和集号时按剧名、季号、集号和结束集号分组，尚未校验剧级 TMDB ID。
- 管理员可以在设置页排除媒体库目录，或手动批量合并、分离。电影和剧集的合并任务默认每 24 小时运行一次。
- 合并与分离调用 Jellyfin 自身的 `VideosController`，无需填写服务器地址或 API 密钥。分离只解除链接版本关系，不拆分 Jellyfin 自动识别的本地版本。

Plus 使用独立的插件 ID、配置文件和计划任务，不会自动继承原版的排除名单。两个插件操作的是同一份媒体库，**配置独立不代表媒体数据隔离**。

## 开发与测试

使用 .NET 10 SDK，在仓库根目录运行：

```sh
dotnet build Jellyfin.Plugin.MergeVersions.sln -c Release
dotnet test Jellyfin.Plugin.MergeVersions.sln -c Release --no-build
```

构建产物为 `Jellyfin.Plugin.MergeVersions/bin/Release/net10.0/Jellyfin.Plugin.MergeVersionsPlus.dll`。测试使用模拟控制器，不代替真实 Jellyfin 测试库中的合并、分离和播放验证。

## 后续计划

优先校验剧级身份、跳过标识冲突的作品，再增加合并预览、误合并检查和按作品分离并排除。这些功能尚未实现。

## 来源与许可

本项目基于 [danieladov/jellyfin-plugin-mergeversions](https://github.com/danieladov/jellyfin-plugin-mergeversions/tree/49ae79e668e62ef1906180f8c518aa217a297f5b) 独立维护，保留上游提交历史及 [MIT 许可证](LICENSE)，并非 Jellyfin 官方插件。


