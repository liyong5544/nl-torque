# NL 扭矩检测系统 V4

共用网页、业务后端和按平台装配的设备实现。详细实现状态和已知缺项见 [业务实现核对](docs/业务实现核对.md)。

## 当前目录

- `host/`：唯一启动入口，识别目标平台并装配服务。
- `api/`：HTTP 接口与请求／响应，`routes/` 按业务分文件。
- `core/devices/`：公共设备接口及扭矩处理算法。
- `core/workflows/torque_tests/`：手动／自动测试、产品结果、曲线、统计、报告与归档。
- `core/workflows/inspection/`：日常点检、每日结果、产线进度、表格与归档。
- `core/workflows/tool_management/`：普通扭矩和点检工具管理、类型及导入。
- `core/workflows/calibration/`、`scanner/`、`alarms/`：传感器配置／标定、扫码、报警。
- `core/workflows/common/`：仍被使用的业务共享机制和接口分发。
- `core/catalog/`、`storage/`、`reporting/`、`accounts/`、`common/`：数据模型、持久化、格式渲染、账号、时间与单位。
- `platform/win/`：Windows 工位启动、采集、原生窗口和报表。
- `platform/mac/`：macOS 预览启动与服务装配。
- `platform/linux/`：Linux／树莓派设备实现与共用界面本机运行包脚本（当前禁用设备）。
- `web/`：共用网页；`tests/`：针对性回放和接口检查；`docs/`：当前结构与实现说明。
- `data/`：运行数据，清理和构建时不得当作生成缓存删除。

旧 WPF/v2 源码副本、重复 Windows 启动项目、废弃表格导出及项目内迁移备份已清理。旧源码和备份的恢复档案存放于项目外，见 [清理记录](docs/清理记录.md)。本机 `.dotnet-sdk`、`.nuget` 和 `.dotnet-state` 用于开发构建，保留。

## 启动与构建

默认编译与测试输出位于项目根目录的 `build/dotnet/`，Windows 原生构建位于 `build/native/`，默认运行包位于 `build/packages/`。可通过构建参数指定其他输出目录。已有旧输出目录保留。

macOS 从项目根目录运行 `./platform/mac/start.sh`，启动预览并打开默认浏览器。Linux 开发构建使用对应架构的 .NET 10 SDK：

```sh
dotnet run --project host/Nl.Torque.Backend.csproj
dotnet publish host/Nl.Torque.Backend.csproj -r linux-arm64 --self-contained false
```

Linux 与 macOS 可通过浏览器访问 `http://127.0.0.1:18766/`，服务仅监听本机。Windows 通过完整运行包中的 **NL Torque V4.exe** 启动工位模式。Windows、Linux 分别引用自己的平台项目；macOS 提供无硬件开发方式。默认构建输出按平台隔离。

Windows 原生库需独立构建，方法见 [原生采集说明](platform/win/torque/native/README.md)。宿主将匹配的 `nl_acquisition.dll` 和 `pci_zecm.dll` 放入 `platforms/windows/native/`。SDK 不代替主站卡系统驱动安装。完整Windows宿主构建在缺少原生封装库时会停止；打包脚本先构建原生库，再发布宿主。

GitHub云端编译入口为 `.github/workflows/build-windows.yml`，通过Windows构建机调用完整打包脚本，并提供包含EXE、采集依赖、网页与PDF组件的运行包下载。仓库根目录与使用步骤见 [Windows构建与启动](platform/win/README.md#github-actions-云端编译)。

## 数据与功能边界

- 手动测量实时显示曲线，单次完成不入库、不写正式测量归档；自动模式保存结果及完整曲线。
- 点检仍采用三次合格完成规则，数据库保存完成的点检结果。
- 油压脉冲功能已归档。V4 保留已有档案和测量记录的识别与存储兼容，普通测量、点检和报表使用各自的业务入口。
- Windows 设备、树莓派串口、完整界面和 PDF 视觉版式尚未正式验收。本项目没有自动部署或现场重启步骤。
- 账号和业务数据库统一使用安装目录下的 `data`；曲线／报告统一位于 data 内，不指向 v2 现场数据。清理操作不删除这些数据。
- 首次账号初始化沿用现有默认工程师账号 `nl`／`123`；已有账号不会重置。

## 工具与曲线数据

运行数据目录由 `NL_V3_DATA_DIR` 指定，默认是程序所在目录的 `data`。下列路径相对于其中的 `settings/`。

| 文件或目录 | 用途 |
| --- | --- |
| `tool-types.json` | 工具类型 ID、类型名称、图片引用和创建时间 |
| `calibration.json` | 扭矩传感器档案、标定系数和标定点 |
| `tools.db` | 扭矩工具和点检工具共用 `tools` 表，产线使用 `production_lines` 表 |
| `images/` | 自定义及默认工具类型图片 |
| `curve-png/` | 从历史曲线分析界面保存的 PNG |
| `history/history-*.db` | 历史测试记录和完整采样曲线，按 SQLite 分片保存 |

首次启动会复制已有工具档案、工具类型和上传图片，并迁移 `config/calibration.yaml`。没有旧标定文件时，未迁移过的安装从旧 SQLite 中读取标定数据。旧文件保留，历史分片沿用原路径。自动测试的 CSV 归档和每日表格统一迁入 data，保留原保存天数。

## 针对性检查

```sh
dotnet run --project tests/business/BusinessChecks.csproj -- --workflow-only
dotnet run --project tests/business/BusinessChecks.csproj -- --torque-persistence-only
dotnet run --project tests/api/ApiChecks.csproj
```

这些检查使用临时数据或假设备；通过不代表现场硬件验收通过。

### data 整体迁移

V4 业务数据统一归入 data：`settings/` 保留传感器、工具类型、工具档案及历史分片；`settings/images/` 保存自定义及默认图片；`accounts/` 保存账号；`curve/` 保存结果与原始曲线；`扭矩工具/`、`点检/` 保存归档报告；`license.lic` 保持原授权校验。

安装器固定在自身所在目录下创建 `NLTorqueV4/`，所有程序文件和运行数据保存在该目录。Windows 所有运行包均使用程序所在目录的 `data/`，安装器会预先创建 data 和各业务子目录。WebView2 缓存及授权保护状态也存放于 data/runtime。首次启动兼容迁入旧 AppData 数据、`data-from-v3`、`store-v2`、旧账号及图片，并将原曲线设置指向的外部数据复制到 data；原件保留。内容不同的同名文件会中止迁移并报告冲突，外部曲线目录不可访问时需先处理，不会直接当作空数据启动。迁移标记防止后续启动再次导入旧数据。

目录配置使用相对路径，界面不再允许将曲线和归档单独保存到 data 外。迁移时先正常退出两台电脑的 V4（包括后台），备份目标电脑原 data，再复制完整 data；不要混合两台设备的数据目录。新电脑仍需安装程序和驱动，核对硬件及许可证，复制 data 不改变机器码校验。

局部迁移检查：`.dotnet-sdk/dotnet run --project tests/portable/PortableChecks.csproj`。
