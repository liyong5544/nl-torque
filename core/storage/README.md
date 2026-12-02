# 数据存储

保留 SQLite 工具档案、传感器参数、历史分片、点检结果和曲线暂存／落盘实现。测试状态机、点检业务、滤波及 Excel 已分别迁出到 core/workflows、core/devices 和 core/reporting；共享数据模型位于 core/catalog。

本轮不修改数据库表、迁移版本或曲线格式，不访问现场数据库。存储成功不代替设备参数写入和回读确认。当前与其他公共模块一起编译为 core/Nl.Torque.Core.csproj。
