# 命令行

游戏标识：genshin、starrail、zzz、honkai3、petitplanet。可省略 --game，通过资源目录的配置判断游戏；显式指定时必须与配置匹配。

自动识别输出游戏标识、资源目录、各服目录、现有配置状态及必要提示。

~~~powershell
HoYoShared.exe --game starrail --detect --output detection.json
HoYoShared.exe --root "D:\HoYoShared\Games\StarRail" update
HoYoShared.exe --root "D:\HoYoShared\Games\StarRail" check --output check.json
HoYoShared.exe --root "D:\HoYoShared\Games\StarRail" verify --output verify.json
HoYoShared.exe --root "D:\HoYoShared\Games\StarRail" usage --output usage.json
HoYoShared.exe --root "D:\HoYoShared\Games\StarRail" clear-cache
~~~

- update：检查更新并整理共享资源。
- check：按已保存清单检查本地文件，可复用校验缓存。
- verify：重新读取文件并校验内容。
- usage：按真实文件标识去重统计占用。
- clear-cache：删除识别出的已校验下载块。

更新时会自动检查目录权限、硬链接和可用空间，无需单独执行预检。

命令行输出详细 JSON，可用 --output 保存。失败返回非零退出码；每次仅接受一个操作。游戏启动等已移除的命令不再支持。
