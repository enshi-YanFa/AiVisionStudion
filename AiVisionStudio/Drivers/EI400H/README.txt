睿控 EI400H 视觉分选 SDK

此目录仅放飞拍包 EI400H_1104100133_64bit_dll 内的原始 PLT.dll。
平台为 Windows x64。此文件在本机的 SHA-256 为
841E3F8E3CE9A277D9E10DEC3AAAA97A19D0536F80091DA25209589A08E837C8

校验值用于识别已核对的本地版本。更换 SDK 时需重新核对厂家配套的 PLT.h、结构体布局、
分选接口及固件版本，再更新软件和离线测试。避免使用通用 MOTION 或 0125 的同名文件。
本程序按应用目录下 Drivers/EI400H/PLT.dll 的绝对路径加载。仅在明确请求联机时开卡。
Plt_CardClose 关闭本进程卡会话，因此一次只打开一张卡，选用一组分选接口。

厂家资料入口 http://www.r-control.com.cn/about/17
产品介绍 http://www.r-control.com.cn/ProDetail.aspx?ProId=25
厂家 DLL 的使用和再分发须遵守供应商许可。对外交付前请核实授权。
