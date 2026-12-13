<img src="iLearn/Assets/Caption.png" alt="课笺图标" width="80" />

# 课笺 Caption

「学在吉大」的非官方桌面客户端。相比现有其他仓库：
- 支持了扫码登录功能。
- 课程录播下方有即时字幕，切换课件机位时保留视频控件。
- 针对莫名其妙没有字幕的课程，提供下载录音、按需裁减音频，调用语音识别模型生成带时间戳的 SRT 字幕和 TXT 文稿的功能。
- 搜索字幕内容，快速找到老师提及的考点，支持点击字幕跳转对应帧。(疑似最大的用处)

## 运行示例

[![在播放器中搜索“背景”，定位到 25:12 的讲解](docs/screenshots/player.png)](docs/screenshots/player.png)

| 课程录播 · 选择课次并批量下载 | 音频库 · 对照课件分割录音、跳过课间 |
| :---: | :---: |
| [![勾选两节录播，查看各课次的下载和转写状态](docs/screenshots/recordings.png)](docs/screenshots/recordings.png) | [![在波形上跳过 8 分钟课间，保留 4 段录音](docs/screenshots/audio-editor.png)](docs/screenshots/audio-editor.png) |
| **任务中心 · 查看转写进度、导出字幕** | **语音识别配置 · 查看额度、填写密钥** |
| [![查看分段识别进度和合并后的字幕，导出 TXT 或 SRT](docs/screenshots/transcription.png)](docs/screenshots/transcription.png) | [![腾讯云语音识别的额度说明和密钥填写位置](docs/screenshots/speech-settings.png)](docs/screenshots/speech-settings.png) |

截图中的录播、课件和字幕均为示例内容。点击图片可查看原图。

## 安装与使用

在本仓库的 **Releases** 页面下载对应系统的发布包。项目依赖.NET 8，安装包已自带。仅在windows端验证可运行性。

| 系统          | 下载与启动                                                                                     |
| ----------- | ----------------------------------------------------------------------------------------- |
| Windows x64 | 推荐运行 `Caption-v*-win-x64-setup.exe`。免安装版请完整解压 `win-x64.zip` 后运行 `Caption.exe`。已包含 LibVLC。 |
| macOS       | Apple 芯片选 `osx-arm64`，Intel 选 `osx-x64`。打开未签名的 DMG，将 Caption 拖入「应用程序」。播放需安装对应架构的 VLC。     |
| Linux x64   | 安装 DEB，或解压 `linux-x64.tar.gz` 后运行 `./Caption`。播放需安装 LibVLC 及播放插件。                         |

使用「智慧吉大」微信扫码（登录延迟约1-10s不等）或账号密码登录，进入「我的课程」，选择课程和课次后点击「播放」。按空格暂停或继续，按 `Ctrl+B` 收起侧栏。

## 音频与字幕

观看录播和使用网站已有字幕无需 Python 或语音识别密钥。裁剪需要 FFmpeg。语音识别需要 Python 和识别服务。Windows 用户装好 Python 后，可在 `Caption.exe` 所在目录打开终端，一次安装转写依赖和 FFmpeg。

```powershell
python -m pip install -r .\Speech\requirements-cloud.txt
```

| 服务商 | 识别接口 | 个人免费额度 | 企业免费额度 | 有效期 |
| :--- | :--- | :---: | :---: | :---: |
| [腾讯云](https://cloud.tencent.com/document/product/1093/35686) | 录音文件识别普通版 | 10 小时/月 | 10 小时/月 | 每月刷新 |
| [腾讯云](https://cloud.tencent.com/document/product/1093/35686) | 录音文件识别极速版 | 5 小时/月 | 5 小时/月 | 每月刷新 |
| [百度智能云](https://cloud.baidu.com/doc/SPEECH/s/Wl9mh4doe) | 中文音视频字幕转写 | 10 小时 | 10 小时 | 一次性领取，永久有效 |
| [百度智能云](https://cloud.baidu.com/doc/SPEECH/s/Wl9mh4doe) | 普通话短语音识别 | 50,000 次 | 100,000 次 | 一次性领取，永久有效 |
| [讯飞开放平台](https://www.xfyun.cn/services/asr_standard) | 录音文件转写标准版 | 5 小时 | 50 小时 | 以领取页面为准 |
| 本地识别 | Whisper 兼容接口 | 无限制 | 无限制 | 自行部署 |


在「设置 → 语音识别配置」中选择腾讯云、百度、讯飞或自行部署的本地服务（仅验证了腾讯云接口）。分段、时间轴和本地接口配置见[使用指南](docs/audio-workflow.md)（此文档gpt生成未修改，防御性修辞过多建议直接喂给ai配置）。

## 从源码构建

安装 .NET 8 SDK，在仓库根目录执行 `dotnet run --project iLearn/iLearn.csproj`。Windows 下运行 `./scripts/package/windows.ps1` 可生成 ZIP，装有 Inno Setup 6 时同时生成安装程序。输出位于 `artifacts/package/`。

## 来源与许可

本项目的登录处理和页面设计参考 [wzyyyyyyy/iLearn](https://github.com/wzyyyyyyy/iLearn) ，代码沿用 [MIT 许可证](LICENSE.txt)。第三方组件见 [NOTICE.txt](NOTICE.txt)。请仅处理有权访问和使用的课程内容。
