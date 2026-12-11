# 命令行

游戏标识：genshin、starrail、zzz、honkai3、petitplanet。可省略 --game，通过资源目录的配置判断游戏；显式指定时必须与配置匹配。

~~~powershell
HoYoShared.exe --game starrail --detect --output detection.json
HoYoShared.exe --root "D:\HoYoShared\Games\StarRail" update
HoYoShared.exe --root "D:\HoYoShared\Games\StarRail" check --output check.json
HoYoShared.exe --root "D:\HoYoShared\Games\StarRail" verify --output verify.json
HoYoShared.exe --root "D:\HoYoShared\Games\StarRail" usage --output usage.json
HoYoShared.exe --root "D:\HoYoShared\Games\StarRail" clear-cache
HoYoShared.exe --root "D:\HoYoShared\Games\StarRail" probe --output official.json
HoYoShared.exe --root "D:\HoYoShared\Games\StarRail" preflight --output preflight.json
HoYoShared.exe --root "D:\HoYoShared\Games\StarRail" detach-plan --output detach-plan.json
HoYoShared.exe --root "D:\HoYoShared\Games\StarRail" detach --output detach-result.json
~~~

- update：检查更新并整理共享资源。
- check：按已保存清单检查本地文件，可复用校验缓存。
- verify：重新读取文件并校验内容。
- usage：按真实文件标识去重统计占用。
- clear-cache：删除识别出的已校验下载块。
- probe：读取官方在线清单和缓存元数据。
- preflight：离线检查目录写入、硬链接、目录切换权限及基本可用空间；只创建并清理临时探测文件，不更新客户端资源。
- detach-plan：估算恢复独立文件的数量及额外空间，不复制客户端文件。
- detach：恢复为独立文件，保留客户端内容与路径，允许取消后重试；详见 [停止共享](stop-sharing.md)。

命令行输出详细 JSON，可用 --output 保存。失败返回非零退出码；每次仅接受一个操作。游戏启动等已移除的命令不再支持。
