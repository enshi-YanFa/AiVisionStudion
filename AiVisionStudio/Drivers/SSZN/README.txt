深视 SR7Link x64 采集运行文件

来源：本机厂家 SR_DEMO2.0 / SR7Link / x64。
SR7Link.dll SHA256: 16CE6456DE5A9C43C24464CA491F32C154F9D3AAB593950CB7BE56858F1C10B9
frequency.ssp SHA256: DC09D6799EC7B3307032DDDBD3B1525004D096641EFFD46CABBFF201FC338603

这两个文件为厂家运行文件，非本项目自有算法源码。
依赖 Microsoft Visual C++ 2013 Redistributable (x64)：MSVCP120.dll、MSVCR120.dll。
SDK 由绝对路径延迟加载，不使用深视设备时无需打开或初始化控制器。
frequency.ssp 由项目构建/发布复制到宿主 EXE 目录，SR7Link.dll 放在 Drivers/SSZN。
如果更新厂家SDK，请同时更新配套frequency.ssp，并进行真实控制器采集验证。
