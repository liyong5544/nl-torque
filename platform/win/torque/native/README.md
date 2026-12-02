# Windows 原生采集接口

当前 v3 的独立 C 源码目录，构建使用项目内厂家 SDK。包含 FT6A/ENC4A PDO 解析、ZLG EtherCAT 主站封装、`nl_acquisition` C ABI 及 ENI/设备描述文件。源码接口保持原样。

## Windows x64 构建

在有 CMake、Visual Studio C/C++ 工具链的开发环境中，从 V4 根目录执行。默认使用项目内 `platform/win/torque/sdk/zlg` 中的 Windows x64 SDK：

```powershell
cmake -S platform/win/torque/native -B build/native/native-win -A x64 -DNL_BUILD_WINDOWS_DRIVER=ON -DBUILD_TESTING=OFF
cmake --build build/native/native-win --config Release
```

SDK 必须包含 `include/pci_zecm.h`、`include/pci_errno.h`、`shared/System64/pci_zecm.lib` 和 `shared/System64/pci_zecm.dll`；缺少文件会停止配置，不使用测试桩替代实际驱动。仍可通过 `-DZLG_SDK_ROOT="C:/SDK/zlg_sdk"` 显式指定其他匹配版本。已有构建目录若缓存了旧 SDK 路径，需显式改为项目内 SDK 路径，或使用新的构建目录。

输出包含 `nl_acquisition.dll`、配套 `pci_zecm.dll` 和默认 `default_eni.xml`。Windows 平台项目默认从 `build/native/native-win/Release/nl_acquisition.dll` 读取已构建的封装库，并将两个 DLL 复制到宿主输出的 `platforms/windows/native/`；非默认构建位置使用 `-p:NlAcquisitionDllPath="绝对路径/nl_acquisition.dll"`。宿主构建不自动编译原生库，缺少封装库时立即报错，避免生成无法采集的运行包。完整 Windows 构建可执行 `powershell -File platform/win/tools/package.ps1`，需要 CMake、Visual Studio x64 C/C++ 工具链及 .NET 10 SDK。脚本先构建原生库，再发布共用界面与后端，并检查文件完整性及 DLL 导出/依赖装载；不会启动设备或部署现场。输出目录内运行 `NL Torque V4.exe` 启动，实际采集前必须核对现场 ENI。没有自动部署或复制到现场；实际 ENI 必须与现场拓扑匹配。

## 无硬件局部检查

```sh
cmake -S platform/win/torque/native -B build/native/native-check -DNL_BUILD_WINDOWS_DRIVER=OFF -DBUILD_TESTING=ON
cmake --build build/native/native-check
ctest --test-dir build/native/native-check --output-on-failure
```

测试桩只用于测试目标，不参与生产 DLL。已在本机 Mac 编译并通过 parser_tests、master_flow_test、acquisition_adapter_test 三项检查。Windows SDK 链接、DLL 装载、实时周期、设备参数写入和回读均未在硬件上验证。
