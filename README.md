# ZstdNet for Barotrauma

《潜渊症》1.15.38.1 的网络压缩模组。使用 Zstd 减少联机流量，保留原版同步频率和坐标精度。

## 安装

1. 将 `ZstdNet-Barotrauma-0.6.5.zip` 解压到游戏的 `LocalMods`，确认存在 `LocalMods/ZstdNet/filelist.xml`。
2. 房主和玩家在模组菜单启用同一版本。独立服在 `config_player.xml` 的 `<regularpackages>` 中加入 `<package path="LocalMods/ZstdNet/filelist.xml" />`。
3. 从主菜单加入游戏，按 **F1** 查看带宽、节省率和本机编解码耗时。显示「双向压缩」即已生效。

## 联机支持

- **独立服和局域网** 支持 Lidgren UDP，IP、域名和邀请沿用游戏原有解析。
- **Steam 好友房间（实验性）** 远端玩家逐个协商 P2P 压缩。房主本机连接走原版管道。双账号公网联机待验证。
- **混合房间** 未协商的玩家使用原版编码，可与启用压缩的玩家同时在线。

F1 小窗跟随游戏语言，每秒刷新。服务端默认每 60 秒汇总一次。可在游戏目录的 `ZstdNet.xml` 调整开关及间隔。

独立服可将 `ZstdNet.xml` 中的 `<AdaptiveEventRetries enabled="false" />` 改为 `true` 并重启，减少重复实体事件重发。此实验功能在丢包时可能增加同步等待，默认关闭。

[配置、构建与测试记录](docs/technical.md) · [MIT 许可证](LICENSE)
