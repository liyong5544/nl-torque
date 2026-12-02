# ZLG Windows x64 SDK

本目录保存 v3 Windows 采集构建所需的厂家 SDK 文件。原始文件来源为项目根目录下的 `主站卡 v1.6.4/Windows/examples/sdk`，复制时保留原文件内容，原目录保留。

```text
include/
  pci_zecm.h
  pci_errno.h
shared/System64/
  pci_zecm.lib
  pci_zecm.dll
```

`windows/torque/native/CMakeLists.txt` 默认从本目录读取 SDK，构建后将 `pci_zecm.dll` 复制到 `nl_acquisition.dll` 的输出目录。Windows 平台项目发布宿主时将两者放入 `platforms/windows/native/`，前提是原生封装库已按构建说明生成。

仅包含 Windows x64 构建和运行所需的上述文件，不包含 32 位或 Linux 库，也不包含主站卡的系统驱动安装包。文件来源目录的 v1.6.4 是资料包名称，不作为 DLL 自身版本号。
