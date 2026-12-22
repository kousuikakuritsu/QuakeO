# QuakeO 本地化

`Strings.resx` 是默认资源，保留当前中文界面和 JMA 日文显示。构建时 MSBuild 会生成强类型的 `QuakeO.Localization.Strings`，无需提交生成的 C# 文件。

## 新增语言

1. 在本目录创建 `Strings.en.resx`、`Strings.ja.resx` 或 `Strings.zh-Hant.resx` 等文件。可以复制默认文件，也可以只保留已翻译的条目。
2. 保留 `data` 的 `name`，翻译 `value`。尚未翻译的条目请删除整个 `data` 节点，留空会显示空字符串。
3. 重新构建并启动。程序使用 .NET 的 `CurrentUICulture`，按具体区域、父语言、默认资源的顺序查找。语言在启动时确定。普通构建部署时应保留语言子目录。

## 开发约定

- 新键先加入默认文件。设置项按 `Setting_分组_配置名` 命名，说明以 `Hint` 结尾。设置分类以 `Group_` 开头。
- C# 直接读取 `Strings.TrayOpen`。带参数时使用 `string.Format(Strings.Seconds, seconds)`。
- AXAML 根元素声明 `xmlns:loc="using:QuakeO.Localization"`，文本属性写作 `Text="{x:Static loc:Strings.LegendIntensity}"`。
- 译文可以调整参数顺序，保留编号和格式，例如 `{0}`、`{1:F0}`、`{0:HH:mm:ss}`。注意换行、空格和时间格式。海啸面板仍使用日本时间。
- 保留服务端原文、地名、协议匹配值、文件名、配置键和用户自定义内容。将解析后的状态映射到显示资源，避免用译文识别报文。模拟海啸的首波输入词与帮助、校验提示应同步翻译。

## 验证

在项目根目录运行以下命令。现有回归用例按默认文案校验，添加新语言后请同时核对新语言的界面布局。

```sh
dotnet build Calibration/Replay/QuakeO.Replay.csproj -c Debug
dotnet Calibration/Replay/bin/Debug/net11.0/QuakeO.Replay.dll settings
dotnet Calibration/Replay/bin/Debug/net11.0/QuakeO.Replay.dll history
dotnet Calibration/Replay/bin/Debug/net11.0/QuakeO.Replay.dll tsunami
```
