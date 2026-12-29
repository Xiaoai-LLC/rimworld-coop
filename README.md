# RimCoop（开发版）

多名玩家共管一个殖民地（连主机最多 8 人），只支持 RimWorld 1.7。只有主机计算游戏；加入者那边是主机画面的实时副本，操作发给主机，由主机用游戏自己的代码执行。不存在各台电脑各算各的，也就没有两边算出不同结果的问题。

## 编译和安装
仓库里只有源码，没有编译好的 DLL，**直接把仓库下载下来放进游戏是用不了的**，要先编译。只在 Windows 上编译和运行过。

需要：
- RimWorld 1.7（Steam 版）
- 在 Steam 创意工坊订阅 [Harmony](https://steamcommunity.com/sharedfiles/filedetails/?id=2009463077)，等它下载完
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)（要 SDK，不是 Runtime）
- Git（没有的话，用页面上的 Code → Download ZIP 下载并解压也行）

在 PowerShell 里：

```powershell
git clone https://github.com/Xiaoai-LLC/rimworld-coop.git
```
```powershell
cd rimworld-coop
```
```powershell
dotnet build Source/RimCoop -c Release -p:RimWorldDir="C:\Program Files (x86)\Steam\steamapps\common\RimWorld"
```

把最后一条里的路径换成自己的游戏文件夹（Steam 里右键 RimWorld → 管理 → 浏览本地文件），末尾不要加 `\`。也可以改 `Source/Local.props` 里的路径，以后就不用每次写。有警告没关系，最后是 0 个错误就行。

- 上千个错误，提示找不到 `Verse`、`RimWorld`、`Thing`、`Pawn`：游戏路径不对。
- 提示找不到 `HarmonyLib`、`HarmonyPatch`：Harmony 没订阅或没下载完；如果它不在同一个 Steam 库里，再加 `-p:HarmonyDir="…\294100\2009463077\1.7\Assemblies"`。

编译结果在 `Mod/Assemblies`（`RimCoop.dll` 和 `LiteNetLib.dll`）。然后把整个 `Mod` 文件夹复制到游戏的 `Mods` 文件夹里，改名为 `RimCoop`，也就是要有 `RimWorld\Mods\RimCoop\About\About.xml` 这个文件。

**一起玩的人请用同一份编译好的 `Mod` 文件夹**：一个人编译，发给其他人。加入时会核对协议号、游戏版本和模组列表，但看不出两个人编译的是不是同一版源码。更新时也一起换。

## 试玩
1. 所有人都在 Mod 配置里启用 Harmony 和 RimCoop (dev)，游戏版本、DLC 与模组列表要完全一致。
2. 主机载入或新开殖民地，打开游戏内菜单 →「多人联机」→ 填自己的名字 →「让其他玩家加入这个殖民地」。窗口里会列出本机地址。
3. 其他人在主菜单 →「多人联机」，填名字和主机地址（例如 192.168.1.20:27100）→「加入」。
4. 游戏进行中随时可以有人加入或离开，其他人不用重新载入，只会停顿不到一秒。

跨网络时，主机要转发 UDP 27100，或大家使用同一个虚拟局域网。请先备份存档。

## 看见彼此的鼠标
- 每位玩家有一种固定的颜色（共 8 种）。别人的鼠标以这种颜色的箭头显示在地图和世界地图上，旁边写着名字。
- 对方的鼠标停在窗口上或切到别的程序时，箭头留在原地并变淡；在另一张地图上时不显示。
- 「多人联机」窗口里有带颜色的玩家名单，点一下名字，镜头就跳到那位玩家正在看的地方。

## 加入者能做什么
原则上，界面里能点的都能用，效果和主机自己点一样：
- 调速与暂停、征召、移动、右键菜单、底部的所有操作按钮、所有框选命令
- 工作优先级、作息、着装/食物/药物/阅读方案、活动区、动物与机械体
- 工作台清单、储存设置、手术、囚犯与奴隶、床位与归属
- 研究、任务、信件、通讯台、交易、皇家许可、仪式、信条
- 世界地图：组建、拆分、合并、移动远行队，运输舱，穿梭机，定居，重力船

几个人同时操作时，按主机收到的先后执行。两个人抢同一件事（同一名殖民者出发、装同一艘穿梭机、买同一件商品、给聚落命名）时先到的算数，后到的会看到提示，并拿到刷新后的清单。几乎同时发出同一个操作也一样：只执行一次，不会付两次钱、丢两份货。例外是开关类按钮，两个人同一瞬间都按，就等于开了又关。任何一方打开会暂停游戏的窗口，所有人都会暂停。

## 只有主机能做的
- 存档、读档（加入者不能保存；断线后重新加入即可，进度在主机那里）
- 开发者模式
- 结局之后选新殖民者、「群星之核」重新开局这类会换掉整个殖民地的窗口

## 已知的不足
- 风力机、水车的叶片在加入者那边不转，少数动画和音效没有
- 没有考虑其他改动玩法的模组
- 地图增减时（例如进入新地图、地图关闭），所有加入者会重新载入一次
- 只在一台电脑上同时开四个游戏测试过（包括模拟网络延迟）；还没有在几台真实电脑之间、互联网上、长时间、后期大存档上测试过

## 开发
- `sh tools/build.sh` 编译到 `Mod/Assemblies`
- `sh tools/test-all.sh` 同时跑三局：普通、袭击、80 人加袭击；结束时逐字段比对两边
- `sh tools/test-fuzz.sh 秒数 种子...` 每个种子一局，加入者自动把界面上的一切都按一遍（`-coopfuzz`），主机先造一个什么都有的殖民地（`-cooprich`）
- `sh tools/test-many.sh 秒数 种子 人数 [间隔] [最后一人的参数]` 一个主机加几名加入者同时乱按；给了间隔，后面的人就在游戏进行中加入
- `sh tools/test-direct.sh 区域...` 自动玩家很难碰到的命令逐条测试（`Source/RimCoop/Directed.*.cs`）：搭好场景、由加入者点一次、确认主机执行且两边一致。区域有 Machines、Dark、Travel、Letters、People、Works、Ship、Seen、Leave、Both（两人抢同一件事）、Sample；前面加 `LAG=60` 模拟单程 60 毫秒的延迟；加 `TWICE=1` 让每个操作都到达两次，等于两个人同时点（开关类用例此时会失败，主机不应有任何报错），`test-fuzz.sh` 也可以这样用
- 主机执行前的检查在 `Source/RimCoop/Specials.cs`（操作本身的特例）和 `Specials.Late.cs`（晚到一步的操作）。其中按变量名读取游戏内部数据，反编译代码里的变量名有时与真实的不同，改动后要跑 `python tools/check-names.py`
- `sh tools/fuzz-rounds.sh 秒数 首个种子 轮数` 连续几轮，每轮优先去以前没按过的地方；`python tools/coverage.py` 看还有哪些命令没发出过
- `tools/Test-Game.ps1` 单独跑一局（`-Guests 3` 三名加入者，`-Windowed` 开窗口并截图，`-Again` 最后一人离开后重新加入）
- `python tools/orders.py` 从审查结果和 `tools/orders-manual.tsv` 生成 `Source/RimCoop/Lists`

## 许可证
[MIT](LICENSE)：可以自由使用、修改和再发布，保留版权声明即可。用到的 LiteNetLib 和 Harmony 有各自的许可证（都是 MIT）。

本模组与 Ludeon Studios 无关，免费，不含游戏的代码或素材。MIT 只适用于这个仓库里的内容，不适用于 RimWorld 本身。
