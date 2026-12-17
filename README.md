# BOX启动器

> 仓库地址：https://github.com/YanyuyaoEX/BOX- ，最新版下载见 [Releases](https://github.com/YanyuyaoEX/BOX-/releases/latest)。

《绝地潜兵2》BOX 工具的配套启动器。解决两件重复劳动：

1. 每次 BOX 更新都要手动去网盘找最新版下载；
2. 更新后 exe 改名，卡密失效，要重新输入。

启动器只做三件事：**下载 · 放好 `.lic` · 启动**。不修改、不注入、不分析 BOX 本体。

## 功能

| 功能 | 说明 |
| --- | --- |
| 检查更新 | 读取蓝奏云文件夹页，取列表最顶部匹配 `^BOX一\d{4}(?:-[A-Za-z0-9]+)*\.exe$` 的文件作为云端最新版（如 `BOX一1217.exe`、`BOX一1217-B.exe`）；同名判定为已是最新 |
| 下载 | 现取直链（不缓存）→ 存临时文件 → 校验非空且为 PE 文件 → 才改名为正式文件名；可取消，失败必提示 |
| 卡密迁移 | 复制旧 `.lic` 为新版同名 `.lic`，**确认新 `.lic` 已生成**后才删除旧 exe 与旧 `.lic`；首次使用会从桌面/下载目录找现成卡密 |
| 启动 BOX | 启动器普通权限运行，BOX 通过 `runas` 提权；UAC 取消时提示「已取消启动」 |
| 启动器自身更新 | 检查本仓库 Releases，有新版本可一键下载、替换、重启 |
| 自动流程 | 可选：启动即「检查更新 → 下载迁移 → 启动最新版」；默认关闭，手动点按钮 |

## 目录结构

```
BOX启动器/
├─ BOX启动器.exe       单个 exe 约 100 KB，基于 Windows 自带的 .NET Framework 4.8，无需另装运行时
├─ config.json         配置（首次运行生成，可随文件夹移动）
├─ download/           BOX一MMDD.exe 与其同名 .lic
├─ temp/               下载中的临时文件（完成/取消后清理）
└─ logs/               运行日志
```

## 首次使用

1. 把 `BOX启动器.exe` 放进任意可写文件夹（例如 `D:\BOX启动器\`），双击运行。启动器本身**不需要**管理员权限。
2. 默认打开后不会自动下载或启动任何程序。点「检查更新」才会联网获取并下载新版到 `download\`。
3. 桌面或本目录里已有 `BOX一MMDD.exe.lic` 时，会自动挑日期最新的一份复制到 `download\`；没有就点「手动导入卡密」。
4. 点「启动 BOX」以管理员身份启动最新版本。
5. 想以后双击就全自动，勾选底部「启动时自动检查更新并启动 BOX」。

## 配置（config.json）

| 字段 | 默认值 | 说明 |
| --- | --- | --- |
| `folderUrl` | `https://wwbtu.lanzouq.com/b01vhm7va` | 网盘文件夹地址 |
| `folderPassword` | `""` | 文件夹提取密码，没有就留空 |
| `autoFlowOnStartup` | `false` | 启动即执行自动流程 |
| `gitHubRepo` | `YanyuyaoEX/BOX-` | 启动器自身更新所在的仓库（`owner/repo`），留空则关闭自身更新 |
| `checkLauncherUpdateOnStartup` | `true` | 启动时静默检查启动器自身更新 |

## 从源码构建

```powershell
dotnet build BoxLauncher.csproj -c Release
dotnet publish BoxLauncher.csproj -c Release -o publish
```

产物：`publish\BOX启动器.exe`（约 100 KB，单个 exe，无其他依赖文件）。

> 为什么用 .NET Framework 4.8 而不是自包含 .NET 8：自包含会把整个 WPF 运行时打进 exe（约 66 MB，比 BOX 本体还大）；
> .NET Framework 4.8 是 Windows 10 1903+ / Windows 11 自带的系统组件，直接调用它可以把 exe 压到 100 KB 左右。

## 发布新版本（触发自动更新）

1. 改 `BoxLauncher.csproj` 里的 `<Version>`（例如 `1.0.1`）并提交推送到 `main`；
2. GitHub Actions 自动编译该版本并把 exe 挂到 Release `v1.0.1`（Release 已存在则覆盖附件）；
3. 所有旧版启动器下次打开时会检测到 `v1.0.1` 并提示更新。

也可以手动打 tag：`git tag v1.0.1; git push origin v1.0.1`（同样触发构建）。

## 常见问题

| 现象 | 处理 |
| --- | --- |
| 提示「网盘页面结构可能已变化」 | 点「打开下载页（手动下载）」，在浏览器里下载最新 `BOX一MMDD.exe` 放进 `download\`，之后卡密迁移与启动照常可用 |
| 提示「未找到旧卡密」 | 点「手动导入卡密」选 `.lic`；或确认桌面/`download\` 里有 `BOX一MMDD.exe.lic` |
| 提示「已取消启动」 | 那是 UAC 弹窗里点了「否」，重新点「启动 BOX」并选「是」 |
| 云端版本比本地旧 | 网盘日期早于本地且不属于跨年（本地 12 月、云端 1 月按更新处理），启动器会弹窗确认，不会自动下载 |
| 排查问题 | 看 `logs\launcher-日期.log`；命令行 `BOX启动器.exe --selftest` 生成 `selftest-result.txt` 自检网盘链路 |

## 说明

- 卡密只在本地做文件名匹配与复制：不读取内容、不上传任何服务器、界面不显示卡密内容。
- 网络请求走系统默认 HTTPS 证书校验，并跟随系统代理设置。
- 启动器不实现、也不会实现任何关闭杀毒或系统防护的功能，运行环境请自行处理。
