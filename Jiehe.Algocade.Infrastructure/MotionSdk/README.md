# 运动控制运行库

- `zauxdll.dll`、`zmotion.dll`：沿用原运动控制卡版本的厂家 x64 DLL。
- `msvcr100.dll`：`zmotion.dll` 导入的 Microsoft Visual C++ 2010 x64 运行库，随包置于同目录；复用本项目已交付的 V69 包中的文件，无需客户单独安装该项运行库。

`msvcr100.dll` 文件版本 `10.00.40219.332`，PE Machine `0x8664`，复制时 Authenticode 为有效的 Microsoft Corporation 签名。SHA-256：

```text
F4994B634E081ED1BB374480C9D70E01BA5F17C07806FE0C5360D33DF019E324
```

源文件来自工作区历史发布 `publish/20260923_153201_v69_稳定算法对照版/msvcr100.dll`；文件现已纳入本仓库，后续构建无需访问该历史目录。`MotionSdk/*.dll` 为发布资源，本文档不复制至客户发布目录。
