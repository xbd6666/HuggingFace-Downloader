# Hugging Face 下载器

Windows 上的中文图形下载工具。粘贴公开项目的网址，勾选文件或文件夹，就能在下载前看到所需空间。适合只取一组模型权重、一个数据分区，或整个项目。

**[下载 Windows x64 免安装版](https://github.com/xbd6666/HuggingFace-Downloader/releases/latest/download/HuggingFace-Downloader.exe)**　·　[版本说明与校验文件](https://github.com/xbd6666/HuggingFace-Downloader/releases/latest)　·　[从源码编译](#从源码编译)　·　[MIT 许可证](LICENSE)

![新建任务界面，已勾选 onnx 文件夹和 config.json，合计 439.6 KiB](docs/select-files.png)

## 第一次下载

需要 64 位 Windows 和 .NET Framework 4.8 或更高的 4.x 版本。双击 `HuggingFace-Downloader.exe` 即可运行，无需安装 Python、Git 或 Hugging Face 命令行工具。

1. 点 **新建任务**，粘贴下面的示例网址，按回车或点 **读取文件**。

   ```text
   https://huggingface.co/hf-internal-testing/tiny-random-bert
   ```

2. 勾选 `onnx` 文件夹和 `config.json`，左下角会显示已选数量与大小。只想试一下下载功能时，单独勾选 `config.json` 即可。
3. 点 **浏览…** 选择保存位置。默认按项目名创建子文件夹，输入框下方会显示实际目录。程序会记住上次使用的位置。
4. 点 **开始下载** 立即运行，或点 **加入列表** 留到以后手动启动。多个任务可以同时下载到不同目录。
5. 在左侧选择任务，查看当前文件、速度、剩余时间和校验结果。完成后点 **打开文件夹**。

按截图中的选择，文件会保留原有目录结构。

```text
D:\Models\tiny-random-bert\
├── config.json
└── onnx\
    └── model.onnx
```

## 支持哪些链接

| 入口 | 可直接尝试的示例 | 读取后的选择 |
| --- | --- | --- |
| 模型首页 | [hf-internal-testing/tiny-random-bert](https://huggingface.co/hf-internal-testing/tiny-random-bert) | 手动勾选，或点「全选」 |
| 目录 | [模型的 onnx 目录](https://huggingface.co/hf-internal-testing/tiny-random-bert/tree/main/onnx) | 预选目录中的文件 |
| 数据集文件 | [MNIST 的 README.md](https://huggingface.co/datasets/ylecun/mnist/blob/main/README.md) | 预选指定文件 |
| Space 首页 | [gradio/hello_world](https://huggingface.co/spaces/gradio/hello_world) | 列出项目仓库中的文件 |

也可以输入模型的 `作者名/项目名`。**仅支持公开且无需登录或申请访问权限的项目**。程序不读取账号令牌。下载 Space 时只保存仓库文件，不会启动应用。

## 大文件与续传

- **并行下载**　每个任务最多使用 6 个并发请求。大文件分段传输，连接中断时会自动重试。任务会固定到读取清单时的提交版本。
- **暂停与恢复**　点击「暂停下载」或正常关闭窗口会保存进度。重新打开后，选中任务并点「继续下载」。程序会先检查已有文件，大文件校验期间速度可能显示为横线。
- **完整性校验**　LFS 文件按 SHA-256 校验，普通 Git 文件按 Git 对象哈希校验。校验通过的文件会跳过。任务完成后可点「校验并补全」重新检查并下载缺失文件。
- **磁盘与缓存**　开始前会检查可用空间。未完成的数据写入实际保存目录下的 `.hf-parts`，请保留它以便续传。任务记录和上次使用的目录保存在 `%LOCALAPPDATA%\HFPublicDownloader\`。

## 常见问题

**移除任务会删除文件吗？**  
不会。运行中的任务先暂停再移除。移除只清除列表记录，已有文件和未完成的缓存都会保留。

**为什么提示已有同名文件与清单不符？**  
程序会保留原文件并停止该任务。可先将冲突文件移到其他位置再点「重试」，或者新建任务并选择另一个目录。同一实际目录一次只运行一个任务。

**上游发布了新版本，如何更新？**  
重新读取项目并新建任务。建议为不同版本使用不同的保存目录，避免同名冲突。

**为什么无法下载或保存？**  
先确认当前网络能访问 Hugging Face 及其下载服务，并且退出登录后仍可访问该项目。遇到限流可稍后重试。请选择本地磁盘目录，避免过长路径、Windows 保留文件名和目录链接。大于等于 4 GiB 的单文件需要支持大文件的文件系统，例如 NTFS 或 exFAT。

**如何核对发布包？**  
从同一个 [Release](https://github.com/xbd6666/HuggingFace-Downloader/releases/latest) 下载 `SHA256SUMS.txt`。在 EXE 所在文件夹打开 PowerShell，执行下面的命令，将输出的哈希与校验文件比对，大小写不影响结果。

```powershell
Get-FileHash -Algorithm SHA256 -LiteralPath .\HuggingFace-Downloader.exe
```

## 从源码编译

在有 .NET Framework 4.8 和对应 64 位 C# 编译器的 Windows 上，下载并解压源码。在包含 `build.ps1` 的项目根目录打开 PowerShell，执行以下命令。

```powershell
.\build.ps1
```

脚本使用 Windows 下的 .NET Framework 编译器和 WPF 程序集，不需要联网还原依赖。成功后会生成 `bin\Hub.exe` 并运行一次离线启动检查。双击该文件即可使用。编译时间和模块标识会变化，发布页的 SHA-256 只用于核对该页提供的 EXE。

| 文件 | 用途 |
| --- | --- |
| `src/Main.cs`、`src/View.xaml` | 窗口、操作和任务管理 |
| `src/Hub.cs` | 链接解析、仓库清单、路径检查和任务存储 |
| `src/Engine.cs` | 并行传输、续传、重试与校验 |
| `src/State.cs` | 文件树、选中状态与进度显示 |

## 许可证

本项目是独立开发的第三方工具，使用 [MIT 许可证](LICENSE)。从 Hugging Face 下载的模型、数据集和代码各自遵循原项目的许可条款。
