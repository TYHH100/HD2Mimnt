# filediver

- Author: Filediver contributors (xypwn).
- Project: https://github.com/xypwn/filediver
- License: BSD-3-Clause，未修改的许可证全文见 [LICENSE.txt](LICENSE.txt)。
- 核对提交：`ad9e70aad3c45b7bfc74df2510f5dafd3d39c9f6`（`master`，2026-12-15）。
- 上游许可证原文：https://raw.githubusercontent.com/xypwn/filediver/master/LICENSE

使用范围：设置页“更新护甲套装索引”从上游 `datalibrary/generated_customization_armor_sets.dl_bin` 下载并缓存解密后的护甲套装数据，供模型预览解析护甲与头盔的 Unit 归属；模型预览的原版模型参考读取（Unit 头部偏移、MeshInfo/LOD 分组与 VertexFormat 字段说明）亦以上游格式文档为参考。运行时数据缓存到用户目录，不内嵌或随包分发。

只读取上游公开的数据文件与格式说明，未复制上游 Go 源代码；资源解析与预览逻辑均由本项目独立实现。
