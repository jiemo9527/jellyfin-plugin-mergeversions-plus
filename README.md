# Merge Versions Plus

用于管理 Jellyfin 电影和剧集的多个播放版本。例如，将同一集的 1080p 和 4K 文件放在同一个条目下，播放时再选择版本。

## 安装与迁移

适用于 Jellyfin 12.4，插件目录的最低版本为 12.4.0.0。在控制台的插件存储库中添加以下地址，选择 **Merge Versions Plus** 安装后重启 Jellyfin：

`https://raw.githubusercontent.com/jiemo9527/jellyfin-plugin-mergeversions-plus/main/manifest.json`

也可从 [Releases](https://github.com/jiemo9527/jellyfin-plugin-mergeversions-plus/releases) 下载 ZIP，将其中的 DLL 解压到独立插件目录。不要覆盖原版 DLL。

从原版迁移前，请备份配置，记录排除目录与计划任务时间，关闭原版合并任务。Plus 不会自动复制这些设置。重启后先核对排除名单和计划任务，再扫描预览；不要同时运行两个插件的自动合并任务。

## 版本管理

1. 选择剧集或电影，点击「扫描预览」。扫描只读，列出待合并和已链接的版本组，优先显示身份冲突等需核对的组。可按片名、目录、TMDB 或集号筛选。
2. 确认后合并单组或筛选结果。执行前会重新扫描，预览组发生变化时拒绝本次选择。电影和剧集的自动合并任务默认每 24 小时运行一次，与手动预览共用匹配规则。
3. 已合并项可按组分离，剧集也可以批量分离筛选结果中涉及相同作品的一组集数。「分离并排除」会先保存组内**全部作品**的排除项，再分离选中的组；分离中断时已保存的排除项仍有效。普通分离不阻止下次合并。

## 匹配边界

- 只合并同一个媒体库内的独立文件。电影要求有效 TMDB ID；分集按所属剧的 TMDB、IMDb、TVDB 顺序选取首个有效 ID，要求来源和值一致，且季、集、结束集一致。不按剧名或单集 ID 猜测。任一共同剧级或电影标识冲突时跳过。
- 缺少身份、无法确定所属库或集号、已有版本关联、额外内容和多段文件不参与自动合并。已有组只展示可完整核对的链接关系，不自动拆分；跳过数不是误合并数。
- 合并与分离调用 Jellyfin 自身的 `VideosController`，无需填写服务器地址或 API 密钥。分离只解除链接版本关系，不拆分 Jellyfin 自动识别的本地版本。

## 排除名单

在「排除名单」中搜索作品名或 TMDB ID，核对类型、年份和路径，再排除电影或整部剧。也可以选择媒体库目录、手动添加服务器绝对目录，或逐项移除。自定义目录和离线目录都保留在列表中。添加排除不会主动分离既有版本；移除后下次扫描可再次匹配。

作品按 Jellyfin 本地 ID 持久化，整剧规则覆盖以后新增的分集。重新建库或目录改名后请复核 ID 和路径。Plus 使用独立的插件 ID、配置文件和计划任务，不会自动继承原版的排除名单。两个插件操作的是同一份媒体库，**配置独立不代表媒体数据隔离**。

## 开发与测试

使用 .NET 10 SDK，在仓库根目录运行：

```sh
dotnet build Jellyfin.Plugin.MergeVersions.sln -c Release
dotnet test Jellyfin.Plugin.MergeVersions.sln -c Release --no-build
```

构建产物为 `Jellyfin.Plugin.MergeVersions/bin/Release/net10.0/Jellyfin.Plugin.MergeVersionsPlus.dll`。测试使用模拟控制器，不代替真实 Jellyfin 测试库中的合并、分离和播放验证。

## 来源与许可

本项目基于 [danieladov/jellyfin-plugin-mergeversions](https://github.com/danieladov/jellyfin-plugin-mergeversions/tree/49ae79e668e62ef1906180f8c518aa217a297f5b) 独立维护，保留上游提交历史及 [MIT 许可证](LICENSE)，并非 Jellyfin 官方插件。


