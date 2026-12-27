<p align="center">
  <img src="assets/logo.png" width="80" alt="">
</p>

<h1 align="center">HoYo Shared · 米游资源管理器</h1>

<p align="center">
  在同一款游戏的多个区服之间共享静态资源，减少磁盘占用。
</p>

<p align="center">
  <strong><a href="https://github.com/freebird04551/hoyo-shared/releases/latest">下载正式版（Windows x64）</a></strong> ·
  <a href="#支持游戏">支持游戏</a> ·
  <a href="#开始使用">开始使用</a> ·
  <a href="#日常使用">日常使用</a> ·
  <a href="#问题反馈">问题反馈</a> ·
  <a href="LICENSE">仅限非商业使用</a>
</p>

<p align="center">
  <img src="assets/setup.png" width="560" alt="原神双服配置示例，已选择官服和国际服，B 服留空，下方显示运行日志和检查软件更新入口">
  <br>
  <sub>原神官服与国际服的目录配置示例</sub>
</p>

## 支持游戏

HoYo Shared 适用于 Windows 10 / 11 x64，通过 NTFS 硬链接共享内容相同的静态资源。各服的程序、配置和登录组件保持独立。

| 游戏 | 可同时维护的区服 |
| :--- | :--- |
| <img src="assets/games/genshin.png" width="24" align="middle" alt=""> 原神 | 官服、国际服、B 服 |
| <img src="assets/games/starrail.png" width="24" align="middle" alt=""> 崩坏：星穹铁道 | 官服、国际服、B 服 |
| <img src="assets/games/zzz.png" width="24" align="middle" alt=""> 绝区零 | 官服、国际服、B 服 |
| <img src="assets/games/honkai3.png" width="24" align="middle" alt=""> 崩坏3 | 官服、欧美服、日服、韩服、东南亚服、繁中服 |
| <img src="assets/games/petitplanet.png" width="24" align="middle" alt=""> 星布谷地 | 官服、国际服 |

## 开始使用

从 [GitHub Releases](https://github.com/freebird04551/hoyo-shared/releases/latest) 下载 `HoYoShared.exe`，无需另行安装 .NET。首次配置前，请确保至少有一个已完整安装的游戏客户端。

1. 退出游戏和启动器。在 HoYo Shared 中选择游戏，指定各服主程序所在的目录。**不维护的区服请留空**，选择空目录会触发安装提示。
2. 为每款游戏新建一个空文件夹作为资源目录，确保它与该游戏的所有客户端位于**同一 NTFS 分区**。
3. 依次点击「保存目录」和「检查并更新」。更新完成后，从原入口启动游戏。

> **更新时不备份游戏资源，无法回退。** 若更新中断，请保留原目录，保持游戏和启动器关闭，重新点击「检查并更新」以继续修复。

<details>
<summary>下载文件校验</summary>

程序未签名。请在下载目录打开 PowerShell，运行 `Get-FileHash .\HoYoShared.exe`。如需校验 ZIP，请将命令中的文件名替换为压缩包名称。若计算结果与同一发布页的 `SHA256SUMS.txt` 记录不符，请勿运行。

</details>

## 日常使用

| 功能 | 用途 |
| :--- | :--- |
| 检查并更新 | 更新游戏、修复文件和恢复共享 |
| 本地检查 | 按上次保存的资源清单快速检查文件 |
| 完整校验 | 重新读取文件，检查内容是否损坏 |
| 实际磁盘占用 | 统计游戏、共享资源和缓存的磁盘占用，共享文件仅计算一次 |
| 清理下载缓存 | 释放缓存空间，保留断点续传记录 |

程序优先复用本地文件，缺失的公共资源优先从官服下载。

[迁移与续传](docs/upgrade.md) · [卸载与清理](docs/uninstall.md) · [命令行](docs/command-line.md)

## 问题反馈

通过 QQ 群 **1139914486** 或 [GitHub Issues](https://github.com/freebird04551/hoyo-shared/issues/new?template=bug.yml) 反馈问题时，请注明游戏名称、区服和问题现象。提交截图或日志前，请遮盖账号和个人路径。

<a href="assets/qq-group.jpg"><img src="assets/qq-group.jpg" width="200" alt="HoYoShared 反馈群二维码，点击查看原图"></a>

---

[工作原理](docs/architecture.md) · [开发与构建](docs/development.md) · [测试与发布](docs/release-acceptance.md) · [第三方声明](THIRD_PARTY_NOTICES.md)

本项目采用[非商业使用许可](LICENSE)。允许非商业使用、修改和分发，**禁止用于任何商业用途**。

本项目由个人独立开发，与米哈游、HoYoverse 无隶属关系。游戏图标归各自权利人所有。
