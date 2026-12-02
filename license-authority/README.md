# 开发者密钥与签发记录管理

独立 .NET 10 网页与命令行工具，项目为 `license-authority/LicenseAuthority.csproj`。
从 V4 根目录运行 `.dotnet-sdk/dotnet run --project license-authority/LicenseAuthority.csproj -- <命令及参数>`。

## 正式文件位置

| 用途 | 本机位置 |
| --- | --- |
| 加密私钥 | `/Users/liyong/obsidian/工作/项目/2026-扭力/nl_project_v4/license-authority/private/signing-key.encrypted.json` |
| 加密私钥独立副本 | `/Users/liyong/.local/share/nl-torque-license-backup/signing-key.encrypted.json` |
| 自动生成的加密口令 | `/Users/liyong/.config/nl-torque-license-authority/signing-key.password` |
| CSV 签发记录 | `/Users/liyong/obsidian/工作/项目/2026-扭力/nl_project_v4/license-authority/private/records/issuance.csv` |
| 客户软件内嵌公钥 | `core/licensing/trusted-public-keys.json` |

主目录、备份和口令位于三个目录，当前均在同一台 Mac 的磁盘上。
恢复需要加密私钥及口令，两者应分别保管并另行建立异地备份。
开发者工程独立于客户 host 的项目依赖，加密私钥和签发记录位于 V4 的 license-authority/private，口令和密钥备份保存在项目外。
private 目录已加入版本控制及开发者工程默认文件的排除规则。

## 加密规则

正式种子使用系统密码学随机数生成器产生，Ed25519 种子为 32 字节。
加密口令由 48 个随机字节生成，Base64 保存。
密钥派生使用 PBKDF2-HMAC-SHA256，600,000 次迭代，16 字节随机盐，派生 32 字节密钥。
私钥种子使用 AES-256-GCM 加密，12 字节随机 nonce，16 字节认证标签。
版本、密钥编号和公钥纳入 GCM 关联数据，解密后重新计算公钥并核对。
文件写入临时文件、flush 后以禁止覆盖的方式移动到目标。
Mac 私密目录权限为 700，密钥及口令文件权限为 600。

## 命令

参数中的路径包含空格时需要使用 shell 引号。

- `initialize <密钥主目录> <密钥备份目录> <口令文件> <公钥JSON文件>` 生成并加密保存密钥，复制备份并解密校验，更新客户公钥集合。重复执行沿用已有密钥和口令，备份不一致时报错。更新公钥后重新构建客户软件。
- `check <密钥主目录> <口令文件>` 解锁私钥，签名内存自检数据，使用软件内置公钥验签。自检数据仅保留在内存。
- `issue <密钥主目录> <口令文件> <客户名称> <机器码> <许可证输出目录>` 默认签发永久授权、三个功能。先在 CSV 中保存客户、机器码、授权编号、密钥编号、时间、功能、许可证文件名、SHA-256 和原始 .lic 文件的 Base64，再导出许可证。CSV 使用 UTF-8 BOM，支持中文及带逗号、引号、换行的字段。保存采用进程间文件锁与临时文件原子替换。已提交的授权编号先输出到终端，文件导出失败时可以重新导出。
- `list <密钥主目录>` 查询历史签发记录。
- `export <密钥主目录> <授权编号> <目标文件.lic>` 校验归档文件 SHA-256 后重新导出，已有文件会触发错误。
- `backup-records <密钥主目录> <新备份文件.csv>` 在文件锁内复制 CSV 一致性快照，目标文件需要尚不存在。

每次正式签发后应备份签发记录。密钥生成不自动签发客户许可证。
许可证到期规则沿用协议定义，依赖本机时间。

首次打开旧记录目录时自动将 issuance.sqlite3 转为 issuance.csv，并保留旧数据库。后续签发、查询、导出及备份以 CSV 为准。

## 网页签发工具

Windows、macOS、Linux 均使用本机浏览器访问本机 .NET 10 服务。开发启动需要对应平台的 .NET 10 SDK。
macOS 可双击 `license-authority/start-web.command`，Windows 可双击 `start-web.cmd`，Linux 执行 `./license-authority/start-web.sh`。
启动后自动打开 http://127.0.0.1:18767/，在启动终端按 Ctrl+C 停止服务。重复启动同一私密目录的签发工具时，会直接打开已运行的网页。端口被其他程序占用时会提示更换端口。
也可从 V4 根目录运行以下命令。

```sh
./.dotnet-sdk/dotnet run --project license-authority/LicenseAuthority.csproj -- serve
```

安装系统 SDK 的电脑可将上述 `.dotnet-sdk/dotnet` 替换为 `dotnet`。
首次还原 NuGet 依赖需要联网，构建后可以通过 `dotnet license-authority/bin/Debug/net10.0/LicenseAuthority.dll serve <私密目录> <口令文件>` 离线运行。
跨平台迁移时携带工具源码、private 目录及另外保存的口令文件，在目标系统安装 SDK 并重新构建。

- 网页默认永久授权，可选择 7 天、30 天或 365 天，固定授权全部功能，无须勾选。
- 私钥由后端从 private/signing-key.encrypted.json 加载。默认尝试读取用户目录 `.config/nl-torque-license-authority/signing-key.password` 自动解锁，缺少口令文件时可以在网页输入口令或选择口令文件。
- 私钥锁定后会清除后端持有的明文种子，再次签发需要解锁。
- 每次签发先保存 CSV，再提供下载。签发请求重试沿用同一授权编号，下载失败可从记录重新导出。
- 签发记录支持客户、机器码和授权编号搜索，以及原始 .lic 和 CSV 下载。
- 换卡重签会预填客户，要求输入新的机器码，并生成新的授权编号。原记录保留，原离线许可证继续按原期限有效。
- 网页服务仅监听本机回环地址，使用本机会话令牌和来源校验保护签发请求，静态文件目录仅包含 wwwroot。

`serve <私密目录> <口令文件> <端口>` 支持指定工作目录、口令文件和端口，默认端口 18767。
公钥内嵌后的客户软件仍可识别此前签发的 7 天许可证。`CreateSevenDay` 工厂方法保留原有语义，网页与 CLI 正式签发默认永久授权，7 天限时授权可在网页中明确选择。客户未导入正式许可证时，自首次成功识别采集卡起自动获得 7 天试用。

## 统一授权与自动备份

网页与命令行签发均固定包含全部功能。后端忽略旧客户端传入的功能选择，当前签名入口拒绝部分功能的许可证。有效的历史许可证在更新后的客户软件中统一开放全部功能。
每次签发提交 CSV 后，自动在 `private/records/backups` 保存按 SHA-256 命名的完整 CSV 快照。
备份失败时明确提示签发记录已保存，使用同一请求重试会补做备份，并沿用原授权编号。
CSV 新增最后一列“原授权编号”，换卡重签会填写该字段。原有十列 CSV 和旧 SQLite 记录仍可读取。
签发记录页可按原授权编号搜索，并显示换卡来源。

记录页的“恢复备份”列出本机自动快照，确认恢复后重新校验 CSV 摘要和每份许可证签名、客户、机器码、期限及功能。
恢复前的当前文件会原样保存为 `pre-restore-*.csv`，包括当前 CSV 已经损坏的情况。
备份属于同机副本，另行复制备份目录及密钥资料到独立介质仍有必要。

SQLite 原生依赖使用 SQLitePCLRaw.bundle_e_sqlite3 3.0.5，当前解析并实际测试的 SQLite 为 3.53.4。
客户运行包和签发工具均需要重新构建以携带新的原生库。离线构建源也需要包含这些新增依赖。
