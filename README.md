![QuakeO_banner.png](QuakeO_banner.png)
QuakeO是一个主要基于wolfx API制作的地震预警和地震信息可视化桌面应用，基于C#+Avalonia+SkiaSharp开发。
提供Windows和Linux应用程序，推荐Windows 10和Ubuntu 22.04及以上64位系统使用。其他系统可自行测试兼容性。
# 主要功能
- 接收中国地震局（CEA）、日本气象厅（JMA）和台湾中央气象署（CWA）的地震预警。
- 接收中国地震台网和日本气象厅的地震信息。
- 接收日本气象厅海啸信息。
- 显示 NIED 強震モニタ测站数据，支持混合、NIED、SREV 三种显示风格，可选择是否显示测站震度数字。
# 注意事项
- 本应用程序仅作为学习使用。
- 本应用程序使用非官方数据源，可能出现错误。一切信息请以官方发布为准。
- 本应用程序为永久免费的公益性项目，不接受任何形式的捐赠。任何以本应用程序为名义索取费用的行为均属诈骗。严禁将本应用用于商业场合。
- 按下 **F1** 打开设置面板，有新版本时可从侧栏前往 GitHub 下载。
- 按下 **F2** 查看关于页面和手动检查更新。首次打开设置或关于页面时自动检查 GitHub 最新正式版。
# 数据来源
- 通过 [Wolfx Open API](https://wolfx.jp/zh/docs/open-api) 接收地震预警（CEA/JMA/CWA）、地震信息和地震列表（CENC/JMA）及海啸信息（JMA）。
- 地震信息(JMA)：[日本气象厅](https://www.jma.go.jp/jma/index.html)
- NIED测站数据：[Yahoo! JAPAN](https://www.yahoo.co.jp/)
- 中国烈度模型的近场校准采用刘奕君、席楠、戴丹青、支明、蔡静等（2024）在[国家地震科学数据中心](https://data.earthquake.cn/gxdt/info/2024/334671846.html)发布的强震动参数数据。地图按县域内距震中最近的位置估算，所在地按实际位置估算，并采用较保守的修正量。两者都可能与台站实测值和信息卡上的最大烈度不同。
- 中国地图：[GeoJSON](https://geojson.cn/)
- 日本地图：[日本気象庁](https://www.data.jma.go.jp/developer/gis.html)（已处理敏感地区）
- 世界地图：[Natural Earth](https://www.naturalearthdata.com/downloads/10m-cultural-vectors)（China POV）
# 参考软件
- [JQuake](https://jquake.net/)
- [scratch-realtime-earthquake-viewer-page](https://github.com/kotoho7/scratch-realtime-earthquake-viewer-page)
- [TREM-Lite](https://github.com/ExpTechTW/TREM-Lite)
- [要石](https://github.com/Lipomoea/kanameishi)
# 特别鸣谢
- [Wolfx Project](https://wolfx.jp/)
- [NHK](https://www.nhk.or.jp/)
- [要石](https://github.com/Lipomoea/kanameishi)
- [Lipomoea](https://github.com/Lipomoea)
- [丿丶夜曦](https://space.bilibili.com/12982030)
- [azzbm](https://space.bilibili.com/702013828)
- 广大EEW爱好者
# 版权声明
本项目参考了以下项目的源代码。
- [要石](https://github.com/Lipomoea/kanameishi)
- [TREM-Lite](https://github.com/ExpTechTW/TREM-Lite)
- [TREM-tauri](https://github.com/ExpTechTW/TREM-tauri)
- [EarthQuakeWarning](https://github.com/kengwang/EarthQuakeWarning)
- [Zero-Quake](https://github.com/0Quake/Zero-Quake)
# 开放源代码许可
QuakeO 的源代码采用 [GNU Affero 通用公共许可证第 3 版](LICENSE)（`AGPL-3.0-only`）授权。

第三方代码、字体、地图数据等资源仍适用各自的许可条款。字体许可文件见 [Fonts](Fonts/)。
