# 树莓派共用界面预览

Windows、Ubuntu 和树莓派使用同一份 `web/index.html`、公共 API 和 core 业务，不单独维护树莓派页面。

当前先提供本机界面预览：启动参数 `--ui-only` 禁用采集、扫码、脉冲及报警设备，不生成模拟测试结果。树莓派设备接口和 PDF 输出尚未接入，当前包不用于硬件测量验收。

## 运行

下载并解压 `build/packages/nl-torque-ui-linux-arm64.tar.gz` 到 64 位树莓派 Linux 桌面系统。在解压目录的终端运行 `./open-ui.sh`；或运行 `./start.sh`，再在浏览器访问 `http://127.0.0.1:18766/`。初始账号为 `nl`，密码为 `123`。

包内包含 .NET 运行时，无需另装 .NET；仍需要系统自带或已安装的浏览器和 Linux 基础运行库。Ubuntu x86_64 电脑需要另打 `linux-x64` 包，不能使用 ARM64 包。

账号、数据库和上传文件默认保存在 `~/.local/share/NL/TorqueV3`（遵循 `XDG_DATA_HOME`），可用 `NL_V3_HOME` 修改；升级时保留该数据目录。程序仅监听本机，不依赖 Windows 或 SSH。端口被占用时直接报错，不停止已有进程。

## 打包

在项目根目录运行：

```sh
./platform/linux/package.sh linux-arm64
# Ubuntu x86_64：
./platform/linux/package.sh linux-x64
```

打包脚本拒绝覆盖已有压缩包。`portable/` 保存运行包脚本，页面直接从公共 web 目录发布。`RaspberryPiPlatformServices.cs` 保留未来硬件装配入口；当前预览通过 `UiOnlyPlatformServices` 禁用设备。

已移除原先依赖 Windows SSH 隧道的源码启动脚本，没有修改任何实际机器上的服务。ARM64 包只完成交叉构建和包内容核对，尚未在树莓派实机验证。
