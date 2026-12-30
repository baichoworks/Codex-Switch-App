# Codex Switch 2.1.0 · 验证记录

Windows x64，.NET SDK 6.0.408。真实 OpenAI.Codex 安装只检测了入口和窗口（ChatGPT.exe，1 个带主窗口的进程）；官方 CLI 仅使用空白临时目录。没有读取真实账号的 auth.json，也没有关闭真实客户端。

## 已执行

~~~powershell
./build.ps1 -Test
dotnet run --project tests/Checks.csproj -c Release --no-restore -p:UseSharedCompilation=false -- --cli --desktop --preview .\dist\preview.png
~~~

第一条通过 155 项并发布。第二条通过 167 项（含第一条），覆盖：

- 仅使用人工构造的无效占位数据测试单个和批量 JSON、改名文件、BOM、重复文件、旧目录、损坏文件、混合批次和数量限制。测试数据没有发往实际服务。
- 验证新目录不继承父目录 ACL、不复制相邻配置，保留源文件和默认目录；配置文件锁定导致保存失败后，回滚新增目录和登录文件。
- 单个及批量 DPAPI 加密备份、同一用户恢复、重名处理、拒绝覆盖、损坏数据拒绝、普通账号清单及本地设置不含模拟登录内容。
- 模拟 account/read 识别邮箱、工作区和套餐，导入识别不请求额度、用量和会话；模拟未登录状态、登录变化及重启失败。
- 用两个先后启动的离屏 WPF 测试进程验证关闭和重启，确认每个窗口都在对应的新导入目录中发现自己的模拟登录文件。未把测试进程结果当成官方客户端真实登录结果。
- 保留原生 CLI 空白目录的 stdio 握手、账号状态和会话查询检查。离屏预览 dist/preview.png、preview.empty.png、preview.import.png 及 preview.backup.png 使用合成数据。

测试过程中，上述第二条命令首次因锁文件用例退出 1，原始异常为 `System.UnauthorizedAccessException: Access to the path is denied.`。测试原先只捕获 IOException，已同时覆盖 Windows 的拒绝访问异常，仍要求实际保存失败且无新登录文件残留。复测通过。

## 发布校验

| 产物 | 字节 | SHA-256 |
| --- | ---: | --- |
| dist/CodexSwitch.exe | 319066 | `D83FBBCADAF6D56FCB008F4F09268DDB519D6DD1C0806A0E37C180F8CE7574AE` |
| dist/CodexSwitch-win-x64.zip | 151955 | `67878E75E86CB62DC67F8BB04A5FFE8EF8A898B9C177B07405F065F1DCAE87A6` |

ZIP 仅含 CodexSwitch.exe 和 README.md，两个条目解压流的 SHA-256 均与原件相同。

## NOT RUN · 真实登录验收

未用真实登录文件、真实服务或真实客户端验证免重复登录，也未跨用户或跨机器恢复。双击 dist/CodexSwitch.exe，导入自己的文件，核对邮箱与工作区；先保存工作，再点击「切换并重启」。在官方客户端核对实际账号。过期或撤销的登录需重新认证。

## 回滚

切回原生账号即可恢复原桌面环境。关闭管理器后将 dist/backup/CodexSwitch-v2.0.zip 解压至单独目录，可运行备份中的 dist/CodexSwitch.exe。已核对旧版 EXE 的哈希。回滚程序不会删除新账号目录和备份。
