# 7-Zip 附带工具来源与许可证

HD2Mimnt 在模组导出的 7z 写入路径随包分发官方 7-Zip 命令行二进制，按目标平台只复制对应平台的二进制：

| 平台 | 随包文件 | 版本 | 来源 | 许可证文本 |
| --- | --- | --- | --- | --- |
| Windows | `Tools/7zip/7za.exe` | 26.04 x64（7-Zip Extra） | <https://github.com/ip7z/7zip/releases/download/26.04/7z2604-extra.7z> | `src/HD2Mimnt.Infrastructure/Tools/7zip/License.txt`（未修改） |
| Linux | `Tools/7zip/7zz` | 26.04 x64（7-Zip for Linux） | <https://github.com/ip7z/7zip/releases/download/26.04/7z2604-linux-x64.tar.xz> | `src/HD2Mimnt.Infrastructure/Tools/7zip/License.linux.txt`（未修改，副本见本目录 `7zip.LICENSE.txt`） |

- 项目与源码：<https://www.7-zip.org/>、<https://github.com/ip7z/7zip>
- 许可证：7zz/7za 主体为 GNU LGPL 2.1+，部分代码为带 unRAR 限制的 LGPL、BSD 3-clause、BSD 2-clause；完整条款见对应 `License*.txt`。
- 校验和（SHA-256）：
  - `7za.exe`：`15D4C788C148E3677E2FC1C4A01F191FB6669EBA4F6ACF8A465F0F1A6F1E1260`
  - `7zz`：`d1bc79f00e9815b24048ab167690bdd1dbc387de7dbc47e8d75d68689e49cf4f`
  - 官方发布包 `7z2604-linux-x64.tar.xz`：`fc0327ba27e89bd086cf426dff17d77de582953cdbbc10a6576540a06853ffcd`

Linux 目标在分发时须保留 `7zz` 的可执行位（Git 索引以 100755 记录）；运行时 `SevenZipToolLocator.EnsureExecutable` 也会在权限位丢失时补上执行位。Linux 用户若使用不带二进制的手工构建，可在 `PATH` 安装 `7zz`/`7z`（Ubuntu/Debian `7zip` 或 `p7zip-full`）作为回退。
