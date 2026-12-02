# 扭矩读取与处理

AcquisitionAdapter.cs 和 ISensorHardware.cs 定义平台无关接口；平台实现通过样本和状态提供数据。algorithms 包含既有移动平均、最大值及第一峰值算法，CalibrationFitter 负责标定拟合，SensorLiveBuffer 提供同源样本的显示缓存。

Windows 实现在 platform/win/torque，继续使用当前 AcquisitionService 与原生 DLL；树莓派真实扭矩采集尚未接入。标定点采集流程位于 core/workflows/calibration，测试流程位于 core/workflows/torque_tests 和 inspection。接口、源码或编译通过不代表设备已连接或硬件验收通过。
